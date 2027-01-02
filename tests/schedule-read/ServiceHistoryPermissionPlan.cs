using System.Diagnostics;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class ServiceHistoryProfile
{
    // Count only this one protocol statement on the current physical backend. Names,
    // command text, parameter values and session identifiers are never returned.
    private readonly record struct Uses(long Generic, long Custom)
    {
        internal long Total => Generic + Custom;
    }

    private static async Task<Uses> PermissionUsesAsync(NpgsqlConnection c, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT generic_plans,custom_plans FROM pg_catalog.pg_prepared_statements
            WHERE NOT from_sql AND pg_catalog.starts_with(statement, '/* migo_d5_history_permission */ ')
              AND pg_catalog.cardinality(parameter_types)=4 AND 'uuid'::regtype=ALL(parameter_types)
            """, c);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new ProofFailure("missing permission plan");
        var uses = new Uses(r.GetInt64(0), r.GetInt64(1));
        if (await r.ReadAsync(ct)) throw new ProofFailure("duplicate permission plan");
        return uses;
    }

    private static async Task<Uses> PoolUsesAsync(NpgsqlDataSource writer, int expectedPid, CancellationToken ct)
    {
        await using var c = await writer.OpenConnectionAsync(ct);
        if (c.ProcessID != expectedPid) throw new ProofFailure("permission backend changed");
        return await PermissionUsesAsync(c, ct);
    }

    private static async Task<string> PermissionProfileAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, PostgresVenueAuthority.ConfirmStamp expected, CancellationToken ct)
    {
        var session = Actor.Session.SessionId;
        // The same backend has already served full application reads in A, then B.
        var start = await PermissionUsesAsync(c, ct);
        if (start.Total < 4) throw new ProofFailure("missing application observations");
        var report = new List<string>();
        for (int round = 0; round < 3; round++)
        {
            long[] plain = new long[100], prepared = new long[100];
            for (int i = 0; i < plain.Length; i++)
            {
                bool first = (i + round) % 2 == 0;
                (first ? prepared : plain)[i] = await SampleAsync(first);
                (first ? plain : prepared)[i] = await SampleAsync(!first);
            }
            report.Add(Triple(plain));
            report.Add(Triple(prepared));
        }
        var end = await PermissionUsesAsync(c, ct);
        if (end.Total - start.Total != 300 || end.Generic < start.Generic || end.Custom < start.Custom)
            throw new ProofFailure("permission reuse count");

        var wrongClub = scope with { Scope = scope.Scope with { TenantId = Id(1, 1) } };
        var wrongVenue = scope with { Scope = scope.Scope with { VenueId = Id(2, 2) } };
        foreach (var wrong in new[] { wrongClub, wrongVenue, scope with { SubjectId = Id(3, 5) } })
            if (await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, wrong, session, ct) is not null)
                throw new ProofFailure("permission parameter changed");
        if (await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, Id(5, 6), ct) is not null ||
            await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, session, ct) != expected)
            throw new ProofFailure("permission session changed");
        return $"{end.Generic - start.Generic} {end.Custom - start.Custom} " + string.Join(" ", report);

        async Task<long> SampleAsync(bool prepared)
        {
            var stamp = Stopwatch.GetTimestamp();
            var value = prepared
                ? await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, session, ct)
                : await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session, ct);
            var micros = Stopwatch.GetElapsedTime(stamp).Ticks / 10;
            if (value != expected || micros <= 0) throw new ProofFailure("permission pair");
            return micros;
        }

        static string Triple(long[] values)
        {
            Array.Sort(values);
            return $"{values[49]}/{values[94]}/{values[98]}";
        }
    }
}

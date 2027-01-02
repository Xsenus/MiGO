using System.Diagnostics;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class ServiceHistoryProfile
{
    // Count only the three history statements on the current physical backend. Names,
    // command text, parameter values and session identifiers are never returned.
    private readonly record struct Uses(long Generic, long Custom)
    {
        internal long Total => Generic + Custom;
    }

    private readonly record struct Checks(Uses Permission, Uses Recorder, Uses Candidate);

    private static async Task<Checks> HistoryUsesAsync(NpgsqlConnection c, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT generic_plans,custom_plans,pg_catalog.cardinality(parameter_types)
            FROM pg_catalog.pg_prepared_statements
            WHERE NOT from_sql AND (
                (pg_catalog.starts_with(statement, '/* migo_d5_history_permission */ ')
                 AND pg_catalog.cardinality(parameter_types)=4 AND 'uuid'::regtype=ALL(parameter_types))
                OR (pg_catalog.starts_with(statement, '/* migo_d5_history_at_time */ ')
                 AND pg_catalog.cardinality(parameter_types)=5
                 AND pg_catalog.cardinality(pg_catalog.array_positions(parameter_types,'uuid'::regtype))=3
                 AND 'timestamptz'::regtype=ANY(parameter_types) AND 'integer'::regtype=ANY(parameter_types))
                OR (pg_catalog.starts_with(statement, '/* migo_d5_history_recorder */ ')
                 AND pg_catalog.cardinality(parameter_types)=1 AND 'text'::regtype=ALL(parameter_types)))
            ORDER BY pg_catalog.cardinality(parameter_types) DESC
            """, c);
        await using var r = await q.ExecuteReaderAsync(ct);
        var candidate = await ReadAsync(5);
        var permission = await ReadAsync(4);
        var recorder = await ReadAsync(1);
        if (await r.ReadAsync(ct)) throw new ProofFailure("duplicate history plan");
        return new(permission, recorder, candidate);

        async Task<Uses> ReadAsync(int size)
        {
            if (!await r.ReadAsync(ct) || r.GetInt32(2) != size) throw new ProofFailure("missing history plan");
            return new(r.GetInt64(0), r.GetInt64(1));
        }
    }

    private static async Task<Checks> PoolUsesAsync(NpgsqlDataSource writer, int expectedPid, CancellationToken ct)
    {
        await using var c = await writer.OpenConnectionAsync(ct);
        if (c.ProcessID != expectedPid) throw new ProofFailure("history backend changed");
        return await HistoryUsesAsync(c, ct);
    }

    private static async Task<string> PermissionProfileAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, PostgresVenueAuthority.ConfirmStamp expected, CancellationToken ct)
    {
        var session = Actor.Session.SessionId;
        // The same backend has already served full application reads in A, then B.
        var start = (await HistoryUsesAsync(c, ct)).Permission;
        if (start.Total < 4) throw new ProofFailure("missing application observations");
        var times = await CompareGuardsAsync(async prepared =>
            (prepared ? await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, session, ct)
                      : await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session, ct)) == expected);
        var end = (await HistoryUsesAsync(c, ct)).Permission;

        var wrongClub = scope with { Scope = scope.Scope with { TenantId = Id(1, 1) } };
        var wrongVenue = scope with { Scope = scope.Scope with { VenueId = Id(2, 2) } };
        foreach (var wrong in new[] { wrongClub, wrongVenue, scope with { SubjectId = Id(3, 5) } })
            if (await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, wrong, session, ct) is not null)
                throw new ProofFailure("permission parameter changed");
        if (await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, Id(5, 6), ct) is not null ||
            await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, session, ct) != expected)
            throw new ProofFailure("permission session changed");
        return GuardReport(start, end, times);
    }

    private static async Task<string> RecorderProfileAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, PostgresVenueAuthority.ConfirmStamp initial, Item item, CancellationToken ct)
    {
        var start = (await HistoryUsesAsync(c, ct)).Recorder;
        if (start.Total < 2) throw new ProofFailure("missing application recorder checks");
        var times = await CompareGuardsAsync(prepared => prepared
            ? ConfirmationProfile.HistoryEffectsReadyAsync(c, tx, ct)
            : ConfirmationProfile.EffectsReadyAsync(c, tx, ct));
        var end = (await HistoryUsesAsync(c, ct)).Recorder;

        // Change only a test command's parameter. No DDL, role changes or writes.
        // Keep the real document inside the reader until the second access check.
        var foreign = scope with { Scope = scope.Scope with { TenantId = Id(1, 1) } };
        var session = Actor.Session.SessionId;
        await using var probe = ConfirmationProfile.HistoryEffectsCommand(c, tx);
        await probe.PrepareAsync(ct);
        foreach (var other in new[] { "migo_d4_confirm.venue_permission", "migo_d4_confirm.absent_receipt" })
        {
            await using var cmd = PostgresServiceBookingHistory.Candidates(c, tx, scope, item.Number);
            var candidate = await ReadMatchAsync(cmd, item.Number, ct);
            if (candidate.Result?.Booking != item.Booking) throw new ProofFailure("missing receipt before check");
            probe.Parameters["receipt"].Value = other;
            if (await probe.ExecuteScalarAsync(ct) is not bool ready || ready)
                throw new ProofFailure("unexpected receipt target");
            var current = await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, session, ct);
            var denied = await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, foreign, session, ct);
            if (candidate.Finish(initial, current, ready) is not (null, true) ||
                denied is not null || candidate.Finish(initial, denied, ready) is not (null, false))
                throw new ProofFailure("recorder failure exposed a result");
        }
        await using var retry = PostgresServiceBookingHistory.Candidates(c, tx, scope, item.Time);
        var fresh = await ReadMatchAsync(retry, item.Time, ct);
        var ok = await ConfirmationProfile.HistoryEffectsReadyAsync(c, tx, ct);
        var final = await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, session, ct);
        var result = fresh.Finish(initial, final, ok);
        if (result.Unavailable || result.Match?.Result?.Booking != item.Booking ||
            (await HistoryUsesAsync(c, ct)).Recorder.Total - end.Total != 3)
            throw new ProofFailure("recorder plan did not recheck the target");
        return GuardReport(start, end, times);
    }

    private static string GuardReport(Uses start, Uses end, string times)
    {
        if (end.Total - start.Total != 300 || end.Generic < start.Generic || end.Custom < start.Custom)
            throw new ProofFailure("history reuse count");
        return $"{end.Generic - start.Generic} {end.Custom - start.Custom} {times}";
    }

    private static async Task<string> CompareGuardsAsync(Func<bool, Task<bool>> check)
    {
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
        return string.Join(" ", report);

        async Task<long> SampleAsync(bool prepared)
        {
            var stamp = Stopwatch.GetTimestamp();
            var valid = await check(prepared);
            var micros = Stopwatch.GetElapsedTime(stamp).Ticks / 10;
            if (!valid || micros <= 0) throw new ProofFailure("history guard pair");
            return micros;
        }

        static string Triple(long[] values)
        {
            Array.Sort(values);
            return $"{values[49]}/{values[94]}/{values[98]}";
        }
    }
}

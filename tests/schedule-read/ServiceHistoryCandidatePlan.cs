using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class ServiceHistoryProfile
{
    // Time lookup only. The plain command has distinct text so the two paths cannot
    // accidentally share the prepared statement on this connector.
    private static async Task<string> CandidateProfileAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, Item[] rows, CancellationToken ct)
    {
        async Task<ServiceHistoryEntry?> SearchAsync(ServiceHistoryQuery query, bool prepared)
        {
            await using var q = PostgresServiceBookingHistory.Candidates(c, tx, scope, query);
            if (prepared)
            {
                q.CommandText = "/* migo_d5_history_at_time */ " + q.CommandText;
                await q.PrepareAsync(ct);
            }
            return await InspectAsync(q, query, ct);
        }

        if ((await SearchAsync(rows[0].Time, true))?.Booking != rows[0].Booking)
            throw new ProofFailure("candidate warmup");
        var before = await CandidateUsesAsync(c, ct);
        int call = 0;
        var times = await CompareGuardsAsync(async prepared =>
        {
            // Alternating order within a pair, same time and expected document for both calls.
            var item = rows[(73 * (call++ / 2)) % Size];
            var found = await SearchAsync(item.Time, prepared);
            return found is { MinorUnits: 1200, Currency: "XXX", Zone: "UTC", Coach: null } &&
                found.Booking == item.Booking && item.Time.Matches(found) &&
                found.End.EqualsExact(item.Start.AddHours(1));
        });
        var after = await CandidateUsesAsync(c, ct);
        if (call != 600 || await SearchAsync(rows[0].Time with { Start = First.AddTicks(-10) }, true) is not null ||
            await SearchAsync(rows[0].Time with { Start = First.AddHours(Size) }, true) is not null ||
            (await SearchAsync(rows[^1].Time, true))?.Booking != rows[^1].Booking ||
            (await CandidateUsesAsync(c, ct)).Total - after.Total != 3)
            throw new ProofFailure("candidate boundary");
        return GuardReport(before, after, times);
    }

    private static async Task<Uses> CandidateUsesAsync(NpgsqlConnection c, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT generic_plans,custom_plans,pg_catalog.cardinality(parameter_types)
            FROM pg_catalog.pg_prepared_statements
            WHERE NOT from_sql AND pg_catalog.starts_with(statement, '/* migo_d5_history_at_time */ ')
            """, c);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.GetInt32(2) != 5)
            throw new ProofFailure("missing candidate plan");
        var result = new Uses(r.GetInt64(0), r.GetInt64(1));
        if (await r.ReadAsync(ct)) throw new ProofFailure("duplicate candidate plan");
        return result;
    }
}

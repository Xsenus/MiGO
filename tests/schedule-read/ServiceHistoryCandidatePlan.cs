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
            if (prepared) await q.PrepareAsync(ct);
            else q.CommandText = "/* unprepared */ " + q.CommandText;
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
        // Change just one scope component at a time on the same connection. Even a
        // row the price decoder would later reject must not leave the database.
        foreach (var wrong in new[]
        {
            scope with { Scope = scope.Scope with { TenantId = Id(1, 1) } },
            scope with { Scope = scope.Scope with { VenueId = Id(2, 2) } },
            scope with { SubjectId = Id(3, 5) }
        })
        {
            var request = rows[0].Time with { Venue = wrong.Scope.VenueId!.Value };
            await using var q = PostgresServiceBookingHistory.Candidates(c, tx, wrong, request);
            await q.PrepareAsync(ct);
            await using var reader = await q.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) throw new ProofFailure("candidate scope");
        }
        if (call != 600 || await SearchAsync(rows[0].Time with { Start = First.AddTicks(-10) }, true) is not null ||
            await SearchAsync(rows[0].Time with { Start = First.AddHours(Size) }, true) is not null ||
            (await SearchAsync(rows[^1].Time, true))?.Booking != rows[^1].Booking ||
            (await CandidateUsesAsync(c, ct)).Total - after.Total != 6)
            throw new ProofFailure("candidate boundary");
        return GuardReport(before, after, times);
    }

    private static async Task<Uses> CandidateUsesAsync(NpgsqlConnection c, CancellationToken ct) =>
        (await HistoryUsesAsync(c, ct)).Candidate;
}

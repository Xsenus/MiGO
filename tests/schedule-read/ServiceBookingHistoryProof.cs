using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static class ServiceBookingHistoryProof
{
    // Begin with only the original local court time. No key, receipt, offer or service configuration.
    private static readonly Guid Venue = Id(2, 1), Court = Id(3, 1);
    private static readonly DateTimeOffset Start = new(2044, 1, 15, 9, 5, 0, TimeSpan.FromHours(1));
    internal static readonly ServiceHistoryQuery Time = new(Venue, null, Court, Start);
    internal static readonly ServiceHistoryQuery WestTime = new(Venue, null, Court,
        new DateTimeOffset(2044, 1, 15, 14, 5, 0, TimeSpan.Zero));
    private static Guid Id(int family, int n) => Guid.Parse($"{family}0000000-0000-0000-0000-{n:D12}");

    internal static async Task<Guid> FindAsync(IServiceBookingHistory history, VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b, VerifiedVenueCalendarContext revoked, CancellationToken ct)
    {
        if (await history.FindAsync(a, Time, ct) is not { Zone: "Europe/Berlin", Currency: "XXX", MinorUnits: 1100 } entry ||
            entry.Booking == Guid.Empty || entry.Venue != Venue || entry.Court != Court || entry.Coach != Id(3, 3) ||
            !entry.Start.EqualsExact(Start) || !entry.End.EqualsExact(Start.AddMinutes(45)))
            throw new ProofFailure("Original court time did not recover the stored service booking.");

        var number = new ServiceHistoryQuery(Venue, entry.Booking, null, null);
        ServiceHistoryQuery[] different = [
            number with { Booking = Guid.NewGuid() }, number with { Venue = Id(2, 2) },
            Time with { Court = Id(3, 2) }, Time with { Venue = Id(2, 2) },
            Time with { Start = Start.AddMinutes(-1) }, Time with { Start = Start.AddTicks(10) },
            Time with { Start = Start.ToUniversalTime() }
        ];
        foreach (var other in different)
            if (await history.FindAsync(a, other, ct) is not null)
                throw new ProofFailure("History returned another time, venue or booking.");
        foreach (var actor in new[] { b, revoked, a with { RegisteredPublicId = b.RegisteredPublicId } })
            if (await history.FindAsync(actor, number, ct) is not null || await history.FindAsync(actor, Time, ct) is not null)
                throw new ProofFailure("History crossed clubs or survived revocation.");

        if (await history.FindAsync(a, number, ct) is not { } exact || exact != entry ||
            !exact.Start.EqualsExact(entry.Start) || !exact.End.EqualsExact(entry.End) ||
            await history.FindAsync(a, Time, ct) != entry)
            throw new ProofFailure("History did not preserve the exact receipt across reads.");
        return entry.Booking;
    }

    // Source and restored copy, under the same scoped D4 role. Neither plans nor parameters leave the process.
    internal static async Task CheckPlansAsync(NpgsqlDataSource reader, VerifiedVenueCalendarContext actor,
        Guid booking, CancellationToken ct, ServiceHistoryQuery? time = null)
    {
        var session = actor.Session;
        var scope = new BookingSelection(new(session.Scope.TenantId, RoleScopeKind.Venue, Venue), session.Scope.AccountId);
        await using var c = await reader.OpenConnectionAsync(ct);
        await using var attempt = await PostgresAccessAttempt.BeginAsync(c, session.Scope, VenueSessionAuthority.Durable, ct);
        var tx = attempt.Transaction;
        await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY", c, tx))
            await mode.ExecuteNonQueryAsync(ct);
        if (!await ConfirmationAccess.EnterTenantAsync(c, attempt, session.Scope, ct) ||
            await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) is not { } authority ||
            !await ConfirmationAccess.BindVenueAsync(c, tx, Venue, ct))
            throw new ProofFailure("No scoped permission for the history plans.");
        // Both games last 45 minutes. The court covers [-5,55) and the coach [-2,48)
        // relative to the start. Check the exact common interval to the PostgreSQL microsecond.
        var exact = time ?? Time;
        var start = exact.Start!.Value;
        var lo = start.AddMinutes(-2);
        var hi = start.AddMinutes(48);
        await PlanAsync(exact, 1, 65);
        await PlanAsync(new(Venue, booking, null, null), 1, 2);
        await PlanAsync(exact with { Start = lo.AddTicks(-10) }, 0, 65);
        await PlanAsync(exact with { Start = lo }, 1, 65);
        await PlanAsync(exact with { Start = hi.AddTicks(-10) }, 1, 65);
        await PlanAsync(exact with { Start = hi }, 0, 65);
        if (await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
            throw new ProofFailure("History plan authority changed.");
        await tx.RollbackAsync(ct);

        async Task PlanAsync(ServiceHistoryQuery query, int expectedRows, int limit)
        {
            await using var command = PostgresServiceBookingHistory.Candidates(c, tx, scope, query);
            if (!Equals(command.Parameters["limit"].Value, limit))
                throw new ProofFailure("History lookup lost its overflow row.");
            command.CommandText = "EXPLAIN (ANALYZE, BUFFERS, SETTINGS, TIMING OFF, FORMAT JSON) " + command.CommandText;
            using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct)
                ?? throw new ProofFailure("Missing history plan.")));
            var root = plan.RootElement[0].GetProperty("Plan");
            if (root.GetProperty("Actual Rows").GetDouble() != expectedRows || root.GetProperty("Node Type").GetString() != "Limit" ||
                root.GetProperty("Temp Written Blocks").GetInt64() != 0)
                throw new ProofFailure("Unexpected row count, missing limit or spilled history query.");
        }
    }
}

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

    // Only on the disposable source under the same scoped D4 role. Neither plans nor parameters leave the process.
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
        foreach (var query in new[] { time ?? Time, new ServiceHistoryQuery(Venue, booking, null, null) })
        {
            await using var command = PostgresServiceBookingHistory.Candidates(c, tx, scope, query);
            command.CommandText = "EXPLAIN (ANALYZE, BUFFERS, SETTINGS, TIMING OFF, FORMAT JSON) " + command.CommandText;
            using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct)
                ?? throw new ProofFailure("Missing history plan.")));
            var root = plan.RootElement[0].GetProperty("Plan");
            if (root.GetProperty("Actual Rows").GetDouble() != 1 || root.GetProperty("Node Type").GetString() != "Limit" ||
                root.GetProperty("Temp Written Blocks").GetInt64() != 0)
                throw new ProofFailure("Unexpected row count, missing limit or spilled history query.");
        }
        if (await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
            throw new ProofFailure("History plan authority changed.");
        await tx.RollbackAsync(ct);
    }
}

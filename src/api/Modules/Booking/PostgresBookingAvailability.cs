using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Api.Modules.Booking;

// Advisory answer for a verified booking operator. No receipt, reservation, identity or write method.
internal interface IBookingAvailability
{
    ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext context, BookingWindow window,
        CancellationToken cancellation);
}

internal sealed class PostgresBookingAvailability(NpgsqlDataSource resolver, NpgsqlDataSource reader)
    : IBookingAvailability
{
    public async ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext context, BookingWindow window,
        CancellationToken cancellation) =>
        (await ReadCoreAsync(context, window, false, cancellation)).Decision;

    internal async ValueTask<ServiceSlot?> ReadSlotAsync(VerifiedVenueCalendarContext context, BookingWindow window,
        CancellationToken cancellation) =>
        (await ReadCoreAsync(context, window, true, cancellation)).Slot;

    private readonly record struct Reading(AvailabilityDecision Decision, ServiceSlot? Slot = null);

    private async ValueTask<Reading> ReadCoreAsync(VerifiedVenueCalendarContext context, BookingWindow window,
        bool project, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (ReferenceEquals(resolver, reader) || window.PaddedWindows() is null || !PostgresVenueAuthority.ValidContext(context))
            return new(AvailabilityDecision.Unavailable);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = budget.Token;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, context, ct))
                return new(AvailabilityDecision.Unavailable);

            var session = context.Session;
            var tenant = session.Scope.TenantId;
            var scope = new BookingSelection(new(tenant, RoleScopeKind.Venue, window.Venue), session.Scope.AccountId);
            await using var c = await reader.OpenConnectionAsync(ct);
            await using var attempt = await PostgresAccessAttempt.BeginAsync(c, session.Scope, VenueSessionAuthority.Durable, ct);
            var tx = attempt.Transaction;
            await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms'", c, tx))
                await mode.ExecuteNonQueryAsync(ct);

            if (!await ConfirmationAccess.EnterTenantAsync(c, attempt, session.Scope, ct))
                return new(AvailabilityDecision.Unavailable);
            var authority = await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct);
            if (authority is null || !await ConfirmationAccess.BindVenueAsync(c, tx, window.Venue, ct)
                || !await ConfirmationAccess.LockWindowAsync(c, tx, scope, session.SessionId, authority, window, ct))
                return new(AvailabilityDecision.Unavailable);

            // Check the entire pair before even the first resource can reveal its schedule.
            if (!await BookingPlacement.MatchesAsync(c, tx, window, authority, session.SessionId, ct))
                return new(AvailabilityDecision.Unavailable);

            var policy = new PostgresEffectiveAvailability(c, tx);
            var result = await policy.EvaluateWindowAsync(tenant, window, authority, session.SessionId, ct);
            // Even a negative answer can disclose occupancy. Recheck after all waits.
            if (result.Revision <= 0 ||
                !await BookingPlacement.MatchesAsync(c, tx, window, authority, session.SessionId, ct))
                return new(AvailabilityDecision.Unavailable);

            ServiceSlot? slot = null;
            if (project && result.Decision == AvailabilityDecision.Eligible)
            {
                slot = await policy.ReadCurrentSlotAsync(tenant, window, result.Revision, ct);
                if (slot is null)
                    return new(AvailabilityDecision.Unavailable);
            }
            else if (!await policy.StillCurrentAsync(tenant, window.Venue, result.Revision, ct))
                return new(AvailabilityDecision.Unavailable);

            if (await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
                return new(AvailabilityDecision.Unavailable);
            await tx.RollbackAsync(ct);
            cancellation.ThrowIfCancellationRequested();
            return new(result.Decision, slot);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return new(AvailabilityDecision.Unavailable);
        }
    }
}

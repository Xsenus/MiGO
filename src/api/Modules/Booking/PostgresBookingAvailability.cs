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
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (ReferenceEquals(resolver, reader) || window.PaddedWindows() is null || !PostgresVenueAuthority.ValidContext(context))
            return AvailabilityDecision.Unavailable;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = budget.Token;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, context, ct))
                return AvailabilityDecision.Unavailable;

            var session = context.Session;
            var tenant = session.Scope.TenantId;
            var scope = new BookingSelection(new(tenant, RoleScopeKind.Venue, window.Venue), session.Scope.AccountId);
            await using var c = await reader.OpenConnectionAsync(ct);
            await using var attempt = await PostgresAccessAttempt.BeginAsync(c, session.Scope, VenueSessionAuthority.Durable, ct);
            var tx = attempt.Transaction;
            await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms'", c, tx))
                await mode.ExecuteNonQueryAsync(ct);

            if (!await ConfirmationAccess.EnterTenantAsync(c, attempt, session.Scope, ct))
                return AvailabilityDecision.Unavailable;
            var authority = await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct);
            if (authority is null || !await ConfirmationAccess.BindVenueAsync(c, tx, window.Venue, ct)
                || !await ConfirmationAccess.LockWindowAsync(c, tx, scope, session.SessionId, authority, window, ct))
                return AvailabilityDecision.Unavailable;

            // Check the entire pair before even the first resource can reveal its schedule.
            if (!await BookingPlacement.MatchesAsync(c, tx, window, authority, session.SessionId, ct))
                return AvailabilityDecision.Unavailable;

            var policy = new PostgresEffectiveAvailability(c, tx);
            var result = await policy.EvaluateWindowAsync(tenant, window, authority, session.SessionId, ct);
            // Even a negative answer can disclose occupancy. Recheck after all waits.
            if (result.Revision <= 0 ||
                !await BookingPlacement.MatchesAsync(c, tx, window, authority, session.SessionId, ct)
                || !await policy.StillCurrentAsync(tenant, window.Venue, result.Revision, ct)
                || await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
                return AvailabilityDecision.Unavailable;
            await tx.RollbackAsync(ct);
            cancellation.ThrowIfCancellationRequested();
            return result.Decision;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return AvailabilityDecision.Unavailable;
        }
    }
}

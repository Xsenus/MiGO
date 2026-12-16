using System.Data;
using Npgsql;

namespace MiGO.Api.Modules.Access;

internal enum VenueBookingMoveStatus { Unavailable, Committed, Indeterminate }
internal enum VenueBookingMovePhase
{
    NoAccess, FirstAccessDenied, PostWriteAccessDenied, RelationshipRejected,
    NoObject, Committed, StorageFailure, CommitUnknown,
}
internal readonly record struct ObservedVenueBookingMove(VenueBookingMoveStatus Status, VenueBookingMovePhase Phase);

// Только внутреннее изменение привязки в той же площадке. Не полный перенос времени/ресурсов в книге.
internal sealed class PostgresVenueBookingMove(NpgsqlDataSource resolver, NpgsqlDataSource writer)
{
    internal async ValueTask<VenueBookingMoveStatus> MoveAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, Guid item, CancellationToken cancellation) =>
        (await MoveObservedAsync(context, venue, booking, item, cancellation)).Status;

    internal async ValueTask<ObservedVenueBookingMove> MoveObservedAsync(VerifiedVenueCalendarContext context,
        Guid venue, Guid booking, Guid item, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (ReferenceEquals(resolver, writer) || !PostgresVenueAuthority.Valid(context, venue, booking) || item == Guid.Empty)
            return Denied(VenueBookingMovePhase.NoAccess);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = deadline.Token;
        var committing = false;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, context, ct))
                return Denied(VenueBookingMovePhase.NoAccess);
            var session = context.Session;
            var selected = new BookingSelection(new(session.Scope.TenantId, RoleScopeKind.Venue, venue), session.Scope.AccountId);

            await using var c = await writer.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await using (var boundWait = new NpgsqlCommand("SET LOCAL lock_timeout = '2500ms'", c, tx))
                await boundWait.ExecuteNonQueryAsync(ct);
            if (!await PostgresVenueAuthority.BindTenantAsync(c, tx, selected.Scope.TenantId, ct))
                return Denied(VenueBookingMovePhase.NoAccess);

            // Тот же transaction advisory lock берут операции отзыва до изменения полномочий.
            // Первый auth SELECT обязательно отдельная команда после ожидания, а не старый snapshot lock-запроса.
            await using (var gate = new NpgsqlCommand("/* migo-c2-lock */ SELECT migo_c2_gate.lock_current_tenant()", c, tx))
                if (await gate.ExecuteScalarAsync(ct) is not true)
                    return Denied(VenueBookingMovePhase.NoAccess);
            var first = await PostgresVenueAuthority.ObserveAsync(c, tx, selected, session.SessionId, ct);
            if (first is null || !Allowed(first, selected))
                return Denied(VenueBookingMovePhase.FirstAccessDenied);

            await using (var change = new NpgsqlCommand("""
                /* migo-c2-move */
                UPDATE migo_c1_read.booking SET item_id=@item WHERE tenant_id=@tenant AND venue_id=@venue AND id=@booking
                """, c, tx))
            {
                PostgresVenueAuthority.AddScope(change, selected);
                change.Parameters.AddWithValue("booking", booking);
                change.Parameters.AddWithValue("item", item);
                if (await change.ExecuteNonQueryAsync(ct) != 1)
                    return Denied(VenueBookingMovePhase.NoObject);
            }

            // Повторная проверка под тем же lock учитывает истечение и точные факты; собственная запись меняет Data.
            var last = await PostgresVenueAuthority.ObserveAsync(c, tx, selected, session.SessionId, ct);
            if (last is null || !first.SameAccess(last) || !Allowed(last, selected))
                return Denied(VenueBookingMovePhase.PostWriteAccessDenied);
            ct.ThrowIfCancellationRequested();
            committing = true;
            await tx.CommitAsync(ct);
            return new(VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Committed);
        }
        catch (PostgresException error) when (!committing && error.SqlState == "23503" &&
                                              error.ConstraintName == "c2_booking_item")
        {
            return Denied(VenueBookingMovePhase.RelationshipRejected);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            if (committing)
                return new(VenueBookingMoveStatus.Indeterminate, VenueBookingMovePhase.CommitUnknown);
            cancellation.ThrowIfCancellationRequested();
            return Denied(VenueBookingMovePhase.StorageFailure);
        }
    }

    private static bool Allowed(PostgresVenueAuthority.Stamp stamp, BookingSelection selected) =>
        StandRolePolicy.Allows(stamp.RoleContext(selected), stamp.Assignment(selected),
            StandAction.MoveVenueBooking, new(selected.Scope, Destination: selected.Scope));

    private static ObservedVenueBookingMove Denied(VenueBookingMovePhase phase) =>
        new(VenueBookingMoveStatus.Unavailable, phase);
}

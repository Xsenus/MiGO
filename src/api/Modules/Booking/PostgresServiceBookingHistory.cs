using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.Booking;

// D5 history only. No operation key, saved document, price book or write method is required.
internal sealed partial class PostgresServiceBookingHistory(NpgsqlDataSource resolver, NpgsqlDataSource reader)
    : IServiceHistoryAccess
{
    public async ValueTask<ServiceHistoryEntry?> FindAsync(VerifiedVenueCalendarContext context,
        ServiceHistoryQuery query, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!query.Valid || ReferenceEquals(resolver, reader) || !PostgresVenueAuthority.ValidContext(context))
            return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = budget.Token;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, context, ct))
                return null;
            var session = context.Session;
            var scope = new BookingSelection(new(session.Scope.TenantId, RoleScopeKind.Venue, query.Venue),
                session.Scope.AccountId);
            await using var c = await reader.OpenConnectionAsync(ct);
            await using var attempt = await PostgresAccessAttempt.BeginAsync(c, session.Scope, VenueSessionAuthority.Durable, ct);
            var tx = attempt.Transaction;
            await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms'", c, tx))
                await mode.ExecuteNonQueryAsync(ct);
            if (!await ConfirmationAccess.EnterTenantAsync(c, attempt, session.Scope, ct))
                return null;
            var authority = await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct);
            if (authority is null || !await ConfirmationAccess.BindVenueAsync(c, tx, query.Venue, ct))
                return null;
            if (query.Site is { } site && (site.Tenant != session.Scope.TenantId || site.Venue != query.Venue ||
                !site.Valid || !await MatchesSiteAsync(c, tx, site, authority, session.SessionId, ct)))
                return null;

            var match = new ServiceHistoryMatch(context, query);
            await using (var command = Candidates(c, tx, scope, query))
            await using (var rows = await command.ExecuteReaderAsync(ct))
            {
                while (await rows.ReadAsync(ct))
                    if (!match.Inspect(rows.GetGuid(0), rows.GetString(1), rows.GetFieldValue<byte[]>(2),
                            rows.GetString(3), rows.GetString(4)))
                        return null;
            }
            // Check the installed recorder while holding the receipt relation lock, and check access
            // again after any waits. Only the original summary leaves the read-only transaction.
            if (!await ConfirmationProfile.EffectsReadyAsync(c, tx, ct) ||
                await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
                return null;
            await tx.RollbackAsync(ct);
            ct.ThrowIfCancellationRequested();
            return match.Result;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return null;
        }
    }

    // One scoped projection for either access path. A booking has a unique D4 receipt per tenant.
    // EXISTS avoids counting the court and the coach twice. Neither type nor buffer is taken from the client.
    internal static NpgsqlCommand Candidates(NpgsqlConnection c, NpgsqlTransaction tx, BookingSelection scope,
        ServiceHistoryQuery query)
    {
        if (!scope.Valid || !query.Valid || query.Venue != scope.Scope.VenueId)
            throw new ArgumentException("Expected a complete venue history query.", nameof(query));
        const string select = """
            SELECT r.booking_id,r.command_key,r.fingerprint,p.checksum,p.payload
            FROM migo_d4_confirm.receipt r
            JOIN migo_d5_availability.service_price p
              USING (tenant_id,venue_id,principal_id,booking_id,snapshot_id)
            WHERE r.tenant_id=@tenant AND r.venue_id=@venue AND r.principal_id=@subject
              AND r.operation='confirm_booking' AND pg_catalog.current_setting('transaction_read_only')='on'
            """;
        const string atTime = """
            EXISTS (
                SELECT FROM migo_booking.snapshot_requirement s
                WHERE (s.tenant_id,s.venue_id,s.booking_id,s.snapshot_id) =
                      (r.tenant_id,r.venue_id,r.booking_id,r.snapshot_id)
                  AND s.during @> @instant)
            """;
        var condition = query.Booking.HasValue ? "r.booking_id=@booking" : atTime;
        var q = new NpgsqlCommand(select + " AND " + condition + " LIMIT @limit", c, tx);
        PostgresVenueAuthority.AddScope(q, scope);
        q.Parameters.AddWithValue("subject", scope.SubjectId);
        q.Parameters.AddWithValue("limit", ServiceHistoryMatch.Limit + 1);
        if (query.Booking is Guid booking)
            q.Parameters.AddWithValue("booking", booking);
        else
            q.Parameters.AddWithValue("instant", query.Start!.Value.ToUniversalTime());
        return q;
    }
}

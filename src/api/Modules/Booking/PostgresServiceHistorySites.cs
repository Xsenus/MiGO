using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Api.Modules.Booking;

internal sealed partial class PostgresServiceBookingHistory
{
    // Login checks the issuer's D2 assignment. The D4 permission for each individual
    // venue remains a separate requirement of the directory and the actual lookup.
    internal async ValueTask<HistoryStaffSessions.Access> CheckStaffAsync(HistoryStaffSessions.Assignment staff,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var actor = staff.Actor;
        if (!PostgresVenueAuthority.ValidContext(actor) || staff.Venue == Guid.Empty || ReferenceEquals(resolver, reader))
            return new(SessionVerification.Unconfirmed);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = limit.Token;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, actor, ct)) return new(SessionVerification.Unconfirmed);
            var scope = actor.Session.Scope;
            await using var c = await reader.OpenConnectionAsync(ct);
            await using var attempt = await PostgresAccessAttempt.BeginAsync(c, scope, VenueSessionAuthority.Durable, ct);
            var tx = attempt.Transaction;
            await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms'", c, tx))
                await mode.ExecuteNonQueryAsync(ct);
            if (!await attempt.BindAsync(scope, ct)) return new(SessionVerification.Unavailable);
            var selected = new BookingSelection(new(scope.TenantId, RoleScopeKind.Venue, staff.Venue), scope.AccountId);
            var stamp = await PostgresVenueAuthority.ObserveVenueAsync(tx, selected, actor.Session.SessionId, ct);
            await tx.RollbackAsync(ct);
            return stamp is null ? new(SessionVerification.Unconfirmed) : new(SessionVerification.Current, stamp);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return new(SessionVerification.Unavailable);
        }
    }

    // One scoped lookup per authorized venue, with all configured courts checked in one statement.
    // RLS allows only the current venue. No direct read of the resource directory is required.
    private static async Task<bool> MatchesSiteAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        HistoryVenue site, PostgresVenueAuthority.ConfirmStamp authority, Guid session, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT v.timezone_name = @zone AND NOT EXISTS (
                SELECT FROM pg_catalog.unnest(@courts) AS r(id)
                WHERE migo_d5_bridge.matches_placement(r.id, NULL::uuid, @admission, @permission, @session) IS NOT TRUE)
            FROM migo_catalog.venue v
            WHERE v.tenant_id=@tenant AND v.id=@venue AND pg_catalog.current_setting('transaction_read_only')='on'
            """, c, tx);
        q.Parameters.AddWithValue("zone", site.Zone);
        q.Parameters.AddWithValue("courts", site.Courts);
        q.Parameters.AddWithValue("admission", authority.Admission);
        q.Parameters.AddWithValue("permission", authority.Permission);
        q.Parameters.AddWithValue("session", session);
        q.Parameters.AddWithValue("tenant", site.Tenant);
        q.Parameters.AddWithValue("venue", site.Venue);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    public async ValueTask<Guid[]?> AllowedAsync(VerifiedVenueCalendarContext actor,
        HistoryVenue[] candidates, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var session = actor.Session;
        if (!PostgresVenueAuthority.ValidContext(actor) || ReferenceEquals(resolver, reader) ||
            candidates.Length is 0 or > 32 || candidates.Any(v => !v.Valid || v.Tenant != session.Scope.TenantId) ||
            candidates.DistinctBy(v => v.Venue).Count() != candidates.Length) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = limit.Token;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, actor, ct)) return [];
            await using var c = await reader.OpenConnectionAsync(ct);
            await using var attempt = await PostgresAccessAttempt.BeginAsync(c, session.Scope, VenueSessionAuthority.Durable, ct);
            var tx = attempt.Transaction;
            await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms'", c, tx))
                await mode.ExecuteNonQueryAsync(ct);
            if (!await ConfirmationAccess.EnterTenantAsync(c, attempt, session.Scope, ct)) return null;

            var sites = candidates.ToDictionary(v => v.Venue);
            var ids = sites.Keys.ToArray();
            var before = await PostgresVenueAuthority.ConfirmVenuesAsync(tx, session, ids, ct);
            if (before is null) return null;
            foreach (var allowed in before)
            {
                if (!sites.TryGetValue(allowed.Venue, out var site) ||
                    !await ConfirmationAccess.BindVenueAsync(c, tx, site.Venue, ct) ||
                    !await MatchesSiteAsync(c, tx, site, allowed.Authority, session.SessionId, ct))
                    return null;
            }
            var after = await PostgresVenueAuthority.ConfirmVenuesAsync(tx, session, ids, ct);
            await tx.RollbackAsync(ct);
            ct.ThrowIfCancellationRequested();
            return after is not null && before.SequenceEqual(after) ? before.Select(v => v.Venue).ToArray() : null;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            return null;
        }
    }
}

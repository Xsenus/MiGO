using System.Diagnostics;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;
using Npgsql;

namespace MiGO.Api.Modules.Booking;

// D5 history only. No operation key, saved document, price book or write method is required.
internal sealed partial class PostgresServiceBookingHistory(NpgsqlDataSource resolver, NpgsqlDataSource reader)
    : IServiceHistoryAccess
{
    // Internal comparison on the disposable stand only. Neither request nor configuration can select it.
    internal bool UnpreparedTimeControl { get; init; }

    public async ValueTask<ServiceHistoryEntry?> FindAsync(VerifiedVenueCalendarContext context,
        ServiceHistoryQuery query, CancellationToken cancellation) =>
        (await FindMatchAsync(context, query, cancellation)).Match?.Result;

    public async ValueTask<ServiceHistoryLookup> LookupAsync(VerifiedVenueCalendarContext context,
        ServiceHistoryQuery query, CancellationToken cancellation)
    {
        var result = await FindMatchAsync(context, query, cancellation);
        return new(result.Match?.Result, result.Unavailable);
    }

    // A separate internal path for the author of a pending draft. Neither the general
    // history interface nor its HTTP summary exposes the underlying price document.
    internal async ValueTask<ServiceReceiptPreview?> PreviewAsync(VerifiedVenueCalendarContext context,
        ServiceHistoryQuery query, VenueTariffEditor editor, TariffOperator staff,
        VenueTariffEditor.Draft draft, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!query.Valid ||
            ServiceTariffPreview.Pending.Begin(context, query.Venue, editor, staff, draft) is not { } pending)
            return null;
        var (match, _) = await FindMatchAsync(context, query, ct);
        ct.ThrowIfCancellationRequested();
        return match?.Preview(pending, ct);
    }

    internal async ValueTask<ServiceReceiptComparison?> CompareAsync(VerifiedVenueCalendarContext context,
        ServiceHistoryQuery query, VenueTariffEditor editor, TariffOperator staff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!query.Valid ||
            ServiceTariffComparison.Inspection.Begin(context, query.Venue, editor, staff) is not { } inspection)
            return null;
        var (match, _) = await FindMatchAsync(context, query, ct);
        ct.ThrowIfCancellationRequested();
        return match?.Compare(inspection, ct);
    }

    private async ValueTask<(ServiceHistoryMatch? Match, bool Unavailable)> FindMatchAsync(VerifiedVenueCalendarContext context,
        ServiceHistoryQuery query, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!query.Valid || ReferenceEquals(resolver, reader) || !PostgresVenueAuthority.ValidContext(context))
            return default;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = budget.Token;
        var started = Stopwatch.GetTimestamp();
        var times = new ServiceHistoryMetrics.Phases();
        var completed = false;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, context, ct))
                return default;
            times.Route = Stopwatch.GetElapsedTime(started);
            var session = context.Session;
            var scope = new BookingSelection(new(session.Scope.TenantId, RoleScopeKind.Venue, query.Venue),
                session.Scope.AccountId);
            var phase = Stopwatch.GetTimestamp();
            await using var c = await reader.OpenConnectionAsync(ct);
            times.Acquire = Stopwatch.GetElapsedTime(phase);
            await using var attempt = await PostgresAccessAttempt.BeginAsync(c, session.Scope, VenueSessionAuthority.Durable, ct);
            var tx = attempt.Transaction;
            await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms'", c, tx))
                await mode.ExecuteNonQueryAsync(ct);
            phase = Stopwatch.GetTimestamp();
            if (!await ConfirmationAccess.EnterTenantAsync(c, attempt, session.Scope, ct))
                return default;
            times.Tenant = Stopwatch.GetElapsedTime(phase);
            phase = Stopwatch.GetTimestamp();
            var authority = await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, session.SessionId, ct);
            times.Permission = Stopwatch.GetElapsedTime(phase);
            if (authority is null || !await ConfirmationAccess.BindVenueAsync(c, tx, query.Venue, ct))
                return default;
            if (query.Site is { } site && (site.Tenant != session.Scope.TenantId || site.Venue != query.Venue ||
                !site.Valid || !await MatchesSiteAsync(c, tx, site, authority, session.SessionId, ct)))
                return default;

            phase = Stopwatch.GetTimestamp();
            var match = new ServiceHistoryMatch(context, query);
            await using (var command = Candidates(c, tx, scope, query, UnpreparedTimeControl))
            {
                // Only the measured time lookup reuses a plan. Rebind every scope and
                // instant on this transaction and keep checking the document itself.
                if (!query.Booking.HasValue && !UnpreparedTimeControl) await command.PrepareAsync(ct);
                await using var rows = await command.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                    if (!match.Inspect(rows.GetGuid(0), rows.GetString(1), rows.GetFieldValue<byte[]>(2),
                            rows.GetString(3), rows.GetString(4)))
                        return default;
            }
            times.Candidates = Stopwatch.GetElapsedTime(phase);
            // Check the installed recorder while holding the receipt relation lock, and check access
            // again after any waits. The operation key and raw document stay in this reader.
            phase = Stopwatch.GetTimestamp();
            var recorderReady = await ConfirmationProfile.HistoryEffectsReadyAsync(c, tx, ct);
            times.Recorder = Stopwatch.GetElapsedTime(phase);
            phase = Stopwatch.GetTimestamp();
            var current = await PostgresVenueAuthority.ObserveHistoryPermissionAsync(c, tx, scope, session.SessionId, ct);
            times.Permission += Stopwatch.GetElapsedTime(phase);
            await tx.RollbackAsync(ct);
            ct.ThrowIfCancellationRequested();
            var outcome = match.Finish(authority, current, recorderReady);
            completed = outcome.Match is not null;
            return outcome;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            completed = false;
            cancellation.ThrowIfCancellationRequested();
            // The caller can retry an interrupted read. Never forward provider details or a partial match.
            return (null, true);
        }
        finally
        {
            // Outside the transaction and after returning the reader to the pool.
            if (completed) ServiceHistoryMetrics.Record(Stopwatch.GetElapsedTime(started), times);
        }
    }

    // One scoped projection for either access path. A booking has a unique D4 receipt per tenant.
    // Every required resource covers the start of play. A buffer on just one member
    // of a pair must not consume a candidate. The verified price still decides the exact match.
    internal static NpgsqlCommand Candidates(NpgsqlConnection c, NpgsqlTransaction tx, BookingSelection scope,
        ServiceHistoryQuery query, bool unpreparedTimeControl = false)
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
        // Restrict the search to requirements covering this instant before looking up receipts.
        // Reject partial pairs inside that set. DISTINCT collapses court + coach to one snapshot.
        const string active = """
            WITH active AS MATERIALIZED (
                SELECT DISTINCT s.booking_id,s.snapshot_id
                FROM migo_booking.snapshot_requirement s
                WHERE s.tenant_id=@tenant AND s.venue_id=@venue AND s.during @> @instant
                  AND NOT EXISTS (
                    SELECT FROM migo_booking.snapshot_requirement other
                    WHERE (other.tenant_id,other.venue_id,other.booking_id,other.snapshot_id) =
                          (s.tenant_id,s.venue_id,s.booking_id,s.snapshot_id)
                      AND NOT (other.during @> @instant)))
            """;
        // A semi-join may compare every receipt to every price before testing membership.
        // Keep both key predicates inside a bounded lookup per active snapshot. The outer
        // limit still includes the overflow row across ALL snapshots at this instant.
        const string atTime = $"""
            /* migo_d5_history_at_time */ {active}
            SELECT hit.booking_id,hit.command_key,hit.fingerprint,hit.checksum,hit.payload
            FROM active a
            CROSS JOIN LATERAL (
                {select}
                  AND r.booking_id=a.booking_id AND r.snapshot_id=a.snapshot_id
                LIMIT @limit
            ) hit
            LIMIT @limit
            """;
        // Distinct constant text prevents reuse of a prepared plan by the control on the same connector.
        var sql = query.Booking.HasValue ? select + " AND r.booking_id=@booking LIMIT @limit"
            : unpreparedTimeControl ? "/* unprepared */ " + atTime : atTime;
        var q = new NpgsqlCommand(sql, c, tx);
        PostgresVenueAuthority.AddScope(q, scope);
        q.Parameters.AddWithValue("subject", scope.SubjectId);
        q.Parameters.AddWithValue("limit", query.CandidateLimit + 1);
        if (query.Booking is Guid booking)
            q.Parameters.AddWithValue("booking", booking);
        else
            q.Parameters.AddWithValue("instant", query.Start!.Value.ToUniversalTime());
        return q;
    }
}

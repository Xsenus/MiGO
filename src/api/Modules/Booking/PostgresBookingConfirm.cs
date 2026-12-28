using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Api.Modules.Booking;

internal readonly record struct ConfirmResource(Guid Id, int Before, int After)
{
    internal bool Valid => Id != Guid.Empty && Before is >= 0 and <= 86400 && After is >= 0 and <= 86400;
}

internal readonly record struct ConfirmWindow(Guid Id, ScheduleWindow Time);

internal readonly record struct ConfirmBookingCommand(Guid Venue, ConfirmResource Court, ConfirmResource? Coach,
    DateTimeOffset Start, DateTimeOffset End, string Key)
{
    internal const string Operation = "confirm_booking";
    internal bool Valid => Venue != Guid.Empty && Court.Valid &&
        (Coach is not { } c || c.Valid && c.Id != Court.Id) &&
        Start.UtcTicks > 0 && End.UtcTicks < DateTime.MaxValue.Ticks &&
        Start.UtcTicks < End.UtcTicks && Start.UtcTicks % 10 == 0 && End.UtcTicks % 10 == 0 &&
        Key is { Length: >= 1 and <= 64 } && Key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    // A replay looks up the original intent even if its padded intervals cannot be allocated today.
    // Always validate the whole pair before taking a resource lock or reading any resource policy.
    internal (ConfirmWindow Court, ConfirmWindow? Coach)? PaddedWindows()
    {
        if (!Valid || Expand(Court, Start.UtcTicks, End.UtcTicks) is not { } court)
            return null;
        if (Coach is not { } trainer)
            return (court, null);
        return Expand(trainer, Start.UtcTicks, End.UtcTicks) is { } coach ? (court, coach) : null;

        static ConfirmWindow? Expand(ConfirmResource resource, long start, long end)
        {
            // Valid bounds each buffer at 86400 seconds. Never round to a different PostgreSQL microsecond.
            long lo = start - resource.Before * TimeSpan.TicksPerSecond;
            long hi = end + resource.After * TimeSpan.TicksPerSecond;
            if (lo <= DateTime.MinValue.Ticks || hi >= DateTime.MaxValue.Ticks)
                return null;
            return new(resource.Id, new(new DateTimeOffset(lo, TimeSpan.Zero), new DateTimeOffset(hi, TimeSpan.Zero)));
        }
    }

    internal byte[] Fingerprint()
    {
        // Тип, абсолютные UTC-микросекунды и оба буфера составляют намерение; идентификаторы результата и транспорт — нет.
        var coach = Coach is { } c
            ? string.Create(CultureInfo.InvariantCulture, $"{c.Id:D}:{c.Before}:{c.After}")
            : "none";
        var canonical = string.Create(CultureInfo.InvariantCulture,
            $"confirm_booking:v1\nVenue={Venue:D}\nCourt={Court.Id:D}:{Court.Before}:{Court.After}\nCoach={coach}\nFrom={Start.UtcTicks / 10}\nTo={End.UtcTicks / 10}\n");
        return SHA256.HashData(Encoding.ASCII.GetBytes(canonical));
    }
}

internal enum ConfirmBookingStatus { Confirmed, Unavailable, Busy, Indeterminate }
internal enum ConfirmBookingPhase
{
    NoAccess, FirstAccessDenied, ReceiptMismatch, PreWriteAccessDenied, PostWriteAccessDenied, Committed, Replayed,
    Reconciled, MissingReceipt, BusyBeforeCourt, BusyAfterCourt, StoreUnavailable, UnknownCommit,
    AvailabilityRejected, AvailabilityChanged, EffectsUnavailable,
}
internal readonly record struct ConfirmBookingReceipt(Guid Booking, Guid Snapshot, Guid Venue);
internal readonly record struct ConfirmBookingResult(ConfirmBookingStatus Status, ConfirmBookingReceipt? Receipt = null);
internal readonly record struct ObservedConfirm(ConfirmBookingResult Result, ConfirmBookingPhase Phase,
    AvailabilityDecision? Availability = null);
internal readonly record struct ConfirmPendingAttempt(int BackendPid, string Xid);

// Доверенный изолированный D4. Не регистрируется в DI, не принимает cookie/HTTP и не выдаёт реальных прав.
internal sealed class PostgresBookingConfirm(NpgsqlDataSource resolver, NpgsqlDataSource writer,
    ConfirmAvailabilityMode availabilityMode = ConfirmAvailabilityMode.Persisted)
    : IBookingConfirmationLookup
{
    internal async ValueTask<ConfirmBookingResult> ConfirmAsync(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand command, CancellationToken ct) =>
        (await ConfirmObservedAsync(context, command, ct)).Result;

    internal ValueTask<ObservedConfirm> ConfirmObservedAsync(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand command, CancellationToken ct,
        Func<ConfirmPendingAttempt, CancellationToken, ValueTask>? pending = null) =>
        RunAsync(context, command, false, ct, pending);

    async ValueTask<ConfirmationLookupResult> IBookingConfirmationLookup.LookupAsync(
        VerifiedVenueCalendarContext context, ConfirmBookingCommand original, CancellationToken cancellation) =>
        ConfirmationLookupResult.From(await ReconcileAsync(context, original, cancellation), original.Venue);

    internal ValueTask<ObservedConfirm> ReconcileAsync(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand command, CancellationToken ct) => RunAsync(context, command, true, ct, null);

    private async ValueTask<ObservedConfirm> RunAsync(VerifiedVenueCalendarContext context, ConfirmBookingCommand command,
        bool reconcile, CancellationToken cancellation, Func<ConfirmPendingAttempt, CancellationToken, ValueTask>? pending)
    {
        cancellation.ThrowIfCancellationRequested();
        if (ReferenceEquals(resolver, writer) || !command.Valid || !PostgresVenueAuthority.ValidContext(context) ||
            ConfirmationProfile.Resolve(availabilityMode) is not { } profile)
            return Denied(ConfirmBookingPhase.NoAccess);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = budget.Token;
        bool insertedCourt = false, committing = false;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, context, ct))
                return Denied(ConfirmBookingPhase.NoAccess);
            var session = context.Session;
            var scope = new BookingSelection(new(session.Scope.TenantId, RoleScopeKind.Venue, command.Venue), session.Scope.AccountId);
            await using var c = await writer.OpenConnectionAsync(ct);
            await using var attempt = await PostgresAccessAttempt.BeginAsync(c, session.Scope, VenueSessionAuthority.Durable, ct);
            var tx = attempt.Transaction;
            if (reconcile)
                await ExecuteAsync(c, tx, "SET TRANSACTION READ ONLY", ct);
            await ExecuteAsync(c, tx, "SET LOCAL lock_timeout='2500ms'", ct);
            if (!await attempt.BindAsync(session.Scope, ct))
                return Denied(ConfirmBookingPhase.NoAccess);

            // Только доверенные участники: tenant gate → actual sorted resource keys → booking rows.
            await using (var gate = new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()", c, tx))
                if (await gate.ExecuteScalarAsync(ct) is not true)
                    return Denied(ConfirmBookingPhase.NoAccess);
            var authority = await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct);
            if (authority is null)
                return Denied(ConfirmBookingPhase.FirstAccessDenied); // До любого обращения к receipt.

            await using (var scopeVenue = new NpgsqlCommand("SELECT pg_catalog.set_config('migo.d4_venue_id',@venue,true)", c, tx))
            {
                scopeVenue.Parameters.AddWithValue("venue", command.Venue.ToString("D"));
                await scopeVenue.ExecuteNonQueryAsync(ct);
            }

            if (!await profile.MatchesDatabaseAsync(c, tx, ct))
                return Denied(ConfirmBookingPhase.NoAccess);
            var fingerprint = command.Fingerprint();
            var previous = await FindReceiptAsync(c, tx, scope, command, reconcile, ct);
            // The receipt SELECT has already acquired the relation lock. Never switch profiles
            // when the required recorder is absent, even on an explicit replay.
            if (profile.RequireEffects && !await ConfirmationProfile.EffectsReadyAsync(c, tx, ct))
                return reconcile || previous is not null
                    ? Unknown(ConfirmBookingPhase.EffectsUnavailable)
                    : Denied(ConfirmBookingPhase.EffectsUnavailable);
            if (previous is { } known)
            {
                if (!CryptographicOperations.FixedTimeEquals(known.Fingerprint, fingerprint))
                    return reconcile ? Unknown(ConfirmBookingPhase.ReceiptMismatch) : Denied(ConfirmBookingPhase.ReceiptMismatch);
                if (await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
                    return Denied(ConfirmBookingPhase.PostWriteAccessDenied);
                await tx.CommitAsync(ct);
                return new(new(ConfirmBookingStatus.Confirmed, known.Receipt),
                    reconcile ? ConfirmBookingPhase.Reconciled : ConfirmBookingPhase.Replayed);
            }
            if (reconcile)
                return Unknown(ConfirmBookingPhase.MissingReceipt); // Не разрешает вызвать INSERT после неопределённого COMMIT.

            if (command.PaddedWindows() is not { } windows)
                return new(new(ConfirmBookingStatus.Unavailable), ConfirmBookingPhase.AvailabilityRejected,
                    AvailabilityDecision.Unavailable);
            Guid[] resources = windows.Coach is { } coach ? [windows.Court.Id, coach.Id] : [windows.Court.Id];
            await PostgresLedgerInsert.LockAsync(c, tx, scope.Scope.TenantId, resources, ct);
            if (await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
                return Denied(ConfirmBookingPhase.PreWriteAccessDenied); // TTL проверен после ожидания всех ресурсов.

            PostgresEffectiveAvailability? policy = null;
            long policyRevision = 0;
            if (profile.CheckSchedule)
            {
                policy = new(c, tx);
                var admitted = await policy.EvaluateAsync(scope.Scope.TenantId, command, authority, session.SessionId, ct);
                if (admitted.Decision != AvailabilityDecision.Eligible)
                    return new(new(admitted.Decision == AvailabilityDecision.Occupied
                        ? ConfirmBookingStatus.Busy : ConfirmBookingStatus.Unavailable),
                        ConfirmBookingPhase.AvailabilityRejected, admitted.Decision);
                policyRevision = admitted.Revision;
                if (!await policy.StillCurrentAsync(scope.Scope.TenantId, command.Venue, policyRevision, ct))
                    return Denied(ConfirmBookingPhase.AvailabilityChanged);
                if (await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
                    return Denied(ConfirmBookingPhase.PreWriteAccessDenied);
            }

            var receipt = new ConfirmBookingReceipt(Guid.NewGuid(), Guid.NewGuid(), command.Venue);
            if (!await ClaimAsync(c, tx, scope, command, receipt, fingerprint, ct))
                return Denied(ConfirmBookingPhase.ReceiptMismatch); // Например, невидимый receipt того же ключа в иной venue.
            var header = new LedgerInsertHeader(scope.Scope.TenantId, command.Venue, receipt.Booking, receipt.Snapshot,
                command.Start.ToUniversalTime(), command.End.ToUniversalTime(), command.Coach is not null);
            await PostgresLedgerInsert.InsertHeaderAsync(c, tx, header, ct);
            await PostgresLedgerInsert.InsertAllocationAsync(c, tx, header, Allocation(command.Court), false, ct);
            insertedCourt = true;
            if (command.Coach is { } promised)
                await PostgresLedgerInsert.InsertAllocationAsync(c, tx, header, Allocation(promised), true, ct);

            // Resolve the deferred receipt -> audit -> outbox obligations while rollback
            // is still unambiguous. Recheck the schedule and the session after this wait.
            if (profile.RequireEffects)
                await ExecuteAsync(c, tx, "SET CONSTRAINTS ALL IMMEDIATE", ct);
            if (pending is not null)
                await pending(await ObservePendingAsync(c, tx, scope, command, receipt, ct), ct);
            if (policy is not null && !await policy.StillCurrentAsync(scope.Scope.TenantId, command.Venue, policyRevision, ct))
                return Denied(ConfirmBookingPhase.AvailabilityChanged);
            if (await PostgresVenueAuthority.ObserveConfirmAsync(c, tx, scope, session.SessionId, ct) != authority)
                return Denied(ConfirmBookingPhase.PostWriteAccessDenied);
            ct.ThrowIfCancellationRequested();
            committing = true;
            await tx.CommitAsync(ct);
            return new(new(ConfirmBookingStatus.Confirmed, receipt), ConfirmBookingPhase.Committed);
        }
        catch (PostgresException ex) when (!committing && ex.SqlState == PostgresErrorCodes.ExclusionViolation &&
                                           ex.ConstraintName == "d3_no_overlap")
        {
            return new(new(ConfirmBookingStatus.Busy),
                insertedCourt ? ConfirmBookingPhase.BusyAfterCourt : ConfirmBookingPhase.BusyBeforeCourt);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            if (committing)
                return Unknown(ConfirmBookingPhase.UnknownCommit); // Не повторяем команду автоматически.
            cancellation.ThrowIfCancellationRequested();
            return reconcile ? Unknown(ConfirmBookingPhase.StoreUnavailable) : Denied(ConfirmBookingPhase.StoreUnavailable);
        }
    }

    private static LedgerResourceInsert Allocation(ConfirmResource r) => new(r.Id, Guid.NewGuid(), Guid.NewGuid(), r.Before, r.After);
    private sealed record Stored(ConfirmBookingReceipt Receipt, byte[] Fingerprint);

    private static async Task<Stored?> FindReceiptAsync(NpgsqlConnection c, NpgsqlTransaction tx, BookingSelection scope,
        ConfirmBookingCommand command, bool reconcile, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT booking_id,snapshot_id,venue_id,fingerprint
            FROM migo_d4_confirm.receipt
            WHERE tenant_id=@tenant AND principal_id=@subject AND operation=@operation
              AND command_key=@key AND venue_id=@venue
              AND (NOT @reconcile OR pg_catalog.current_setting('transaction_read_only')='on')
            """, c, tx);
        Bind(q, scope, command);
        q.Parameters.AddWithValue("reconcile", reconcile);
        await using var rows = await q.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct)
            ? new(new(rows.GetGuid(0),rows.GetGuid(1),rows.GetGuid(2)),rows.GetFieldValue<byte[]>(3))
            : null;
    }

    private static async Task<bool> ClaimAsync(NpgsqlConnection c, NpgsqlTransaction tx, BookingSelection scope,
        ConfirmBookingCommand command, ConfirmBookingReceipt receipt, byte[] fp, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            INSERT INTO migo_d4_confirm.receipt(tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id)
            VALUES (@tenant,@subject,@operation,@key,@fingerprint,@venue,@booking,@snapshot)
            ON CONFLICT (tenant_id,principal_id,operation,command_key) DO NOTHING
            """, c, tx);
        Bind(q, scope, command);
        q.Parameters.AddWithValue("booking", receipt.Booking);
        q.Parameters.AddWithValue("snapshot", receipt.Snapshot);
        q.Parameters.AddWithValue("fingerprint", fp);
        return await q.ExecuteNonQueryAsync(ct) == 1;
    }

    // Только для Stand: один безопасный сигнал о реальных сохранённых строках, без выдачи реквизитов/данных.
    private static async Task<ConfirmPendingAttempt> ObservePendingAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection scope, ConfirmBookingCommand command, ConfirmBookingReceipt receipt, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT pg_backend_pid(),pg_current_xact_id()::text
            WHERE EXISTS (SELECT FROM migo_booking.booking WHERE tenant_id=@tenant AND id=@booking
                            AND current_snapshot_id=@snapshot AND xmin=pg_current_xact_id()::xid)
              AND EXISTS (SELECT FROM migo_booking.booking_snapshot WHERE tenant_id=@tenant AND booking_id=@booking
                            AND id=@snapshot AND venue_id=@venue AND xmin=pg_current_xact_id()::xid)
              AND (SELECT count(*) FROM migo_booking.snapshot_requirement WHERE tenant_id=@tenant AND booking_id=@booking
                            AND snapshot_id=@snapshot AND venue_id=@venue AND xmin=pg_current_xact_id()::xid)=@allocations
              AND (SELECT count(*) FROM migo_booking.allocation WHERE tenant_id=@tenant AND booking_id=@booking
                            AND snapshot_id=@snapshot AND venue_id=@venue AND xmin=pg_current_xact_id()::xid)=@allocations
              AND EXISTS (SELECT FROM migo_d4_confirm.receipt WHERE tenant_id=@tenant AND principal_id=@subject
                            AND operation=@operation AND command_key=@key AND venue_id=@venue
                            AND booking_id=@booking AND snapshot_id=@snapshot AND xmin=pg_current_xact_id()::xid)
            """, c, tx);
        Bind(q, scope, command);
        q.Parameters.AddWithValue("booking", receipt.Booking);
        q.Parameters.AddWithValue("snapshot", receipt.Snapshot);
        q.Parameters.AddWithValue("allocations", command.Coach is null ? 1 : 2);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            throw new InvalidOperationException("D4 не подтвердила весь набор на одном PostgreSQL XID.");
        return new(r.GetInt32(0),r.GetString(1));
    }

    private static void Bind(NpgsqlCommand q, BookingSelection scope, ConfirmBookingCommand command)
    {
        PostgresVenueAuthority.AddScope(q, scope);
        q.Parameters.AddWithValue("subject", scope.SubjectId);
        q.Parameters.AddWithValue("operation", ConfirmBookingCommand.Operation);
        q.Parameters.AddWithValue("key", command.Key);
    }

    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(sql, c, tx);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static ObservedConfirm Denied(ConfirmBookingPhase phase) => new(new(ConfirmBookingStatus.Unavailable),phase);
    private static ObservedConfirm Unknown(ConfirmBookingPhase phase) => new(new(ConfirmBookingStatus.Indeterminate),phase);
}

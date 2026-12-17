using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace MiGO.Api.Modules.Access;

internal enum VenueBookingMoveStatus { Unavailable, Committed, Indeterminate }
internal enum VenueBookingMovePhase
{
    NoAccess, FirstAccessDenied, PostWriteAccessDenied, RelationshipRejected, ExpectedVersionRejected,
    IntentConflict, NoReceipt, Committed, Replayed, Reconciled, StorageFailure, CommitUnknown, CommitConstraintRejected,
}
internal readonly record struct VenueBookingMoveCommand(Guid Venue, Guid Booking, Guid Item, long ExpectedRevision, string Key)
{
    internal const string Operation = "move_booking_item";

    internal bool Valid => Venue != Guid.Empty && Booking != Guid.Empty && Item != Guid.Empty &&
        ExpectedRevision > 0 && ExpectedRevision < long.MaxValue &&
        Key is { Length: >= 1 and <= 64 } &&
        Key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    // Область хранится отдельным PK: tenant + серверный субъект + операция + ключ.
    // UUID и версия имеют единственное каноническое представление; transport/session не часть намерения.
    internal byte[] Fingerprint() => SHA256.HashData(Encoding.ASCII.GetBytes(string.Create(
        CultureInfo.InvariantCulture, $"move_booking_item:v1\nVenue={Venue:D}\nBooking={Booking:D}\nItem={Item:D}\nRevision={ExpectedRevision}\n")));
}
internal readonly record struct VenueBookingMoveReceipt(Guid Booking, Guid Item, long Revision);
internal readonly record struct VenueBookingMoveResult(VenueBookingMoveStatus Status, VenueBookingMoveReceipt? Receipt = null);
// Наблюдение синтетической пробы: без соединения, ключа или содержимого строки наружу.
internal readonly record struct VenueBookingPendingAttempt(int BackendPid, string Xid);
internal readonly record struct ObservedVenueBookingMove(VenueBookingMoveResult Result, VenueBookingMovePhase Phase);

// Доверенный внутренний адаптер получает уже проверенную область и заимствует открытый lease.
internal readonly record struct ScopedVenueBookingChange(Guid Tenant, Guid Venue, Guid Booking, Guid Item, long ExpectedRevision);
internal interface IScopedVenueBookingCas
{
    ValueTask<int> SetItemAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ScopedVenueBookingChange change, CancellationToken cancellation);
}

// Внутреннее изменение одной связи карточки. Нет привязки к route/DI, запасного DML или права на весь каталог.
internal sealed class PostgresVenueBookingMove(NpgsqlDataSource resolver, NpgsqlDataSource writer, IScopedVenueBookingCas cas,
    VenueSessionAuthority sessionAuthority)
{
    internal async ValueTask<VenueBookingMoveResult> MoveAsync(VerifiedVenueCalendarContext context,
        VenueBookingMoveCommand command, CancellationToken cancellation) =>
        (await MoveObservedAsync(context, command, cancellation)).Result;

    internal async ValueTask<VenueBookingMoveResult> ReconcileAsync(VerifiedVenueCalendarContext context,
        VenueBookingMoveCommand command, CancellationToken cancellation) =>
        (await RunAsync(context, command, reconcile: true, cancellation)).Result;

    internal ValueTask<ObservedVenueBookingMove> MoveObservedAsync(VerifiedVenueCalendarContext context,
        VenueBookingMoveCommand command, CancellationToken cancellation,
        Func<VenueBookingPendingAttempt, CancellationToken, ValueTask>? observePending = null,
        bool beforeFinalAuthority = false) =>
        RunAsync(context, command, reconcile: false, cancellation, observePending, beforeFinalAuthority);

    internal ValueTask<ObservedVenueBookingMove> ReconcileObservedAsync(VerifiedVenueCalendarContext context,
        VenueBookingMoveCommand command, CancellationToken cancellation) =>
        RunAsync(context, command, reconcile: true, cancellation);

    private async ValueTask<ObservedVenueBookingMove> RunAsync(VerifiedVenueCalendarContext context,
        VenueBookingMoveCommand command, bool reconcile, CancellationToken cancellation,
        Func<VenueBookingPendingAttempt, CancellationToken, ValueTask>? observePending = null,
        bool beforeFinalAuthority = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (ReferenceEquals(resolver, writer) || !command.Valid ||
            !PostgresVenueAuthority.Valid(context, command.Venue, command.Booking))
            return Denied(VenueBookingMovePhase.NoAccess);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var ct = deadline.Token;
        var committingWrite = false;
        try
        {
            if (!await PostgresVenueAuthority.MatchesRouteAsync(resolver, context, ct))
                return Denied(VenueBookingMovePhase.NoAccess);
            var session = context.Session;
            var selected = new BookingSelection(new(session.Scope.TenantId, RoleScopeKind.Venue, command.Venue), session.Scope.AccountId);

            await using var c = await writer.OpenConnectionAsync(ct);
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            if (reconcile)
                await ExecuteAsync(c, tx, "SET TRANSACTION READ ONLY", ct);
            await ExecuteAsync(c, tx, "SET LOCAL lock_timeout = '2500ms'", ct);
            if (!await PostgresVenueAuthority.BindAccessScopeAsync(c, tx, session.Scope, sessionAuthority, ct))
                return Denied(VenueBookingMovePhase.NoAccess);

            // Серверный revoke берёт тот же xact-lock до DML. Auth — отдельный SQL после ожидания.
            await using (var gate = new NpgsqlCommand("/* migo-c2-lock */ SELECT migo_c2_gate.lock_current_tenant()", c, tx))
                if (await gate.ExecuteScalarAsync(ct) is not true)
                    return Denied(VenueBookingMovePhase.NoAccess);
            var first = await PostgresVenueAuthority.ObserveAsync(c, tx, selected, session.SessionId, sessionAuthority, ct);
            if (first is null || !Allowed(first, selected))
                return Denied(VenueBookingMovePhase.FirstAccessDenied);
            await BindReceiptScopeAsync(c, tx, selected.SubjectId, command.Venue, ct);

            var fingerprint = command.Fingerprint();
            var stored = await FindReceiptAsync(c, tx, selected, command, reconcile, ct);
            VenueBookingMoveReceipt receipt;
            VenueBookingMovePhase phase;
            if (stored is { } old)
            {
                if (!CryptographicOperations.FixedTimeEquals(fingerprint, old.Fingerprint) ||
                    old.Receipt != new VenueBookingMoveReceipt(command.Booking, command.Item, command.ExpectedRevision + 1))
                    return reconcile
                        ? new(new(VenueBookingMoveStatus.Indeterminate), VenueBookingMovePhase.IntentConflict)
                        : Denied(VenueBookingMovePhase.IntentConflict);
                receipt = old.Receipt;
                phase = reconcile ? VenueBookingMovePhase.Reconciled : VenueBookingMovePhase.Replayed;
            }
            else if (reconcile)
            {
                // Отсутствие видимой квитанции никогда не разрешает повтора эффекта.
                return new(new(VenueBookingMoveStatus.Indeterminate), VenueBookingMovePhase.NoReceipt);
            }
            else
            {
                receipt = new(command.Booking, command.Item, command.ExpectedRevision + 1);
                // Сначала claim готового результата, но ни claim, ни эффект не видны до общего COMMIT.
                // Unique также блокирует конфликт со скрытой другой venue. В той же tx затем проверяем CAS.
                if (!await ClaimAsync(c, tx, selected, command, fingerprint, receipt, ct))
                    return Denied(VenueBookingMovePhase.IntentConflict);
                var change = new ScopedVenueBookingChange(selected.Scope.TenantId, command.Venue, command.Booking,
                    command.Item, command.ExpectedRevision);
                if (await cas.SetItemAsync(c, tx, change, ct) != 1 ||
                    !await ConfirmItemRevisionAsync(c, tx, selected, receipt, ct))
                    return Denied(VenueBookingMovePhase.ExpectedVersionRejected);
                if (!await AppendTransitionAsync(c, tx, selected, receipt, ct))
                    return Denied(VenueBookingMovePhase.StorageFailure);
                phase = VenueBookingMovePhase.Committed;
            }

            if (phase == VenueBookingMovePhase.Committed && observePending is not null && beforeFinalAuthority)
                await observePending(await ObservePendingAsync(c, tx, selected, command, receipt, fingerprint, ct), ct);
            // Свежее время и полномочия после всех четырёх записей, под тем же lock.
            // Изменение Data своей командой не меняет auth tuple.
            var last = await PostgresVenueAuthority.ObserveAsync(c, tx, selected, session.SessionId, sessionAuthority, ct);
            if (last is null || !first.SameAccess(last) || !Allowed(last, selected))
                return Denied(VenueBookingMovePhase.PostWriteAccessDenied);
            if (phase == VenueBookingMovePhase.Committed && observePending is not null && !beforeFinalAuthority)
                await observePending(await ObservePendingAsync(c, tx, selected, command, receipt, fingerprint, ct), ct);
            ct.ThrowIfCancellationRequested();
            committingWrite = phase == VenueBookingMovePhase.Committed;
            await tx.CommitAsync(ct);
            return new(new(VenueBookingMoveStatus.Committed, receipt), phase);
        }
        catch (PostgresException error) when (!committingWrite && error.SqlState == "23503" &&
                                              error.ConstraintName == "c2_booking_item")
        {
            return Denied(VenueBookingMovePhase.RelationshipRejected);
        }
        catch (PostgresException error) when (committingWrite && error.SqlState == "23514")
        {
            // Оставляем консервативный внешний исход; отдельная внутренняя фаза нужна для точной пробы PostgreSQL.
            return new(new(VenueBookingMoveStatus.Indeterminate), VenueBookingMovePhase.CommitConstraintRejected);
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            // На уровне клиента исключение при COMMIT не доказывает откат. Никогда не повторяем автоматически.
            if (committingWrite)
                return new(new(VenueBookingMoveStatus.Indeterminate), VenueBookingMovePhase.CommitUnknown);
            cancellation.ThrowIfCancellationRequested();
            // Недоступное хранилище не является отрицательным подтверждением команды.
            return reconcile
                ? new(new(VenueBookingMoveStatus.Indeterminate), VenueBookingMovePhase.StorageFailure)
                : Denied(VenueBookingMovePhase.StorageFailure);
        }
    }

    private static async Task<bool> AppendTransitionAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection selected, VenueBookingMoveReceipt receipt, CancellationToken ct)
    {
        // Константы вида/формата и время задаёт БД; команда не передаёт сюда user/key/item/body.
        await using var audit = new NpgsqlCommand("""
            INSERT INTO migo_c7_effect.audit_transition (tenant_id,venue_id,booking_id,booking_revision)
            SELECT tenant_id,venue_id,id,revision FROM migo_c1_read.booking
            WHERE tenant_id=@tenant AND venue_id=@venue AND id=@booking AND revision=@revision
            """, c, tx);
        BindEffect(audit);
        if (await audit.ExecuteNonQueryAsync(ct) != 1)
            return false;
        await using var outbox = new NpgsqlCommand("""
            INSERT INTO migo_c7_effect.outbox_event (tenant_id,venue_id,booking_id,booking_revision)
            VALUES (@tenant,@venue,@booking,@revision)
            """, c, tx);
        BindEffect(outbox);
        return await outbox.ExecuteNonQueryAsync(ct) == 1;

        void BindEffect(NpgsqlCommand command)
        {
            PostgresVenueAuthority.AddScope(command, selected);
            command.Parameters.AddWithValue("booking", receipt.Booking);
            command.Parameters.AddWithValue("revision", receipt.Revision);
        }
    }

    // SetItemAsync возвращает число строк. PostgreSQL-триггер поднимает версию, поэтому сверяем факт,
    // а не присваиваем его из ожидаемой версии клиента или из кэша EF.
    private static async Task<bool> ConfirmItemRevisionAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection selected, VenueBookingMoveReceipt receipt, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM migo_c1_read.booking WHERE tenant_id=@tenant AND venue_id=@venue
                           AND id=@booking AND item_id=@item AND revision=@revision)
            """, c, tx);
        PostgresVenueAuthority.AddScope(q, selected);
        q.Parameters.AddWithValue("booking", receipt.Booking);
        q.Parameters.AddWithValue("item", receipt.Item);
        q.Parameters.AddWithValue("revision", receipt.Revision);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    // Только явная внутренняя stand-проба; штатный путь и read-only сверка не делают этот SELECT.
    private static async Task<VenueBookingPendingAttempt> ObservePendingAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection selected, VenueBookingMoveCommand command, VenueBookingMoveReceipt receipt, byte[] fingerprint,
        CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT pg_backend_pid(), pg_current_xact_id()::text
            WHERE EXISTS (SELECT FROM migo_c1_read.booking WHERE tenant_id=@tenant AND venue_id=@venue
                          AND id=@booking AND item_id=@item AND revision=@revision AND xmin=pg_current_xact_id()::xid)
              AND EXISTS (SELECT FROM migo_c3_receipt.move_receipt WHERE tenant_id=@tenant AND venue_id=@venue
                          AND principal_id=@principal AND operation=@op AND command_key=@key AND fingerprint=@fingerprint
                          AND booking_id=@booking AND item_id=@item AND resulting_revision=@revision AND xmin=pg_current_xact_id()::xid)
              AND EXISTS (SELECT FROM migo_c7_effect.audit_transition WHERE tenant_id=@tenant AND venue_id=@venue
                          AND booking_id=@booking AND booking_revision=@revision AND event_kind='booking.item_moved'
                          AND event_version=1 AND xmin=pg_current_xact_id()::xid)
              AND EXISTS (SELECT FROM migo_c7_effect.outbox_event WHERE tenant_id=@tenant AND venue_id=@venue
                          AND booking_id=@booking AND booking_revision=@revision AND event_kind='booking.item_moved'
                          AND event_version=1 AND xmin=pg_current_xact_id()::xid)
            """, c, tx);
        AddKeyParameters(q, selected, command);
        q.Parameters.AddWithValue("fingerprint", fingerprint);
        q.Parameters.AddWithValue("booking", receipt.Booking);
        q.Parameters.AddWithValue("item", receipt.Item);
        q.Parameters.AddWithValue("revision", receipt.Revision);
        await using var row = await q.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct))
            throw new InvalidOperationException("Нет ожидаемого предварительного результата транзакции.");
        return new(row.GetInt32(0), row.GetString(1));
    }

    private sealed record StoredReceipt(byte[] Fingerprint, VenueBookingMoveReceipt Receipt);

    private static async Task<StoredReceipt?> FindReceiptAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        BookingSelection selected, VenueBookingMoveCommand command, bool reconcile, CancellationToken ct)
    {
        await using var get = new NpgsqlCommand("""
            /* migo-c3-receipt */
            SELECT fingerprint, booking_id, item_id, resulting_revision
            FROM migo_c3_receipt.move_receipt
            WHERE tenant_id=@tenant AND venue_id=@venue AND principal_id=@principal AND operation=@op AND command_key=@key
                  AND (NOT @reconcile OR current_setting('transaction_read_only')='on')
            """, c, tx);
        AddKeyParameters(get, selected, command);
        get.Parameters.AddWithValue("reconcile", reconcile);
        await using var rows = await get.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct) ? new(rows.GetFieldValue<byte[]>(0),
            new(rows.GetGuid(1), rows.GetGuid(2), rows.GetInt64(3))) : null;
    }

    private static async Task<bool> ClaimAsync(NpgsqlConnection c, NpgsqlTransaction tx, BookingSelection selected,
        VenueBookingMoveCommand command, byte[] fingerprint, VenueBookingMoveReceipt receipt, CancellationToken ct)
    {
        await using var insert = new NpgsqlCommand("""
            INSERT INTO migo_c3_receipt.move_receipt
                (tenant_id,principal_id,operation,command_key,venue_id,fingerprint,booking_id,item_id,resulting_revision)
            VALUES (@tenant,@principal,@op,@key,@venue,@fingerprint,@booking,@item,@revision)
            ON CONFLICT (tenant_id,principal_id,operation,command_key) DO NOTHING
            """, c, tx);
        AddKeyParameters(insert, selected, command);
        insert.Parameters.AddWithValue("fingerprint", fingerprint);
        insert.Parameters.AddWithValue("booking", receipt.Booking);
        insert.Parameters.AddWithValue("item", receipt.Item);
        insert.Parameters.AddWithValue("revision", receipt.Revision);
        return await insert.ExecuteNonQueryAsync(ct) == 1;
    }

    private static void AddKeyParameters(NpgsqlCommand query, BookingSelection selected, VenueBookingMoveCommand command)
    {
        PostgresVenueAuthority.AddScope(query, selected);
        query.Parameters.AddWithValue("principal", selected.SubjectId);
        query.Parameters.AddWithValue("op", VenueBookingMoveCommand.Operation);
        query.Parameters.AddWithValue("key", command.Key);
    }

    private static async Task BindReceiptScopeAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid principal, Guid venue,
        CancellationToken ct)
    {
        await using var bind = new NpgsqlCommand("""
            SELECT set_config('migo.c3_principal_id', @principal, true), set_config('migo.c3_venue_id', @venue, true)
            """, c, tx);
        bind.Parameters.AddWithValue("principal", principal.ToString("D"));
        bind.Parameters.AddWithValue("venue", venue.ToString("D"));
        await bind.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction tx, string statement, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(statement, c, tx);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static bool Allowed(PostgresVenueAuthority.Stamp stamp, BookingSelection selected) =>
        StandRolePolicy.Allows(stamp.RoleContext(selected), stamp.Assignment(selected),
            StandAction.MoveVenueBooking, new(selected.Scope, Destination: selected.Scope));

    private static ObservedVenueBookingMove Denied(VenueBookingMovePhase phase) =>
        new(new(VenueBookingMoveStatus.Unavailable), phase);
}

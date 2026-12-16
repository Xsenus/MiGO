using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal readonly record struct FixtureActor(FixtureScope Site, Guid Actor);
internal readonly record struct ConfirmContents(Guid Court, Guid Coach, DateTimeOffset Start, DateTimeOffset End);
internal readonly record struct FixtureCommandIdentity(Guid Tenant, Guid Actor, string Operation, string Key);
internal enum RequestStatus { Confirmed, Busy, KeyConflict, InvalidInput, ScopeDenied }
internal readonly record struct CommandReceipt(RequestStatus Status, int? BookingId = null, int? Snapshot = null);

internal static class FixtureIdempotentWriter
{
    internal const string ConfirmOperation = "confirm_pair";

    internal static async Task<CommandReceipt> ConfirmAsync(NpgsqlConnection connection, FixtureActor? authorized,
        string key, ConfirmContents contents, CancellationToken ct,
        Func<NpgsqlTransaction, CommandReceipt, CancellationToken, Task>? beforeFixtureCommit = null)
    {
        ct.ThrowIfCancellationRequested();
        // Субъект и площадка приходят из доверенного входа фикстуры, а не из тела или заголовка запроса.
        if (authorized is not { } scope || scope.Actor == Guid.Empty ||
            scope.Site.Tenant == Guid.Empty || scope.Site.Venue == Guid.Empty)
            return new(RequestStatus.ScopeDenied);
        if (!ValidKey(key) || !ValidContents(contents))
            return new(RequestStatus.InvalidInput);

        var command = new FixtureCommandIdentity(scope.Site.Tenant, scope.Actor, ConfirmOperation, key);
        var digest = Fingerprint(scope.Site.Venue, contents);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // До чтения сохранённого ответа заново проверяем учебную связь пары с разрешённой площадкой.
        if (!await FitsScopeAsync(connection, tx, scope.Site, contents, ct))
            return new(RequestStatus.ScopeDenied);

        if (!await TryClaimAsync(connection, tx, command, digest, ct))
        {
            // INSERT мог ждать чужой COMMIT. Это новый SELECT в READ COMMITTED, не тот же snapshot внутри CTE.
            var replay = await ReadReceiptAsync(connection, tx, command, digest, ct);
            await tx.CommitAsync(ct);
            return replay;
        }

        var receipt = await BookAsync(connection, tx, scope.Site, contents, ct);
        await StoreReceiptAsync(connection, tx, command, receipt, ct);
        if (beforeFixtureCommit is not null)
            await beforeFixtureCommit(tx, receipt, ct);

        // Claim, эффект и терминальный ответ становятся видимыми вместе; технические ошибки не кешируем.
        await tx.CommitAsync(ct);
        return receipt;
    }

    internal static byte[] Fingerprint(Guid venue, ConfirmContents contents)
    {
        // Явная версия и порядок ролей. Абсолютное время и точность PG проверены до вычисления.
        // Серверный ID брони, транспорт и ключ области не входят в тело.
        var bytes = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"v1|confirm_pair|{venue:N}|court:{contents.Court:N}|coach:{contents.Coach:N}|{contents.Start.UtcTicks}|{contents.End.UtcTicks}"));
        return SHA256.HashData(bytes);
    }

    internal static async Task<bool> TryClaimAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureCommandIdentity identity, byte[] digest, CancellationToken ct)
    {
        await using var claim = new NpgsqlCommand("""
            INSERT /* idempotency-claim */ INTO booking_race.fixture_command_claim
                (tenant_id,actor_id,operation,command_key,fingerprint)
            VALUES (@tenant,@actor,@operation,@key,@hash)
            ON CONFLICT (tenant_id,actor_id,operation,command_key) DO NOTHING
            RETURNING 1
            """, connection, tx);
        SetIdentity(claim, identity);
        claim.Parameters.AddWithValue("hash", digest);
        return await claim.ExecuteScalarAsync(ct) is int count && count == 1;
    }

    internal static async Task StoreReceiptAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureCommandIdentity identity, CommandReceipt result, CancellationToken ct)
    {
        await using var store = new NpgsqlCommand("""
            INSERT INTO booking_race.fixture_command_receipt
                (tenant_id,actor_id,operation,command_key,outcome,booking_id,snapshot_id)
            VALUES (@tenant,@actor,@operation,@key,@status,@booking,@snapshot)
            """, connection, tx);
        SetIdentity(store, identity);
        store.Parameters.AddWithValue("status", result.Status switch
        {
            RequestStatus.Confirmed => "confirmed",
            RequestStatus.Busy => "busy",
            _ => throw new ProofFailure("Нельзя сохранить ошибку инфраструктуры как терминальный результат.")
        });
        store.Parameters.AddWithValue("booking", NpgsqlTypes.NpgsqlDbType.Integer, (object?)result.BookingId ?? DBNull.Value);
        store.Parameters.AddWithValue("snapshot", NpgsqlTypes.NpgsqlDbType.Integer, (object?)result.Snapshot ?? DBNull.Value);
        if (await store.ExecuteNonQueryAsync(ct) != 1)
            throw new ProofFailure("Не записан терминальный ответ команды.");
    }

    private static async Task<CommandReceipt> ReadReceiptAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureCommandIdentity identity, byte[] digest, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand("""
            SELECT c.fingerprint,r.outcome,r.booking_id,r.snapshot_id
            FROM booking_race.fixture_command_claim c JOIN booking_race.fixture_command_receipt r
              USING (tenant_id,actor_id,operation,command_key)
            WHERE c.tenant_id=@tenant AND c.actor_id=@actor AND c.operation=@operation AND c.command_key=@key
            """, connection, tx);
        SetIdentity(select, identity);
        await using var rows = await select.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct))
            throw new ProofFailure("У принятого ключа нет терминального ответа.");
        if (!CryptographicOperations.FixedTimeEquals(rows.GetFieldValue<byte[]>(0), digest))
            return new(RequestStatus.KeyConflict);

        return rows.GetString(1) switch
        {
            "confirmed" => new(RequestStatus.Confirmed, rows.GetInt32(2), rows.GetInt32(3)),
            "busy" => new(RequestStatus.Busy),
            _ => throw new ProofFailure("Неизвестный терминальный ответ синтетической команды.")
        };
    }

    private static async Task<CommandReceipt> BookAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureScope scope, ConfirmContents contents, CancellationToken ct)
    {
        // SQL-отказ по занятости — терминальный бизнес-исход. Savepoint убирает все его частичные изменения,
        // оставляя claim; любая другая ошибка выходит наружу и откатывает всю транзакцию.
        const string effect = "fixture_command_effect";
        await tx.SaveAsync(effect, ct);

        try
        {
            if (!await FixtureBookingWriter.LockResourcesAsync(connection, tx, scope.Tenant, [contents.Court, contents.Coach], ct))
                throw new ProofFailure("Допущенная пара ресурсов отсутствует в каталоге.");

            await using var next = new NpgsqlCommand("SELECT nextval('booking_race.fixture_command_booking_id')::integer", connection, tx);
            if (await next.ExecuteScalarAsync(ct) is not int id)
                throw new ProofFailure("Не получен серверный ID синтетической брони.");
            var request = new PairRequest(id, contents.Court, contents.Coach,
                contents.Start.ToUniversalTime(), contents.End.ToUniversalTime());
            await FixtureBookingWriter.InsertSnapshotAsync(connection, tx, scope, request, ct);
            await FixtureBookingWriter.InsertAllocationAsync(connection, tx, scope, request, "court", request.Court, ct);
            await FixtureBookingWriter.InsertAllocationAsync(connection, tx, scope, request, "coach", request.Coach, ct);
            return new(RequestStatus.Confirmed, id, 1);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ExclusionViolation &&
                                              error.ConstraintName == "race_no_overlap")
        {
            await tx.RollbackAsync(effect, ct);
            return new(RequestStatus.Busy);
        }
    }

    private static async Task<bool> FitsScopeAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureScope scope, ConfirmContents contents, CancellationToken ct)
    {
        await using var read = new NpgsqlCommand("""
            SELECT count(*)=2 FROM migo_catalog.resource_venue
            WHERE tenant_id=@tenant AND venue_id=@venue
              AND ((resource_id=@court AND kind='court') OR (resource_id=@coach AND kind='coach'))
            """, connection, tx);
        read.Parameters.AddWithValue("tenant", scope.Tenant);
        read.Parameters.AddWithValue("venue", scope.Venue);
        read.Parameters.AddWithValue("court", contents.Court);
        read.Parameters.AddWithValue("coach", contents.Coach);
        return await read.ExecuteScalarAsync(ct) is true;
    }

    private static void SetIdentity(NpgsqlCommand command, FixtureCommandIdentity identity)
    {
        command.Parameters.AddWithValue("tenant", identity.Tenant);
        command.Parameters.AddWithValue("actor", identity.Actor);
        command.Parameters.AddWithValue("operation", identity.Operation);
        command.Parameters.AddWithValue("key", identity.Key);
    }

    private static bool ValidKey(string? key) =>
        key is { Length: > 0 and <= 64 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool ValidContents(ConfirmContents contents) =>
        contents.Court != Guid.Empty && contents.Coach != Guid.Empty &&
        contents.Court != contents.Coach && contents.Start < contents.End &&
        contents.Start > DateTimeOffset.MinValue && contents.End < DateTimeOffset.MaxValue &&
        contents.Start.UtcTicks % 10 == 0 && contents.End.UtcTicks % 10 == 0; // PostgreSQL хранит целые микросекунды.
}

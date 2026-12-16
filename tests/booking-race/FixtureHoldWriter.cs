using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal enum HoldStatus { Held, Busy, ScopeDenied, LockSetChanged }
internal enum PaymentDisposition { Confirmed, RequiresReconciliation, ScopeDenied, NotApplicable }
internal readonly record struct HoldOutcome(HoldStatus Status, DateTimeOffset? ExpiresAt, DateTimeOffset? ObservedAt, int Restarts);

// В реальном временном сценарии читаем часы самой БД; точные границы в тесте задаёт только фикстура.
internal delegate Task<DateTimeOffset> FixtureClock(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct);

internal static class FixtureHoldWriter
{
    internal static readonly TimeSpan TestTtl = TimeSpan.FromMinutes(5);
    private const int MaxLockAttempts = 3;

    internal static async Task<HoldOutcome> AcquireAsync(NpgsqlConnection connection, FixtureScope scope,
        PairRequest request, FixtureClock clock, CancellationToken ct)
    {
        var resources = new HashSet<Guid> { request.Court, request.Coach };
        if (resources.Count != 2)
            return new(HoldStatus.ScopeDenied, null, null, 0);

        for (var attempt = 0; attempt < MaxLockAttempts; attempt++)
        {
            await using var tx = await connection.BeginTransactionAsync(ct);
            if (!await FixtureBookingWriter.LockResourcesAsync(connection, tx, scope.Tenant, resources.ToArray(), ct) ||
                !await HasRequestedPairAsync(connection, tx, scope, request, ct))
            {
                await tx.RollbackAsync(ct);
                return new(HoldStatus.ScopeDenied, null, null, attempt);
            }

            // Сначала выделяем полный набор ресурсов устаревающих пар, только потом блокируем их booking roots.
            var held = await OverlappingAsync(connection, tx, scope.Tenant, request, false, ct);
            if (AddMissing(held, resources))
            {
                await tx.RollbackAsync(ct);
                continue;
            }

            held = await OverlappingAsync(connection, tx, scope.Tenant, request, true, ct);
            if (AddMissing(held, resources))
            {
                await tx.RollbackAsync(ct);
                continue;
            }

            // После ожиданий, блокировок всех ресурсов и повторного чтения; одно значение на всю транзакцию.
            var now = await clock(connection, tx, ct);
            var until = now + TestTtl;
            try
            {
                foreach (var old in held.Where(old => old.ExpiresAt <= now))
                    await ChangeHeldAsync(connection, tx, scope.Tenant, old.Id, "expired", "released", ct);

                await FixtureBookingWriter.InsertSnapshotAsync(connection, tx, scope, request, ct, until);
                await FixtureBookingWriter.InsertAllocationAsync(connection, tx, scope, request, "court", request.Court, ct, "held");
                await FixtureBookingWriter.InsertAllocationAsync(connection, tx, scope, request, "coach", request.Coach, ct, "held");
                await tx.CommitAsync(ct);
                return new(HoldStatus.Held, until, now, attempt);
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ExclusionViolation &&
                                                  error.ConstraintName == "race_no_overlap")
            {
                await tx.RollbackAsync(ct);
                return new(HoldStatus.Busy, null, now, attempt);
            }
        }

        return new(HoldStatus.LockSetChanged, null, null, MaxLockAttempts - 1);
    }

    internal static async Task<PaymentDisposition> ApplyVerifiedFixturePaymentAsync(
        NpgsqlConnection connection, FixtureScope scope, int bookingId, int fixtureEventId, FixtureClock clock, CancellationToken ct)
    {
        await using var tx = await connection.BeginTransactionAsync(ct);
        var before = await ReadBookingAsync(connection, tx, scope, bookingId, false, ct);
        if (before is null || !await FixtureBookingWriter.LockResourcesAsync(
                connection, tx, scope.Tenant, [before.Value.Court, before.Value.Coach], ct))
        {
            await tx.RollbackAsync(ct);
            return PaymentDisposition.ScopeDenied;
        }

        var current = await ReadBookingAsync(connection, tx, scope, bookingId, true, ct);
        if (current is not { } booking || booking.Court != before.Value.Court || booking.Coach != before.Value.Coach)
        {
            await tx.RollbackAsync(ct);
            return PaymentDisposition.ScopeDenied;
        }

        if (booking.State is not ("held" or "expired") || booking.ExpiresAt is not { } until)
        {
            await tx.RollbackAsync(ct);
            return PaymentDisposition.NotApplicable;
        }

        var now = await clock(connection, tx, ct);
        var disposition = PaymentDisposition.RequiresReconciliation;
        if (booking.State == "held" && now < until)
        {
            await ChangeHeldAsync(connection, tx, scope.Tenant, bookingId, "confirmed", "confirmed", ct);
            disposition = PaymentDisposition.Confirmed;
        }
        else if (booking.State == "held")
        {
            await ChangeHeldAsync(connection, tx, scope.Tenant, bookingId, "expired", "released", ct);
        }

        // Это судьба проверенного синтетического факта, а не деньги, чек или автоматический возврат.
        await using var outcome = new NpgsqlCommand("""
            INSERT INTO booking_race.fixture_payment_outcome (tenant_id,event_id,booking_id,snapshot_id,disposition)
            VALUES (@tenant,@event,@booking,1,@decision)
            """, connection, tx);
        outcome.Parameters.AddWithValue("tenant", scope.Tenant);
        outcome.Parameters.AddWithValue("event", fixtureEventId);
        outcome.Parameters.AddWithValue("booking", bookingId);
        outcome.Parameters.AddWithValue("decision", disposition == PaymentDisposition.Confirmed ? "confirmed" : "requires_reconciliation");
        Require(await outcome.ExecuteNonQueryAsync(ct) == 1, "Не сохранена судьба синтетического платежа.");
        await tx.CommitAsync(ct);
        return disposition;
    }

    internal static async Task<DateTimeOffset> DbClockAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection, tx);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Require(await reader.ReadAsync(ct), "PostgreSQL не вернул время принятия решения.");
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    private static bool AddMissing(IEnumerable<BookingRow> held, HashSet<Guid> resources)
    {
        var changed = false;
        foreach (var row in held)
        {
            changed |= resources.Add(row.Court);
            changed |= resources.Add(row.Coach);
        }
        return changed;
    }

    private static async Task<bool> HasRequestedPairAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureScope scope, PairRequest request, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*)=2 FROM migo_catalog.resource_venue
            WHERE tenant_id=@tenant AND venue_id=@venue
              AND ((resource_id=@court AND kind='court') OR (resource_id=@coach AND kind='coach'))
            """, connection, tx);
        command.Parameters.AddWithValue("tenant", scope.Tenant);
        command.Parameters.AddWithValue("venue", scope.Venue);
        command.Parameters.AddWithValue("court", request.Court);
        command.Parameters.AddWithValue("coach", request.Coach);
        return await command.ExecuteScalarAsync(ct) is true;
    }

    private static async Task<List<BookingRow>> OverlappingAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid tenant, PairRequest request, bool lockBooking, CancellationToken ct)
    {
        var rowLock = lockBooking ? "FOR NO KEY UPDATE OF b" : "";
        await using var command = new NpgsqlCommand($"""
            SELECT b.id,b.state,b.expires_at,s.court_id,s.coach_id
            FROM booking_race.booking b JOIN booking_race.snapshot s
                ON (s.tenant_id,s.booking_id,s.id)=(b.tenant_id,b.id,b.current_snapshot)
            WHERE b.tenant_id=@tenant AND b.state='held' AND EXISTS (
                SELECT 1 FROM booking_race.allocation a
                WHERE (a.tenant_id,a.booking_id,a.snapshot_id)=(b.tenant_id,b.id,b.current_snapshot)
                  AND a.state='held' AND a.resource_id IN (@court,@coach) AND a.during && tstzrange(@lo,@hi,'[)')
            )
            ORDER BY b.id
            {rowLock}
            """, connection, tx);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("court", request.Court);
        command.Parameters.AddWithValue("coach", request.Coach);
        command.Parameters.AddWithValue("lo", request.Start);
        command.Parameters.AddWithValue("hi", request.End);
        var result = new List<BookingRow>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(Map(reader));
        return result;
    }

    private static async Task<BookingRow?> ReadBookingAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureScope scope, int bookingId, bool lockBooking, CancellationToken ct)
    {
        var rowLock = lockBooking ? "FOR NO KEY UPDATE OF b" : "";
        await using var command = new NpgsqlCommand($"""
            SELECT b.id,b.state,b.expires_at,s.court_id,s.coach_id
            FROM booking_race.booking b JOIN booking_race.snapshot s
                ON (s.tenant_id,s.booking_id,s.id)=(b.tenant_id,b.id,b.current_snapshot)
            WHERE b.tenant_id=@tenant AND b.id=@id AND s.venue_id=@venue
            {rowLock}
            """, connection, tx);
        command.Parameters.AddWithValue("tenant", scope.Tenant);
        command.Parameters.AddWithValue("venue", scope.Venue);
        command.Parameters.AddWithValue("id", bookingId);
        await using var rows = await command.ExecuteReaderAsync(ct);
        return await rows.ReadAsync(ct) ? Map(rows) : null;
    }

    private static BookingRow Map(NpgsqlDataReader rows) =>
        new(rows.GetInt32(0), rows.GetString(1), rows.IsDBNull(2) ? null : rows.GetFieldValue<DateTimeOffset>(2),
            rows.GetGuid(3), rows.GetGuid(4));

    private static async Task ChangeHeldAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        Guid tenant, int bookingId, string next, string allocation, CancellationToken ct)
    {
        await using var update = new NpgsqlCommand("""
            WITH changed AS (
                UPDATE booking_race.booking SET state=@next WHERE tenant_id=@tenant AND id=@booking AND state='held'
                RETURNING tenant_id,id,current_snapshot
            )
            UPDATE booking_race.allocation a SET state=@allocation FROM changed b
            WHERE (a.tenant_id,a.booking_id,a.snapshot_id)=(b.tenant_id,b.id,b.current_snapshot) AND a.state='held'
            """, connection, tx);
        update.Parameters.AddWithValue("tenant", tenant);
        update.Parameters.AddWithValue("booking", bookingId);
        update.Parameters.AddWithValue("next", next);
        update.Parameters.AddWithValue("allocation", allocation);
        Require(await update.ExecuteNonQueryAsync(ct) == 2, "Переход обязан изменить ровно два назначения.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }

    private readonly record struct BookingRow(int Id, string State, DateTimeOffset? ExpiresAt, Guid Court, Guid Coach);
}

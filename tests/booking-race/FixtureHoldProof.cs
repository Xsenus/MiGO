using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal sealed class FixtureHoldProof(NpgsqlDataSource source, Func<NpgsqlConnection, CancellationToken, Task> checkBackend)
{
    private static readonly FixtureScope A = new(Guid.Parse("10000000-0000-0000-0000-000000000001"),
        Guid.Parse("20000000-0000-0000-0000-000000000001"));
    private static readonly FixtureScope A2 = new(A.Tenant, Guid.Parse("20000000-0000-0000-0000-000000000002"));
    private static readonly FixtureScope B = new(Guid.Parse("10000000-0000-0000-0000-000000000002"), A.Venue);
    private static readonly Guid Court1 = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Court2 = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid Coach = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly DateTimeOffset Initial = new(2027, 1, 15, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Expires = Initial.AddMinutes(5);
    private static readonly TimeSpan Microsecond = TimeSpan.FromTicks(10);

    internal async Task RunAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await BoundariesAndLatePaymentAsync(connection, ct);
        await RollbackAndExpiryAsync(connection, ct);
        await RealClockWaitAsync(connection, ct);

        Console.WriteLine("Booking hold: 5min fixture TTL; before/at/after, live PG clock crosses locked expiry; full pair rollback/release, site/tenant isolation and late payment reconciliation only.");
    }

    private static async Task BoundariesAndLatePaymentAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var old = Slot(201, 9);
        RequireHeld(await AcquireAtAsync(connection, A, old, Initial, ct), Initial, 0);
        RequireHeld(await AcquireAtAsync(connection, B, old, Initial, ct), Initial, 0);
        var before = await AcquireAtAsync(connection, A, old with { Id = 202 }, Expires - Microsecond, ct);
        Require(before is { Status: HoldStatus.Busy, ExpiresAt: null }, "До TTL слот обязан оставаться занятым.");
        await VerifyPairAsync(connection, A, old, "held", "held", Expires, ct);
        await VerifyMissingAsync(connection, A, 202, ct);

        // Тот же тренер, новый корт. Писателю нужно перезапустить транзакцию со старым кортом в наборе.
        var next = old with { Id = 203, Court = Court2 };
        RequireHeld(await AcquireAtAsync(connection, A2, next, Expires, ct), Expires, 1);
        var nextExpires = Expires + FixtureHoldWriter.TestTtl;
        await VerifyPairAsync(connection, A, old, "expired", "released", Expires, ct);
        await VerifyPairAsync(connection, A2, next, "held", "held", nextExpires, ct);
        await VerifyPairAsync(connection, B, old, "held", "held", Expires, ct);

        Require(await PayAtAsync(connection, A2, next.Id, 501, nextExpires - Microsecond, ct) == PaymentDisposition.Confirmed,
            "Оплата нового владельца до TTL должна подтвердить его комплект.");
        var beforeLate = await ReadLedgerSignatureAsync(connection, ct);
        Require(await PayAtAsync(connection, A2, old.Id, 502, nextExpires, ct, expectedClockReads: 0) == PaymentDisposition.ScopeDenied,
            "Платёжный вход другой площадки не должен выбирать старую бронь.");
        Require(await PayAtAsync(connection, A, old.Id, 503, nextExpires, ct) == PaymentDisposition.RequiresReconciliation,
            "Поздний платёж не должен переоткрыть старую бронь.");
        Require(await ReadLedgerSignatureAsync(connection, ct) == beforeLate,
            "Поздний факт изменил книгу или создал дополнительную бронь.");
        await VerifyPairAsync(connection, A, old, "expired", "released", Expires, ct);
        await VerifyPairAsync(connection, A2, next, "confirmed", "confirmed", nextExpires, ct);
        await VerifyPairAsync(connection, B, old, "held", "held", Expires, ct);
        await VerifyPaymentRowsAsync(connection, [(A.Tenant, 501, next.Id, "confirmed"),
            (A.Tenant, 503, old.Id, "requires_reconciliation")], ct);
    }

    private static async Task RollbackAndExpiryAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var old = Slot(211, 12);
        RequireHeld(await AcquireAtAsync(connection, A, old, Initial, ct), Initial, 0);
        // Хранилище отвергает commit со сменой состояния только корта, оставляющей тренера held.
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            await using var partial = new NpgsqlCommand("""
                WITH b AS (
                    UPDATE booking_race.booking SET state='expired'
                    WHERE tenant_id=@tenant AND id=@booking RETURNING tenant_id,id
                )
                UPDATE booking_race.allocation a SET state='released'
                FROM b WHERE (a.tenant_id,a.booking_id)=(b.tenant_id,b.id) AND a.kind='court'
                """, connection, tx);
            partial.Parameters.AddWithValue("tenant", A.Tenant);
            partial.Parameters.AddWithValue("booking", old.Id);
            Require(await partial.ExecuteNonQueryAsync(ct) == 1, "Нужен фактический тест частичного освобождения.");
            await ExpectFailureAsync(async () => await tx.CommitAsync(ct),
                PostgresErrorCodes.ForeignKeyViolation, "race_allocation_state", "race_current_coach_state");
        }
        await VerifyPairAsync(connection, A, old, "held", "held", Expires, ct);

        // После освобождения пары в транзакции намеренно конфликтует ID новой строки; проверяем полный rollback.
        await ExpectFailureAsync(async () => _ = await AcquireAtAsync(connection, A, old, Expires, ct),
            PostgresErrorCodes.UniqueViolation, "booking_pkey");
        await VerifyPairAsync(connection, A, old, "held", "held", Expires, ct);

        var after = Expires + Microsecond;
        var replacement = old with { Id = 212 };
        RequireHeld(await AcquireAtAsync(connection, A, replacement, after, ct), after, 0);
        await VerifyPairAsync(connection, A, old, "expired", "released", Expires, ct);
        await VerifyPairAsync(connection, A, replacement, "held", "held", after + FixtureHoldWriter.TestTtl, ct);

        var unpaidAtExpiry = Slot(221, 14);
        RequireHeld(await AcquireAtAsync(connection, A, unpaidAtExpiry, Initial, ct), Initial, 0);
        Require(await PayAtAsync(connection, A, unpaidAtExpiry.Id, 504, Expires, ct) == PaymentDisposition.RequiresReconciliation,
            "Платёж ровно на TTL не должен подтвердить удержание даже без нового владельца.");
        await VerifyPairAsync(connection, A, unpaidAtExpiry, "expired", "released", Expires, ct);
        await VerifyPaymentRowsAsync(connection, [(A.Tenant, 501, 203, "confirmed"),
            (A.Tenant, 503, 201, "requires_reconciliation"), (A.Tenant, 504, 221, "requires_reconciliation")], ct);
    }

    private async Task RealClockWaitAsync(NpgsqlConnection holder, CancellationToken ct)
    {
        await using var waiter = await source.OpenConnectionAsync(ct);
        await using var witness = await source.OpenConnectionAsync(ct);
        await checkBackend(waiter, ct);
        await checkBackend(witness, ct);
        Require(waiter.ProcessID != witness.ProcessID && waiter.ProcessID != holder.ProcessID &&
                witness.ProcessID != holder.ProcessID, "Нужны три разных PG backend для ожидания.");

        var old = Slot(231, 16);
        var deadline = (await ServerNowAsync(witness, ct)).AddSeconds(4);
        var seededAt = deadline - FixtureHoldWriter.TestTtl;
        RequireHeld(await AcquireAtAsync(holder, A, old, seededAt, ct), seededAt, 0);
        var next = old with { Id = 232 };
        await using var blocker = await holder.BeginTransactionAsync(ct);
        Require(await FixtureBookingWriter.LockResourcesAsync(holder, blocker, A.Tenant, [Court1, Coach], ct),
            "Не захвачены ресурсы тестовой задержки.");
        using var sub = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var realClock = new CheckedClock(FixtureHoldWriter.DbClockAsync);
        var pending = FixtureHoldWriter.AcquireAsync(waiter, A, next, realClock.ReadAsync, sub.Token);
        var released = false;
        try
        {
            await using var waitingBefore = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM pg_stat_activity WHERE pid=@pid AND xact_start<@expiry
                        AND state='active' AND wait_event_type='Lock'
                        AND position('booking-race-resource-lock' IN query)>0
                )
                """, witness);
            waitingBefore.Parameters.AddWithValue("pid", waiter.ProcessID);
            waitingBefore.Parameters.AddWithValue("expiry", deadline);
            while (await waitingBefore.ExecuteScalarAsync(ct) is not true)
            {
                Require(await ServerNowAsync(witness, ct) < deadline && !pending.IsCompleted,
                    "Не наблюдается ожидание начавшейся до TTL транзакции.");
                await Task.Delay(20, ct);
            }
            Require(realClock.Reads == 0, "Время решения прочитано до получения блокировок.");
            while (await ServerNowAsync(witness, ct) < deadline)
                await Task.Delay(20, ct);

            await blocker.CommitAsync(ct);
            released = true;
            var result = await pending;
            Require(result.ObservedAt is { } now && now >= deadline && realClock.Reads == 1,
                "Нужно фактическое время БД после ожидания, а не время старта транзакции.");
            RequireHeld(result, result.ObservedAt!.Value, 0);
            await VerifyPairAsync(holder, A, old, "expired", "released", deadline, ct);
            await VerifyPairAsync(holder, A, next, "held", "held", result.ExpiresAt!.Value, ct);
        }
        finally
        {
            await sub.CancelAsync();
            try
            {
                if (!released)
                    await blocker.RollbackAsync(CancellationToken.None);
            }
            finally
            {
                try { await pending; }
                catch (Exception) { /* Первичный результат не подменяем при дренировании подключения. */ }
            }
        }
    }

    private static PairRequest Slot(int id, int hour) =>
        new(id, Court1, Coach, new(Initial.Date.AddHours(hour), TimeSpan.Zero),
            new(Initial.Date.AddHours(hour + 1), TimeSpan.Zero));

    private static async Task<DateTimeOffset> ServerNowAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Require(await reader.ReadAsync(ct), "Нет часов тестового PostgreSQL.");
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    private static async Task<HoldOutcome> AcquireAtAsync(NpgsqlConnection connection, FixtureScope scope,
        PairRequest request, DateTimeOffset at, CancellationToken ct)
    {
        var clock = CheckedClock.At(at);
        var outcome = await FixtureHoldWriter.AcquireAsync(connection, scope, request, clock.ReadAsync, ct);
        Require(clock.Reads == 1, "Учебное время для команды читается ровно один раз, после полного набора блокировок.");
        return outcome;
    }

    private static async Task<PaymentDisposition> PayAtAsync(NpgsqlConnection connection, FixtureScope scope, int booking,
        int fixtureEvent, DateTimeOffset at, CancellationToken ct, int expectedClockReads = 1)
    {
        var clock = CheckedClock.At(at);
        var outcome = await FixtureHoldWriter.ApplyVerifiedFixturePaymentAsync(connection, scope, booking, fixtureEvent, clock.ReadAsync, ct);
        Require(clock.Reads == expectedClockReads, "Неверное число чтений времени обработки платежа.");
        return outcome;
    }

    private static void RequireHeld(HoldOutcome outcome, DateTimeOffset at, int restarts) =>
        Require(outcome.Status == HoldStatus.Held && outcome.ObservedAt == at &&
                outcome.ExpiresAt == at + TimeSpan.FromMinutes(5) && outcome.Restarts == restarts,
            "Не совпали пятиминутный TTL, время под блокировками или перезапуск полной группы ресурсов.");

    private static async Task VerifyPairAsync(NpgsqlConnection connection, FixtureScope scope, PairRequest request,
        string bookingState, string allocationState, DateTimeOffset until, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand("""
            SELECT b.state,b.expires_at,b.current_snapshot,s.venue_id,s.court_id,s.coach_id,lower(s.during),upper(s.during),
                   a.kind,a.state,a.venue_id,a.resource_id,lower(a.during),upper(a.during)
            FROM booking_race.booking b
            JOIN booking_race.snapshot s ON (s.tenant_id,s.booking_id,s.id)=(b.tenant_id,b.id,b.current_snapshot)
            JOIN booking_race.allocation a ON (a.tenant_id,a.booking_id,a.snapshot_id)=(s.tenant_id,s.booking_id,s.id)
            WHERE b.tenant_id=@tenant AND b.id=@booking
            """, connection);
        select.Parameters.AddWithValue("tenant", scope.Tenant);
        select.Parameters.AddWithValue("booking", request.Id);
        var expected = new Dictionary<string, Guid> { ["court"] = request.Court, ["coach"] = request.Coach };
        await using var rows = await select.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            Require(rows.GetString(0) == bookingState && rows.GetFieldValue<DateTimeOffset>(1) == until &&
                    rows.GetInt32(2) == 1 && rows.GetGuid(3) == scope.Venue && rows.GetGuid(4) == request.Court &&
                    rows.GetGuid(5) == request.Coach && rows.GetFieldValue<DateTimeOffset>(6) == request.Start &&
                    rows.GetFieldValue<DateTimeOffset>(7) == request.End &&
                    expected.Remove(rows.GetString(8), out var resource) && rows.GetString(9) == allocationState &&
                    rows.GetGuid(10) == scope.Venue && rows.GetGuid(11) == resource &&
                    rows.GetFieldValue<DateTimeOffset>(12) == request.Start && rows.GetFieldValue<DateTimeOffset>(13) == request.End,
                "Неверное состояние, ресурс, площадка, срок или исходный снимок пары.");
        }
        Require(expected.Count == 0, "Пара или её освобождённая история пропала.");
    }

    private static async Task VerifyPaymentRowsAsync(NpgsqlConnection connection,
        (Guid Tenant, int Event, int Booking, string Disposition)[] expected, CancellationToken ct)
    {
        var remaining = expected.ToHashSet();
        await using var select = new NpgsqlCommand("""
            SELECT tenant_id,event_id,booking_id,snapshot_id,disposition FROM booking_race.fixture_payment_outcome
            """, connection);
        await using var rows = await select.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
            Require(rows.GetInt32(3) == 1 &&
                    remaining.Remove((rows.GetGuid(0), rows.GetInt32(1), rows.GetInt32(2), rows.GetString(4))),
                "Есть лишний платёжный факт, смена клуба, брони или снимка.");
        Require(remaining.Count == 0, "Не сохранён ожидаемый точный исход.");
    }

    internal static async Task<string> ReadLedgerSignatureAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        // Сравнение всего синтетического набора, не только уже известных ID. Содержимое не логируется.
        await using var select = new NpgsqlCommand("""
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(b ORDER BY tenant_id,id) FROM booking_race.booking b),
                (SELECT jsonb_agg(s ORDER BY tenant_id,booking_id,id) FROM booking_race.snapshot s),
                (SELECT jsonb_agg(a ORDER BY tenant_id,booking_id,snapshot_id,kind) FROM booking_race.allocation a)
            )::text
            """, connection);
        return await select.ExecuteScalarAsync(ct) as string ?? throw new ProofFailure("Нет снимка учебной книги.");
    }

    private static async Task VerifyMissingAsync(NpgsqlConnection connection, FixtureScope scope, int booking, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT 1 FROM booking_race.booking WHERE tenant_id=@tenant AND id=@booking)
               AND NOT EXISTS (SELECT 1 FROM booking_race.snapshot WHERE tenant_id=@tenant AND booking_id=@booking)
               AND NOT EXISTS (SELECT 1 FROM booking_race.allocation WHERE tenant_id=@tenant AND booking_id=@booking)
            """, connection);
        select.Parameters.AddWithValue("tenant", scope.Tenant);
        select.Parameters.AddWithValue("booking", booking);
        Require(await select.ExecuteScalarAsync(ct) is true, "После busy остался элемент проигравшей брони.");
    }

    private static async Task ExpectFailureAsync(Func<Task> action, string state, params string[] keys)
    {
        try { await action(); }
        catch (PostgresException error) when (error.SqlState == state && keys.Contains(error.ConstraintName)) { return; }
        throw new ProofFailure("Не сработало точное ограничение rollback.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }

    private sealed class CheckedClock(FixtureClock read)
    {
        internal int Reads { get; private set; }

        internal Task<DateTimeOffset> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
        {
            Reads++;
            Require(Reads == 1, "Повторное чтение времени в учебной команде.");
            return read(connection, tx, ct);
        }

        internal static CheckedClock At(DateTimeOffset instant) =>
            new((_, _, _) => Task.FromResult(instant));
    }
}

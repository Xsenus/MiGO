using System.Diagnostics;
using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal sealed class FixtureMoveProof(NpgsqlDataSource source, Func<NpgsqlConnection, CancellationToken, Task> checkBackend)
{
    private static readonly FixtureScope A = new(Guid.Parse("10000000-0000-0000-0000-000000000001"),
        Guid.Parse("20000000-0000-0000-0000-000000000001"));
    private static readonly FixtureScope A2 = new(A.Tenant, Guid.Parse("20000000-0000-0000-0000-000000000002"));
    private static readonly FixtureScope B = new(Guid.Parse("10000000-0000-0000-0000-000000000002"), A.Venue);
    private static readonly Guid Court1 = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Court2 = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid Coach = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly DateTimeOffset Day = new(2027, 1, 18, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan NormalBudget = TimeSpan.FromSeconds(4);

    internal async Task RunAsync(NpgsqlConnection observer, CancellationToken ct)
    {
        await using var mover = await source.OpenConnectionAsync(ct);
        await using var contender = await source.OpenConnectionAsync(ct);
        await checkBackend(mover, ct);
        await checkBackend(contender, ct);
        Require(new[] { observer.ProcessID, mover.ProcessID, contender.ProcessID }.Distinct().Count() == 3,
            "Пробе переноса нужны три независимых backend.");

        var original = Slot(301, 9, Court1);
        var neighbor = Slot(302, 10, Court1);
        var incumbent = Slot(303, 11, Court1);
        var old = new ExpectedPair(original.Id, 1);
        await SeedAsync(observer, A, original, ct);
        await SeedAsync(observer, B, original, ct);
        await SeedAsync(observer, A, neighbor, ct);

        await ProveConcurrentCollisionAsync(observer, mover, contender, old, incumbent, ct);
        await VerifyAsync(observer, A.Tenant, original.Id, 1, "confirmed", [(1, A, original, "confirmed")], ct);
        await VerifyAsync(observer, A.Tenant, incumbent.Id, 1, "confirmed", [(1, A, incumbent, "confirmed")], ct);

        var safe = Slot(original.Id, 13, Court2);
        var untouched = await FixtureHoldProof.ReadLedgerSignatureAsync(observer, ct);
        var invalidPlacement = await FixtureMoveWriter.MoveAsync(mover, A, A2, old, safe with { Court = Court1 }, NormalBudget, ct);
        Require(invalidPlacement is { Status: PairChangeStatus.InvalidTarget, ReleasedPrior: true, InsertedCourt: false, NewVersion: null },
            "Не доказан откат после отказа FK на вставке нового снимка.");
        Require(await FixtureHoldProof.ReadLedgerSignatureAsync(observer, ct) == untouched, "Вставочный отказ изменил книгу.");

        await ProveDeadlineAsync(observer, mover, contender, old, safe, ct);
        Require(await FixtureHoldProof.ReadLedgerSignatureAsync(observer, ct) == untouched, "Дедлайн изменил книгу.");

        await ProveDeadlineAfterWritesAsync(mover, old, safe, ct);
        Require(await FixtureHoldProof.ReadLedgerSignatureAsync(observer, ct) == untouched,
            "Дедлайн после вставки полного нового комплекта изменил книгу или версию.");

        var deferred = await FixtureMoveWriter.MoveAsync(mover, A, A2, old, safe, NormalBudget, ct, async (tx, token) =>
        {
            await using var incomplete = new NpgsqlCommand("""
                UPDATE booking_race.allocation SET state='released'
                WHERE tenant_id=@tenant AND booking_id=@booking AND snapshot_id=2 AND kind='coach' AND state='confirmed'
                """, mover, tx);
            incomplete.Parameters.AddWithValue("tenant", A.Tenant);
            incomplete.Parameters.AddWithValue("booking", original.Id);
            Require(await incomplete.ExecuteNonQueryAsync(token) == 1, "Нужен настоящий отказ целостности нового снимка к COMMIT.");
        });
        Require(deferred is { Status: PairChangeStatus.CommitRejected, ReleasedPrior: true, InsertedCourt: true, NewVersion: null },
            "Неполный новый комплект не отклонён на COMMIT.");
        Require(await FixtureHoldProof.ReadLedgerSignatureAsync(observer, ct) == untouched, "Отклонённый COMMIT изменил книгу.");

        var moved = await FixtureMoveWriter.MoveAsync(mover, A, A2, old, safe, NormalBudget, ct, async (_, token) =>
        {
            Require(await FixtureHoldProof.ReadLedgerSignatureAsync(observer, token) == untouched,
                "Другая сессия увидела частично применённый перенос до COMMIT.");
        });
        Require(moved is { Status: PairChangeStatus.Moved, NewVersion: 2, ReleasedPrior: true, InsertedCourt: true },
            "Успешный перенос не вернул новую версию той же брони.");
        await VerifyAsync(observer, A.Tenant, original.Id, 2, "confirmed",
            [(1, A, original, "released"), (2, A2, safe, "confirmed")], ct);
        await RejectReactivatingHistoryAsync(observer, original.Id, ct);
        await SeedAsync(observer, A, original with { Id = 304 }, ct); // Освобождённую пару можно использовать.

        var beforeDenied = await FixtureHoldProof.ReadLedgerSignatureAsync(observer, ct);
        Require((await FixtureMoveWriter.CancelAsync(mover, A, new(original.Id, 2), NormalBudget, ct)).Status == PairChangeStatus.NotFound,
            "Предыдущая площадка всё ещё может отменить перенесённую бронь.");
        Require((await FixtureMoveWriter.CancelAsync(mover, A2, old, NormalBudget, ct)).Status == PairChangeStatus.StaleVersion,
            "Устаревшая версия смогла отменить новую пару.");
        Require((await FixtureMoveWriter.CancelAsync(mover, B, new(original.Id, 2), NormalBudget, ct)).Status == PairChangeStatus.StaleVersion,
            "Версия клуба A не должна применяться к совпадающему локальному ID клуба B.");
        Require((await FixtureMoveWriter.MoveAsync(mover, A2, B, new(original.Id, 2), original, NormalBudget, ct)).Status ==
                PairChangeStatus.InvalidTarget, "Перенос не может сменить организацию.");
        Require(await FixtureHoldProof.ReadLedgerSignatureAsync(observer, ct) == beforeDenied, "Отклонённая команда изменила книгу.");

        var cancelled = await FixtureMoveWriter.CancelAsync(mover, A2, new(original.Id, 2), NormalBudget, ct);
        Require(cancelled is { Status: PairChangeStatus.Cancelled, NewVersion: 2, ReleasedPrior: true, InsertedCourt: false },
            "Отмена не освободила только собственную пару.");
        await VerifyAsync(observer, A.Tenant, original.Id, 2, "cancelled",
            [(1, A, original, "released"), (2, A2, safe, "released")], ct);
        await VerifyAsync(observer, A.Tenant, neighbor.Id, 1, "confirmed", [(1, A, neighbor, "confirmed")], ct);
        await VerifyAsync(observer, A.Tenant, incumbent.Id, 1, "confirmed", [(1, A, incumbent, "confirmed")], ct);
        await VerifyAsync(observer, A.Tenant, 304, 1, "confirmed", [(1, A, original with { Id = 304 }, "confirmed")], ct);
        await VerifyAsync(observer, B.Tenant, original.Id, 1, "confirmed", [(1, B, original, "confirmed")], ct);
        await SeedAsync(observer, A2, safe with { Id = 305 }, ct);

        Console.WriteLine("Booking move: real second-resource collision, insert/lock-deadline/pre-COMMIT deadline/COMMIT rollback; exact older and current pairs, scoped cancellation, stale version and tenant isolation verified.");
    }

    private static async Task ProveConcurrentCollisionAsync(NpgsqlConnection observer, NpgsqlConnection mover,
        NpgsqlConnection contender, ExpectedPair old, PairRequest incumbent, CancellationToken ct)
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var inserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = FixtureBookingWriter.ConfirmAsync(contender, A, incumbent, round.Token, async () =>
        {
            inserted.TrySetResult();
            await finish.Task.WaitAsync(round.Token);
        });
        Task<PairChange>? move = null;
        try
        {
            var first = await Task.WhenAny(inserted.Task, blocker).WaitAsync(round.Token);
            if (first == blocker)
                throw new ProofFailure("Конкурент не удержал два подтверждаемых назначения.");

            var target = incumbent with { Id = old.BookingId, Court = Court2 };
            move = FixtureMoveWriter.MoveAsync(mover, A, A2, old, target, NormalBudget, round.Token);
            await SeeWaitingAsync(observer, mover.ProcessID, move, round.Token);
            finish.SetResult();
            Require(await blocker is { Status: PairStatus.Confirmed }, "Конкурент не подтвердил новое окно.");
            Require(await move is { Status: PairChangeStatus.Busy, ReleasedPrior: true, InsertedCourt: true, NewVersion: null },
                "Ожидался конфликт второго ресурса после вставки корта и rollback переноса.");
        }
        finally
        {
            await round.CancelAsync();
            try { await blocker; } catch (Exception) { /* Основной сбой уже сохранён. */ }
            try { if (move is not null) await move; } catch (Exception) { /* Дренируем backend. */ }
        }
    }

    private static async Task ProveDeadlineAsync(NpgsqlConnection observer, NpgsqlConnection mover,
        NpgsqlConnection contender, ExpectedPair old, PairRequest safe, CancellationToken ct)
    {
        await using var blocker = await contender.BeginTransactionAsync(ct);
        Require(await FixtureBookingWriter.LockResourcesAsync(contender, blocker, A.Tenant, [Court1, Coach], ct),
            "Не получена блокировка для проверки дедлайна.");
        var elapsed = Stopwatch.StartNew();
        var pending = FixtureMoveWriter.MoveAsync(mover, A, A2, old, safe, TimeSpan.FromMilliseconds(950), ct);
        try
        {
            await SeeWaitingAsync(observer, mover.ProcessID, pending, ct);
            Require(await pending is { Status: PairChangeStatus.Deadline, ReleasedPrior: false, NewVersion: null } &&
                    elapsed.Elapsed < TimeSpan.FromSeconds(3), "Команда не завершилась в пределах общего бюджета ожидания.");
        }
        finally
        {
            await blocker.RollbackAsync(CancellationToken.None);
            try { await pending; } catch (Exception) { /* Не оставляем работающую транзакцию. */ }
        }
    }

    private static async Task RejectReactivatingHistoryAsync(NpgsqlConnection connection, int bookingId, CancellationToken ct)
    {
        var before = await FixtureHoldProof.ReadLedgerSignatureAsync(connection, ct);
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            await using var update = new NpgsqlCommand("""
                UPDATE booking_race.allocation SET state='confirmed'
                WHERE tenant_id=@tenant AND booking_id=@booking AND snapshot_id=1 AND state='released'
                """, connection, tx);
            update.Parameters.AddWithValue("tenant", A.Tenant);
            update.Parameters.AddWithValue("booking", bookingId);
            Require(await update.ExecuteNonQueryAsync(ct) == 2, "Нужна полная попытка реактивации старого снимка.");
            try
            {
                await tx.CommitAsync(ct);
                throw new ProofFailure("Старый снимок нельзя повторно активировать при существующем новом.");
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ForeignKeyViolation &&
                                                  error.ConstraintName == "race_allocation_state") { }
        }
        Require(await FixtureHoldProof.ReadLedgerSignatureAsync(connection, ct) == before, "Отказ реактивации изменил историю.");
    }

    private static async Task ProveDeadlineAfterWritesAsync(NpgsqlConnection mover, ExpectedPair old, PairRequest target,
        CancellationToken ct)
    {
        var clock = new FixtureMonotonicClock();
        var outcome = await FixtureMoveWriter.MoveAsync(mover, A, A2, old, target, NormalBudget, ct, async (tx, token) =>
        {
            // Реальная SQL-транзакция уже освободила обе старые строки, вставила обе новые и сменила версию.
            await using var check = new NpgsqlCommand("""
                SELECT (SELECT current_snapshot FROM booking_race.booking WHERE tenant_id=@tenant AND id=@id)=2
                    AND (SELECT count(*) FROM booking_race.allocation
                         WHERE tenant_id=@tenant AND booking_id=@id AND snapshot_id=1 AND state='released')=2
                    AND (SELECT count(*) FROM booking_race.allocation
                         WHERE tenant_id=@tenant AND booking_id=@id AND snapshot_id=2 AND state='confirmed')=2
                """, mover, tx);
            check.Parameters.AddWithValue("tenant", A.Tenant);
            check.Parameters.AddWithValue("id", old.BookingId);
            Require(await check.ExecuteScalarAsync(token) is true, "Дедлайн должен наступить после всех записей нового комплекта.");
            clock.SetElapsed(NormalBudget);
            Require(!token.IsCancellationRequested, "Монотонный дедлайн проверяется независимо от callback таймера.");
        }, fixtureMonotonic: clock);
        Require(outcome is { Status: PairChangeStatus.Deadline, ReleasedPrior: true, InsertedCourt: true, NewVersion: null },
            "Не отклонён COMMIT по монотонному дедлайну после полной записи.");
    }

    private static async Task SeeWaitingAsync(NpgsqlConnection observer, int pid, Task operation, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                WHERE pid=@pid AND state='active' AND wait_event_type='Lock'
                  AND position('booking-race-resource-lock' IN query)>0)
            """, observer);
        waiting.Parameters.AddWithValue("pid", pid);
        while (await waiting.ExecuteScalarAsync(limit.Token) is not true)
        {
            Require(!operation.IsCompleted, "Не наблюдалось фактического ожидания PostgreSQL.");
            await Task.Delay(15, limit.Token);
        }
    }

    private static async Task SeedAsync(NpgsqlConnection connection, FixtureScope scope, PairRequest request, CancellationToken ct) =>
        Require(await FixtureBookingWriter.ConfirmAsync(connection, scope, request, ct) is { Status: PairStatus.Confirmed },
            "Не удалось создать контрольную пару: история могла остаться активной.");

    private static PairRequest Slot(int id, int hour, Guid court) => new(id, court, Coach, Day.AddHours(hour), Day.AddHours(hour+1));

    private static async Task VerifyAsync(NpgsqlConnection connection, Guid tenant, int bookingId, int version, string state,
        (int Version, FixtureScope Scope, PairRequest Request, string State)[] history, CancellationToken ct)
    {
        var gap = history.SelectMany(x => new[]
        {
            (x.Version, Kind: "court", Resource: x.Request.Court, x.Scope.Venue, x.Request.Start, x.Request.End, x.State),
            (x.Version, Kind: "coach", Resource: x.Request.Coach, x.Scope.Venue, x.Request.Start, x.Request.End, x.State)
        }).ToHashSet();
        await using var read = new NpgsqlCommand("""
            SELECT b.current_snapshot,b.state,s.id,s.venue_id,s.court_id,s.coach_id,lower(s.during),upper(s.during),
                   a.kind,a.resource_id,a.venue_id,lower(a.during),upper(a.during),a.state
            FROM booking_race.booking b JOIN booking_race.snapshot s ON (s.tenant_id,s.booking_id)=(b.tenant_id,b.id)
            JOIN booking_race.allocation a ON (a.tenant_id,a.booking_id,a.snapshot_id)=(s.tenant_id,s.booking_id,s.id)
            WHERE b.tenant_id=@tenant AND b.id=@booking
            """, connection);
        read.Parameters.AddWithValue("tenant", tenant);
        read.Parameters.AddWithValue("booking", bookingId);
        await using var rows = await read.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct))
        {
            var kind = rows.GetString(8);
            var resource = rows.GetGuid(9);
            var start = rows.GetFieldValue<DateTimeOffset>(11);
            var end = rows.GetFieldValue<DateTimeOffset>(12);
            Require(rows.GetInt32(0) == version && rows.GetString(1) == state &&
                    rows.GetGuid(3) == rows.GetGuid(10) &&
                    rows.GetGuid(kind == "court" ? 4 : 5) == resource &&
                    rows.GetFieldValue<DateTimeOffset>(6) == start && rows.GetFieldValue<DateTimeOffset>(7) == end &&
                    gap.Remove((rows.GetInt32(2), kind, resource, rows.GetGuid(10), start, end, rows.GetString(13))),
                "Нарушена история версии, ресурса, площадки, окна или состояния.");
        }
        Require(gap.Count == 0, "Не хватает ожидаемого точного комплекта.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }

    private sealed class FixtureMonotonicClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        internal void SetElapsed(TimeSpan elapsed) => Interlocked.Exchange(ref _ticks, elapsed.Ticks);
    }
}

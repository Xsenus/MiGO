using Npgsql;

namespace MiGO.Booking.RaceProbe;

internal sealed class FixtureIdempotencyProof(NpgsqlDataSource source, Func<NpgsqlConnection, CancellationToken, Task> checkBackend)
{
    private const int Simultaneous = 100;
    private static readonly FixtureScope A = new(Guid.Parse("10000000-0000-0000-0000-000000000001"),
        Guid.Parse("20000000-0000-0000-0000-000000000001"));
    private static readonly FixtureScope B = new(Guid.Parse("10000000-0000-0000-0000-000000000002"), A.Venue);
    private static readonly FixtureScope A2 = new(A.Tenant, Guid.Parse("20000000-0000-0000-0000-000000000002"));
    private static readonly Guid Actor = Guid.Parse("40000000-0000-0000-0000-000000000001");
    private static readonly Guid AnotherActor = Guid.Parse("40000000-0000-0000-0000-000000000002");
    private static readonly FixtureActor First = new(A, Actor);
    private static readonly Guid Court = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Court2 = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly Guid Coach = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly DateTimeOffset Day = new(2027, 1, 20, 0, 0, 0, TimeSpan.Zero);

    internal async Task RunAsync(NpgsqlConnection observer, CancellationToken ct)
    {
        await using var owner = await source.OpenConnectionAsync(ct);
        await checkBackend(owner, ct);
        var contents = Window(9);
        const string key = "same-key";
        // Независимый sentinel проверяет разделение операций, не выдавая fixture_other за реализованный продуктовый путь.
        await using (var tx = await observer.BeginTransactionAsync(ct))
        {
            var other = Identity(First, key) with { Operation = "fixture_other" };
            await RecordOtherAsync(observer, tx, other, contents, ct);
            await tx.CommitAsync(ct);
        }

        var stored = await ProveLostResponseAsync(observer, owner, key, contents, ct);
        await VerifyEffectAsync(observer, First, contents, stored, ct);
        await VerifyReceiptAsync(observer, Identity(First, key), contents, stored, ct);

        var snapshot = await FixtureHoldProof.ReadLedgerSignatureAsync(observer, ct);
        Require(await FixtureIdempotentWriter.ConfirmAsync(observer, First, key, Window(14), ct) ==
            new CommandReceipt(RequestStatus.KeyConflict), "Изменённое содержимое не должно видеть прежний ответ.");
        Require(await FixtureIdempotentWriter.ConfirmAsync(observer, null, key, contents, ct) ==
            new CommandReceipt(RequestStatus.ScopeDenied), "Повтор без подтверждённой области не выдаёт ответ.");
        Require(await FixtureIdempotentWriter.ConfirmAsync(observer, First, "invalid key", contents, ct) ==
            new CommandReceipt(RequestStatus.InvalidInput), "Формат заголовка ключа не должен угадываться.");
        Require(await FixtureIdempotentWriter.ConfirmAsync(observer, First, key, contents with { Start = contents.Start.AddTicks(1) }, ct) ==
            new CommandReceipt(RequestStatus.InvalidInput), "Нельзя молча потерять фактическую точность запроса.");
        Require(await FixtureHoldProof.ReadLedgerSignatureAsync(observer, ct) == snapshot, "Отказ изменил книгу.");
        await VerifyReceiptAsync(observer, Identity(First, key), contents, stored, ct);
        await VerifyReceiptAsync(observer, Identity(First, key) with { Operation = "fixture_other" },
            contents, new(RequestStatus.Busy), ct);

        var b = new FixtureActor(B, Actor);
        var otherActor = new FixtureActor(A, AnotherActor);
        var isolatedTenant = await FixtureIdempotentWriter.ConfirmAsync(observer, b, key, contents, ct);
        var isolatedActor = await FixtureIdempotentWriter.ConfirmAsync(observer, otherActor, key, Window(10), ct);
        Require(isolatedTenant.BookingId != stored.BookingId && isolatedActor.BookingId != stored.BookingId,
            "Тот же ключ не должен наследовать чужое бронирование.");
        await VerifyEffectAsync(observer, b, contents, isolatedTenant, ct);
        await VerifyEffectAsync(observer, otherActor, Window(10), isolatedActor, ct);
        await VerifyReceiptAsync(observer, Identity(b, key), contents, isolatedTenant, ct);
        await VerifyReceiptAsync(observer, Identity(otherActor, key), Window(10), isolatedActor, ct);

        await ProveRollbackHandoffAsync(observer, owner, ct);
        await ProveTerminalBusyAsync(observer, ct);
        await RejectIncompleteClaimAsync(observer, ct);

        await using var totals = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM booking_race.fixture_command_claim)=7
               AND (SELECT count(*) FROM booking_race.fixture_command_receipt)=7
               AND (SELECT count(*) FROM booking_race.booking WHERE id>=1000)=5
               AND (SELECT count(*) FROM booking_race.snapshot WHERE booking_id>=1000)=5
               AND (SELECT count(*) FROM booking_race.allocation WHERE booking_id>=1000)=10
            """, observer);
        Require(await totals.ExecuteScalarAsync(ct) is true, "Лишний результат, claim или частичный эффект остался в книге.");
        Console.WriteLine("Booking idempotency: 100 PG18 backends, 99 unique-key waiters, one effect; lost response replay unchanged, payload conflict, rollback handoff, terminal busy and tenant/actor/operation scope verified.");
    }

    private async Task<CommandReceipt> ProveLostResponseAsync(NpgsqlConnection observer, NpgsqlConnection owner,
        string key, ConfirmContents body, CancellationToken ct)
    {
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var prepared = new TaskCompletionSource<CommandReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pid = new int[Simultaneous - 1];
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyCount = 0;
        var effects = 0;

        var original = FixtureIdempotentWriter.ConfirmAsync(owner, First, key, body, round.Token, async (_, result, token) =>
        {
            Interlocked.Increment(ref effects);
            prepared.SetResult(result);
            await finish.Task.WaitAsync(token);
        });
        Task<CommandReceipt[]>? others = null;
        try
        {
            if (await Task.WhenAny(prepared.Task, original).WaitAsync(round.Token) == original)
                throw new ProofFailure("Исходное действие не подготовило результат.");
            var truth = await prepared.Task;
            Require(truth is { Status: RequestStatus.Confirmed, BookingId: not null, Snapshot: 1 }, "Не подготовлена исходная пара.");

            async Task<CommandReceipt> ReplayAsync(int i)
            {
                await using var connection = await source.OpenConnectionAsync(round.Token);
                await checkBackend(connection, round.Token);
                pid[i] = connection.ProcessID;
                if (Interlocked.Increment(ref readyCount) == pid.Length)
                    ready.SetResult();

                // Другой вид времени, то же абсолютное UTC-окно и тот же канонический ключ.
                var alternative = body with { Start = body.Start.ToOffset(TimeSpan.FromHours(5)),
                    End = body.End.ToOffset(TimeSpan.FromHours(-4)) };
                return await FixtureIdempotentWriter.ConfirmAsync(connection, First, key, alternative, round.Token,
                    (_, _, _) =>
                    {
                        Interlocked.Increment(ref effects);
                        throw new ProofFailure("Повтор повторно исполнил бизнес-эффект.");
                    });
            }

            others = Task.WhenAll(Enumerable.Range(0, pid.Length).Select(ReplayAsync));
            await ready.Task.WaitAsync(round.Token);
            Require(pid.All(id => id > 0 && id != owner.ProcessID && id != observer.ProcessID) &&
                    pid.Distinct().Count() == Simultaneous - 1, "Нужны 100 разных backend одной PG18 пробы.");
            await SeeClaimWaitersAsync(observer, pid, round.Token);
            await VerifyAbsentAsync(observer, Identity(First, key), truth.BookingId!.Value, ct);

            finish.SetResult();
            _ = await original; // Ответ после успешного COMMIT намеренно не доставляется вызывающему коду.
            var responses = await others;
            Require(responses.Length == Simultaneous - 1 && responses.All(x => x == truth) && effects == 1,
                "Потерянный ответ должен восстановиться из той же записи без нового действия.");
            var afterLoss = await FixtureIdempotentWriter.ConfirmAsync(observer, First, key, body, ct,
                (_, _, _) => throw new ProofFailure("Повтор после известного COMMIT снова исполнил действие."));
            Require(afterLoss == truth, "Новый запрос после отброшенного ответа не вернул сохранённый результат.");
            return truth;
        }
        finally
        {
            await round.CancelAsync();
            try { await original; } catch (Exception) { /* Уже проверенный сбой не маскируем при дренировании. */ }
            try { if (others is not null) await others; } catch (Exception) { /* Закрываем все backend. */ }
        }
    }

    private async Task ProveRollbackHandoffAsync(NpgsqlConnection observer, NpgsqlConnection owner, CancellationToken ct)
    {
        await using var other = await source.OpenConnectionAsync(ct);
        await checkBackend(other, ct);
        Require(other.ProcessID != owner.ProcessID && other.ProcessID != observer.ProcessID, "Rollback требует отдельного backend.");
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var staged = new TaskCompletionSource<CommandReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var abort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var body = Window(11);
        const string key = "rollback-key";
        var failed = FixtureIdempotentWriter.ConfirmAsync(owner, First, key, body, round.Token, async (tx, receipt, token) =>
        {
            await VerifyStagedAsync(owner, tx, Identity(First, key), receipt.BookingId!.Value, token);
            staged.SetResult(receipt);
            await abort.Task.WaitAsync(token);
            throw new FixtureAbort();
        });
        Task<CommandReceipt>? retry = null;
        try
        {
            if (await Task.WhenAny(staged.Task, failed).WaitAsync(round.Token) == failed)
                throw new ProofFailure("Не подготовлена транзакция для испытания отката.");
            var discarded = await staged.Task;
            retry = FixtureIdempotentWriter.ConfirmAsync(other, First, key, body, round.Token);
            await SeeClaimWaitersAsync(observer, [other.ProcessID], round.Token);
            await VerifyAbsentAsync(observer, Identity(First, key), discarded.BookingId!.Value, ct);
            abort.SetResult();
            try
            {
                await failed;
                throw new ProofFailure("Намеренный сбой не откатил команду.");
            }
            catch (FixtureAbort) { }

            var final = await retry;
            Require(final is { Status: RequestStatus.Confirmed, BookingId: not null } && final.BookingId != discarded.BookingId,
                "После rollback ждавший повтор не принял ключ как новый исполнитель.");
            await VerifyEffectAsync(observer, First, body, final, ct);
            await VerifyReceiptAsync(observer, Identity(First, key), body, final, ct);
            await VerifyBookingAbsentAsync(observer, A.Tenant, discarded.BookingId.Value, ct);
        }
        finally
        {
            await round.CancelAsync();
            try { await failed; } catch (Exception) { /* Закрываем откатившийся backend. */ }
            try { if (retry is not null) await retry; } catch (Exception) { /* Дренируем ожидающего. */ }
        }
    }

    private static async Task ProveTerminalBusyAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var body = Window(12) with { Court = Court2 };
        var occupied = new PairRequest(401, Court, Coach, body.Start, body.End);
        var atOtherVenue = new FixtureActor(A2, Actor);
        Require(await FixtureBookingWriter.ConfirmAsync(connection, A, occupied, ct) is { Status: PairStatus.Confirmed },
            "Не создан занятый контрольный слот.");
        const string key = "busy-key";
        var snapshot = await FixtureHoldProof.ReadLedgerSignatureAsync(connection, ct);
        // Другой корт свободен: синтетическая попытка может добавить его, но тот же тренер вызовет 23P01.
        Require(await FixtureIdempotentWriter.ConfirmAsync(connection, atOtherVenue, key, body, ct) == new CommandReceipt(RequestStatus.Busy),
            "Занятость должна сохранять терминальный Busy.");
        Require(await FixtureHoldProof.ReadLedgerSignatureAsync(connection, ct) == snapshot,
            "Сохранение Busy не откатило частично вставленный эффект.");
        Require(await FixtureMoveWriter.CancelAsync(connection, A, new(occupied.Id, 1), TimeSpan.FromSeconds(4), ct) is
            { Status: PairChangeStatus.Cancelled }, "Не освобождён контрольный слот.");
        var free = await FixtureHoldProof.ReadLedgerSignatureAsync(connection, ct);
        Require(await FixtureIdempotentWriter.ConfirmAsync(connection, atOtherVenue, key, body, ct) == new CommandReceipt(RequestStatus.Busy),
            "Повтор Busy не должен переисполняться даже на освобождённом слоте.");
        Require(await FixtureHoldProof.ReadLedgerSignatureAsync(connection, ct) == free, "Сохранённый Busy изменил книгу.");
        await VerifyReceiptAsync(connection, Identity(atOtherVenue, key), body, new(RequestStatus.Busy), ct, A2.Venue);

        const string freshKey = "after-busy";
        var fresh = await FixtureIdempotentWriter.ConfirmAsync(connection, atOtherVenue, freshKey, body, ct);
        await VerifyEffectAsync(connection, atOtherVenue, body, fresh, ct);
        await VerifyReceiptAsync(connection, Identity(atOtherVenue, freshKey), body, fresh, ct, A2.Venue);
    }

    private static async Task RejectIncompleteClaimAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var id = Identity(First, "no-result");
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            Require(await FixtureIdempotentWriter.TryClaimAsync(connection, tx, id,
                FixtureIdempotentWriter.Fingerprint(A.Venue, Window(13)), ct), "Нет контрольного claim без результата.");
            try
            {
                await tx.CommitAsync(ct);
                throw new ProofFailure("Claim без ответа не должен пройти COMMIT.");
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation &&
                                              e.ConstraintName == "fixture_terminal_required") { }
        }
        await VerifyAbsentAsync(connection, id, 0, ct);
    }

    private static async Task SeeClaimWaitersAsync(NpgsqlConnection observer, int[] pids, CancellationToken ct)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(TimeSpan.FromSeconds(7));
        await using var observe = new NpgsqlCommand("""
            SELECT count(*) FROM pg_stat_activity
            WHERE pid=ANY(@ids) AND datname=current_database() AND state='active' AND wait_event_type='Lock'
              AND position('idempotency-claim' IN query)>0
            """, observer);
        observe.Parameters.AddWithValue("ids", pids);
        while (true)
        {
            if (await observe.ExecuteScalarAsync(window.Token) is long count && count == pids.Length)
                return;
            await Task.Delay(20, window.Token);
        }
    }

    private static async Task VerifyStagedAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        FixtureCommandIdentity identity, int booking, CancellationToken ct)
    {
        await using var check = new NpgsqlCommand("""
            SELECT (SELECT booking_id FROM booking_race.fixture_command_receipt
                    WHERE tenant_id=@tenant AND actor_id=@actor AND operation=@operation AND command_key=@key)=@booking
               AND (SELECT count(*) FROM booking_race.allocation WHERE tenant_id=@tenant AND booking_id=@booking)=2
            """, connection, tx);
        AddIdentity(check, identity);
        check.Parameters.AddWithValue("booking", booking);
        Require(await check.ExecuteScalarAsync(ct) is true, "Откат нужен после фиксации пары и ответа в одной транзакции.");
    }

    private static async Task VerifyAbsentAsync(NpgsqlConnection connection, FixtureCommandIdentity identity,
        int booking, CancellationToken ct)
    {
        await using var check = new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT 1 FROM booking_race.fixture_command_claim
                        WHERE tenant_id=@tenant AND actor_id=@actor AND operation=@operation AND command_key=@key)
               AND NOT EXISTS (SELECT 1 FROM booking_race.fixture_command_receipt
                        WHERE tenant_id=@tenant AND actor_id=@actor AND operation=@operation AND command_key=@key)
            """, connection);
        AddIdentity(check, identity);
        Require(await check.ExecuteScalarAsync(ct) is true, "Незавершённый claim или ответ уже видны снаружи.");
        if (booking != 0)
            await VerifyBookingAbsentAsync(connection, identity.Tenant, booking, ct);
    }

    private static async Task VerifyBookingAbsentAsync(NpgsqlConnection connection, Guid tenant, int booking, CancellationToken ct)
    {
        await using var check = new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT 1 FROM booking_race.booking WHERE tenant_id=@tenant AND id=@booking)
               AND NOT EXISTS (SELECT 1 FROM booking_race.snapshot WHERE tenant_id=@tenant AND booking_id=@booking)
               AND NOT EXISTS (SELECT 1 FROM booking_race.allocation WHERE tenant_id=@tenant AND booking_id=@booking)
            """, connection);
        check.Parameters.AddWithValue("tenant", tenant);
        check.Parameters.AddWithValue("booking", booking);
        Require(await check.ExecuteScalarAsync(ct) is true, "Тестовый отменённый эффект остался виден.");
    }

    private static async Task VerifyEffectAsync(NpgsqlConnection connection, FixtureActor scope,
        ConfirmContents contents, CommandReceipt receipt, CancellationToken ct)
    {
        Require(receipt is { Status: RequestStatus.Confirmed, BookingId: not null, Snapshot: 1 },
            "Терминальный ответ не привязан к подтверждённому снимку.");
        await using var check = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM booking_race.booking b JOIN booking_race.snapshot s
                    ON (s.tenant_id,s.booking_id,s.id)=(b.tenant_id,b.id,b.current_snapshot)
                WHERE b.tenant_id=@tenant AND b.id=@id AND b.state='confirmed' AND s.id=1 AND s.venue_id=@venue
                  AND s.court_id=@court AND s.coach_id=@coach AND s.during=tstzrange(@lo,@hi,'[)')
            ) AND (SELECT count(*) FROM booking_race.allocation
                    WHERE tenant_id=@tenant AND booking_id=@id AND snapshot_id=1 AND state='confirmed')=2
            """, connection);
        check.Parameters.AddWithValue("tenant", scope.Site.Tenant);
        check.Parameters.AddWithValue("id", receipt.BookingId!.Value);
        check.Parameters.AddWithValue("venue", scope.Site.Venue);
        check.Parameters.AddWithValue("court", contents.Court);
        check.Parameters.AddWithValue("coach", contents.Coach);
        check.Parameters.AddWithValue("lo", contents.Start.ToUniversalTime());
        check.Parameters.AddWithValue("hi", contents.End.ToUniversalTime());
        Require(await check.ExecuteScalarAsync(ct) is true, "Ответ не относится к точному синтетическому эффекту.");
    }

    private static async Task VerifyReceiptAsync(NpgsqlConnection connection, FixtureCommandIdentity identity,
        ConfirmContents contents, CommandReceipt result, CancellationToken ct, Guid? venue = null)
    {
        await using var check = new NpgsqlCommand("""
            SELECT fingerprint,outcome,booking_id,snapshot_id
            FROM booking_race.fixture_command_claim JOIN booking_race.fixture_command_receipt
              USING (tenant_id,actor_id,operation,command_key)
            WHERE tenant_id=@tenant AND actor_id=@actor AND operation=@operation AND command_key=@key
            """, connection);
        AddIdentity(check, identity);
        await using var rows = await check.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct) &&
                rows.GetFieldValue<byte[]>(0).SequenceEqual(FixtureIdempotentWriter.Fingerprint(venue ?? A.Venue, contents)) &&
                rows.GetString(1) == (result.Status == RequestStatus.Confirmed ? "confirmed" : "busy") &&
                (rows.IsDBNull(2) ? (int?)null : rows.GetInt32(2)) == result.BookingId &&
                (rows.IsDBNull(3) ? (int?)null : rows.GetInt32(3)) == result.Snapshot &&
                !await rows.ReadAsync(ct), "Сохранён не тот fingerprint или терминальный ответ.");
    }

    private static async Task RecordOtherAsync(NpgsqlConnection connection, NpgsqlTransaction tx, FixtureCommandIdentity other,
        ConfirmContents contents, CancellationToken ct)
    {
        Require(await FixtureIdempotentWriter.TryClaimAsync(connection, tx, other,
            FixtureIdempotentWriter.Fingerprint(A.Venue, contents), ct), "Не создан ключ другой тестовой операции.");
        await FixtureIdempotentWriter.StoreReceiptAsync(connection, tx, other, new(RequestStatus.Busy), ct);
    }

    private static void AddIdentity(NpgsqlCommand command, FixtureCommandIdentity id)
    {
        command.Parameters.AddWithValue("tenant", id.Tenant);
        command.Parameters.AddWithValue("actor", id.Actor);
        command.Parameters.AddWithValue("operation", id.Operation);
        command.Parameters.AddWithValue("key", id.Key);
    }

    private static FixtureCommandIdentity Identity(FixtureActor scope, string key) =>
        new(scope.Site.Tenant, scope.Actor, FixtureIdempotentWriter.ConfirmOperation, key);

    private static ConfirmContents Window(int hour) => new(Court, Coach, Day.AddHours(hour), Day.AddHours(hour + 1));

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }

    private sealed class FixtureAbort : InvalidOperationException;
}

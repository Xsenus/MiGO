using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class JoinedDurableSessionProof
{
    private static readonly Guid A = Id("10000000", 1);
    private static readonly Guid B = Id("10000000", 2);
    private static readonly Guid A1 = Id("20000000", 1);
    private static readonly Guid A2 = Id("20000000", 2);
    private static readonly Guid Account = Id("30000000", 6);
    private static readonly Guid Booking = Id("40000000", 6);
    private static readonly Guid OldSession = Id("50000000", 6);
    private static readonly Guid Renewed = Id("50000000", 7);
    private static readonly Guid ShortSession = Id("50000000", 8);
    private static readonly Guid ReadSession = Id("50000000", 26);
    private static readonly Guid BSession = Id("50000000", 16);
    private static readonly Guid Original = Id("70000000", 6);
    private static readonly Guid NewAdmission = Id("70000000", 7);
    private static readonly Guid Item1 = Id("60000000", 1);
    private static readonly Guid Item2 = Id("60000000", 2);
    private static readonly Guid Item3 = Id("60000000", 3);
    private static readonly Guid Item4 = Id("60000000", 4);
    private static readonly Guid Item5 = Id("60000000", 5);

    internal static async Task<int> RunAsync(string path, bool restored, bool profiles)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected || (restored && profiles))
            return 2;
        var passwords = new string[restored ? 4 : profiles ? 7 : 5];
        for (var i = 0; i < passwords.Length; i++)
        {
            var password = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(password))
                return 2;
            passwords[i] = password!;
        }

        var stage = "собственные изолированные backend";
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = deadline.Token;
            await using var resolver = PersistentBookingMoveProof.Source(socket, "migo_probe_resolver", passwords[0]);
            await using var reader = PersistentBookingMoveProof.Source(socket, "migo_d2_reader", passwords[1], proveNoReset: true);
            await using var writer = PersistentBookingMoveProof.Source(socket, "migo_d2_writer", passwords[2], proveNoReset: true);
            await using var control = PersistentBookingMoveProof.Source(socket, "migo_bootstrap", passwords[^1], maxPool: 2);
            await using var observe = await control.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observe, socket.Run, "migo_bootstrap", ct);
            var readPid = await CleanAsync(reader, socket.Run, "migo_d2_reader", ct);
            var writePid = await CleanAsync(writer, socket.Run, "migo_d2_writer", ct);
            var ef = new StandEfBookingCas(collectEvidence: true);
            var read = new PostgresVenueBookingRead(resolver, reader, VenueSessionAuthority.Durable);
            var move = new PostgresVenueBookingMove(resolver, writer, ef, VenueSessionAuthority.Durable);
            var a = Scope(A, OldSession);
            var b = Scope(B, BSession);

            if (restored)
            {
                stage = "восстановленная база D2, отзыв A и квитанция B";
                Require(new[] { readPid, writePid, observe.ProcessID }.Distinct().Count() == 3 &&
                        await SnapshotAsync(observe, A, A1, ct) == new Snapshot(Item1, 3, 2, 2, 2) &&
                        await SnapshotAsync(observe, A, A2, ct) == new Snapshot(Item3, 1, 0, 0, 0) &&
                        await SnapshotAsync(observe, B, A1, ct) == new Snapshot(Item5, 2, 1, 1, 1),
                    "Неверные версии или эффекты в восстановленном кластере.");
                await AssertAccessDeniedAsync(a, Command(Item2, 1, "d2-initial"));
                await ReadAsync(b, A1, true);
                var otherClub = Command(Item5, 1, "d2-other-club");
                await CheckRestrictedSessionAsync();
                var matched = await move.ReconcileObservedAsync(b, otherClub, ct);
                Require(matched is { Phase: VenueBookingMovePhase.Reconciled, Result.Status: VenueBookingMoveStatus.Committed } &&
                        matched.Result.Receipt == new VenueBookingMoveReceipt(Booking, Item5, 2),
                    "Квитанция B не совпала после восстановления.");
                await MoveAsync(b, otherClub, VenueBookingMovePhase.Replayed);
                await AssertAccessDeniedAsync(Scope(A, Renewed), Command(Item1, 2, "d2-write-first"));
                await AssertAccessDeniedAsync(Scope(B, OldSession), otherClub);
                await ReadAsync(b, A1, true);
                Require(ef.Started == 0 &&
                        await CleanAsync(reader, socket.Run, "migo_d2_reader", ct) == readPid &&
                        await CleanAsync(writer, socket.Run, "migo_d2_writer", ct) == writePid,
                    "Повтор после восстановления начал UPDATE или сменил соединение.");
                Console.WriteLine("Joined session D2: restored A rejects old and renewed sessions, B reconciles and replays its own receipt, no EF update, clean pooled readers and writers.");
                Console.WriteLine("Joined session D2: restored live A reads A1 only, cannot move or reconcile, unchanged A2 and independent B.");
                return 0;
            }

            // The restored cluster never receives the revoker login.
            await using var revoker = PersistentBookingMoveProof.Source(socket, "migo_d2_revoker_a", passwords[3]);
            await using var block = await control.OpenConnectionAsync(ct);
            await using var revoke = await revoker.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(block, socket.Run, "migo_bootstrap", ct);
            await PersistentBookingMoveProof.IdentityAsync(revoke, socket.Run, "migo_d2_revoker_a", ct);
            Require(new[] { readPid, writePid, observe.ProcessID, block.ProcessID, revoke.ProcessID }.Distinct().Count() == 5,
                "Не наблюдаются раздельные backend reader, writer, revoker, lock holder и независимой сверки.");

            // Profile readers run on a second empty cluster. The recovery source and its copy never open these roles.
            if (profiles)
            {
                await using var clientReader = PersistentBookingMoveProof.Source(socket, "migo_d2_client_reader", passwords[4], proveNoReset: true);
                await using var coachReader = PersistentBookingMoveProof.Source(socket, "migo_d2_coach_reader", passwords[5], proveNoReset: true);
                var clientPid = await CleanAsync(clientReader, socket.Run, "migo_d2_client_reader", ct);
                var coachPid = await CleanAsync(coachReader, socket.Run, "migo_d2_coach_reader", ct);
                var pids = new[] { readPid, writePid, clientPid, coachPid, observe.ProcessID, block.ProcessID, revoke.ProcessID };
                Require(pids.Distinct().Count() == pids.Length,
                    "Не наблюдаются раздельные backend читателей, writer, revoker, lock holder и независимой сверки.");

                stage = "расписание тренера D2, смена назначения и отзыв доступа";
                await using (var second = PersistentBookingMoveProof.Source(socket, "migo_d2_coach_reader", passwords[5], proveNoReset: true))
                await using (var third = PersistentBookingMoveProof.Source(socket, "migo_d2_coach_reader", passwords[5], proveNoReset: true))
                    await CheckCoachAsync(resolver, [coachReader, second, third], socket.Run, read,
                        new PostgresVenueBookingRead(resolver, clientReader, VenueSessionAuthority.Durable),
                        move, observe, block, coachPid, ct);
                Require(await CleanAsync(coachReader, socket.Run, "migo_d2_coach_reader", ct) == coachPid,
                    "Не подтверждена очистка соединения тренера после чтения A/B.");

                stage = "свои брони клиента D2 и отзыв связи";
                await CheckClientAsync(resolver, clientReader, read, move, observe, block, clientPid, ct);
                Require(await CleanAsync(clientReader, socket.Run, "migo_d2_client_reader", ct) == clientPid,
                    "Не подтверждена очистка клиентского подключения после чтения A/B.");
            }

            stage = "A1/A2/B, права и первая запись";
            var outsideA2 = await SnapshotAsync(observe, A, A2, ct);
            var outsideB = await SnapshotAsync(observe, B, A1, ct);
            Require(outsideA2 == new Snapshot(Item3, 1, 0, 0, 0) && outsideB == new Snapshot(Item4, 1, 0, 0, 0) &&
                    await SnapshotAsync(observe, A, A1, ct) == new Snapshot(Item1, 1, 0, 0, 0),
                "Не подтверждён исходный снимок обоих клубов и двух площадок.");
            stage = "границы tenant и savepoint в D2";
            await using (var readLease = await reader.OpenConnectionAsync(ct))
            await using (var writeLease = await writer.OpenConnectionAsync(ct))
            await using (var wrongTx = await writeLease.BeginTransactionAsync(ct))
            {
                Require(!await PostgresVenueAuthority.BindTenantAsync(readLease, wrongTx, A, ct),
                    "Привязка приняла транзакцию другого соединения.");
                await RequireCleanScopeAsync(readLease, null, ct);
                await RequireCleanScopeAsync(writeLease, wrongTx, ct);
            }
            await CheckBindingAsync(reader, readPid, socket.Run, "migo_d2_reader", ct);
            await CheckBindingAsync(writer, writePid, socket.Run, "migo_d2_writer", ct);

            stage = "чтение A1/A2/B и первая запись";
            await ReadAsync(a, A1, true);
            await ReadAsync(a, A2, false);
            await ReadAsync(b, A1, true);
            await ReadAsync(Scope(B, OldSession), A1, false);
            Require(await LegacyActiveAsync(observe, B, ct), "Legacy-only контроль B должен быть положительным.");
            await ReadAsync(a with { RegisteredPublicId = "fixture-b" }, A1, false);
            var invalidPage = await read.ReadListObservedAsync(a, A1, null, 1, ReadBookingState.Held, null, ct);
            Require(invalidPage.Phase == PostgresReadPhase.InvalidProjection && Denied(invalidPage.Response),
                "Непредставимая дата в A1 должна блокировать даже отфильтрованную страницу.");
            var day = new DateTimeOffset(2030, 1, 2, 0, 0, 0, TimeSpan.Zero);
            var week = new ScheduleWindow(day, day + ScheduleReadLimits.WindowSpan);
            var a1Page = await read.ReadWindowAsync(a, A1, week, 2, null, null, ct);
            Require(a1Page is { Status: ScopedReadStatus.Found, Rows: [var firstRow, var secondRow], Next: null } &&
                    firstRow == new BookingReadRow(Id("40000000", 1), new(day.AddHours(10), day.AddHours(11)), ReadBookingState.Confirmed) &&
                    secondRow == (firstRow with { Id = Booking }) &&
                    Denied(await read.ReadWindowAsync(a, A2, week, 2, null, null, ct)),
                "За неделю нужны только две брони A1, без чужих A2/B и непредставимой даты за пределами окна.");
            Require(Denied(await read.ReadListAsync(a, A2, 1, null, null, ct)) &&
                    Denied(await read.ReadListAsync(Scope(B, OldSession), A1, 1, null, null, ct)) &&
                    Denied(await read.ReadListAsync(a with { RegisteredPublicId = "fixture-b" }, A1, 1, null, null, ct)),
                "Список требует действующей D2 сессии и точного клуба и площадки.");
            var first = Command(Item2, 1, "d2-initial");
            await MoveAsync(a, first with { Venue = A2, Item = Item3 }, VenueBookingMovePhase.FirstAccessDenied);
            await MoveAsync(Scope(B, OldSession), first, VenueBookingMovePhase.FirstAccessDenied);
            Require(ef.Started == 0, "Неавторизованные scope начали EF UPDATE.");

            stage = "отмена перед COMMIT и новая попытка на другом backend";
            await CheckCancellationAsync(resolver, writer, writePid, a, first, ct);
            Require(await CleanAsync(writer, socket.Run, "migo_d2_writer", ct) == writePid &&
                    await SnapshotAsync(observe, A, A1, ct) == new Snapshot(Item1, 1, 0, 0, 0),
                "Отмена перед COMMIT должна очистить контекст и откатить все четыре записи.");
            writer.Clear();
            var cancelledPid = writePid;
            writePid = await CleanAsync(writer, socket.Run, "migo_d2_writer", ct);
            Require(writePid != cancelledPid, "Для повтора нужен новый backend.");
            await MoveAsync(a, first, VenueBookingMovePhase.Committed);
            var baseline = new Snapshot(Item2, 2, 1, 1, 1);
            Require(ef.Started == 1 && ef.LastEvidence?.Server.BackendPid == writePid &&
                    await SnapshotAsync(observe, A, A1, ct) == baseline,
                "Повтор на другом backend должен создать ровно один общий набор эффектов.");
            Console.WriteLine("Joined session D2: reader and writer reject tenant changes; SQL error, savepoints, clean A to B pool reuse, cancellation and retry on a new backend verified.");
            stage = "повтор и сверка подтверждённого переноса";
            await MoveAsync(a, first, VenueBookingMovePhase.Replayed);
            var currentReceipt = await move.ReconcileObservedAsync(a, first, ct);
            Require(currentReceipt is { Result.Status: VenueBookingMoveStatus.Committed, Phase: VenueBookingMovePhase.Reconciled } &&
                    currentReceipt.Result.Receipt == new VenueBookingMoveReceipt(Booking, Item2, 2) && ef.Started == 1 &&
                    await SnapshotAsync(observe, A, A1, ct) == baseline, "Сверка и повтор не должны повторять эффект.");

            await using (var wrong = await revoke.BeginTransactionAsync(ct))
            {
                Require(!await RevokeAsync(revoke, wrong, B, "admission", Original, ct),
                    "Доверенный LOGIN A достиг B через GUC.");
                await using var noLock = new NpgsqlCommand("""
                    SELECT NOT EXISTS (SELECT FROM pg_catalog.pg_locks WHERE pid=pg_catalog.pg_backend_pid() AND locktype='advisory')
                    """, revoke, wrong);
                Require(await noLock.ExecuteScalarAsync(ct) is true, "Чужой scope не должен брать lock.");
                await wrong.CommitAsync(ct);
            }
            await ReadAsync(b, A1, true);

            stage = "финальная D1 проверка: серверный срок после всех четырёх строк";
            var expires = await IssueAsync(block, Original, ShortSession, createAdmission: false, "2 seconds", ct);
            var shortMove = Command(Item1, 2, "d2-expired-before-commit");
            var sawPending = false;
            var expired = await move.MoveObservedAsync(Scope(A, ShortSession), shortMove, ct,
                async (pending, token) =>
                {
                    Require(!sawPending && pending.BackendPid == writePid && ef.LastEvidence is { Affected: 1 } evidence &&
                            evidence.Server == pending && await SnapshotAsync(observe, A, A1, token) == baseline,
                        "Нет четырёх невидимых вне транзакции записей на том же EF/raw PID/XID.");
                    sawPending = true;
                    await WaitUntilExpiredAsync(observe, expires, token);
                }, beforeFinalAuthority: true);
            Require(sawPending && ef.Started == 2 && expired is { Result.Receipt: null, Phase: VenueBookingMovePhase.PostWriteAccessDenied } &&
                    await SnapshotAsync(observe, A, A1, ct) == baseline,
                "Действительное истечение D1 перед финальной проверкой должно откатить все четыре записи.");
            var missingReceipt = await move.ReconcileObservedAsync(a, shortMove, ct);
            Require(missingReceipt is { Result.Receipt: null, Phase: VenueBookingMovePhase.NoReceipt } && ef.Started == 2,
                "Откат не оставляет квитанцию или разрешение повторить.");

            stage = "отзыв раньше изменения и финальная проверка начатого чтения";
            var newCommand = Command(Item1, 2, "d2-revoked-first");
            await using (var stopped = await block.BeginTransactionAsync(ct))
            {
                await using var table = new NpgsqlCommand("LOCK TABLE migo_c1_read.booking IN ACCESS EXCLUSIVE MODE", block, stopped);
                await table.ExecuteNonQueryAsync(ct);
                var reading = read.ReadObservedAsync(a, A1, Booking, ct).AsTask();
                await ObserveWaitAsync(observe, readPid, block.ProcessID, advisory: false, reading, ct);

                await using (var removing = await revoke.BeginTransactionAsync(ct))
                {
                    Require(await RevokeAsync(revoke, removing, A, "admission", Original, ct),
                        "Не выполнен точный D1 revoke членства A.");
                    var writing = move.MoveObservedAsync(a, newCommand, ct).AsTask();
                    await ObserveWaitAsync(observe, writePid, revoke.ProcessID, advisory: true, writing, ct);
                    await removing.CommitAsync(ct);
                    Require((await writing).Phase == VenueBookingMovePhase.FirstAccessDenied && ef.Started == 2,
                        "Отзыв перед командой должен отказать до EF UPDATE.");
                }
                await stopped.CommitAsync(ct);
                Require(await reading is { Response.Status: ScopedReadStatus.Unavailable, Response.Row: null,
                            Phase: PostgresReadPhase.FinalMissing },
                    "Материализованный ранее кандидат должен отклониться финальным D1 SQL, не ошибкой транспорта.");
            }
            Require(await LegacyActiveAsync(observe, A, ct), "Старая C1 сессия должна оставаться актуальной для контроля no fallback.");
            await AssertAccessDeniedAsync(a, first);
            Require(await SnapshotAsync(observe, A, A1, ct) == baseline && ef.Started == 2,
                "D1 revoke изменил или повторно выполнил эффекты.");
            Console.WriteLine("Joined session D2: A1/A2/B and no legacy fallback, latest PostgreSQL snapshot denies " +
                "read/replay/reconcile/new Move after committed admission revoke; observed PostgreSQL advisory ordering.");

            stage = "новая инкарнация и отдельное право площадки";
            await IssueAsync(block, NewAdmission, Renewed, createAdmission: true, "1 hour", ct);
            var renewed = Scope(A, Renewed);
            await AssertAccessDeniedAsync(renewed, first);
            await MoveAsync(renewed, newCommand, VenueBookingMovePhase.FirstAccessDenied);
            await GrantVenueAsync(block, ct);
            await ReadAsync(renewed, A1, true);
            await ReadAsync(renewed, A2, false);
            await AssertAccessDeniedAsync(a, first);
            Require(ef.Started == 2, "Повторный допуск не должен выполнять прежнюю команду.");

            stage = "EF/receipt/audit/outbox раньше ожидающего отзыва";
            var crossed = new TaskCompletionSource<VenueBookingPendingAttempt>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var later = Command(Item1, 2, "d2-write-first");
            var committing = move.MoveObservedAsync(renewed, later, ct,
                async (pending, token) =>
                {
                    Require(ef.LastEvidence is { Affected: 1 } evidence && pending == evidence.Server,
                        "Precommit observation не совпала с EF backend и XID.");
                    crossed.SetResult(pending);
                    await finish.Task.WaitAsync(token);
                }, beforeFinalAuthority: true).AsTask();
            try
            {
                await Task.WhenAny(crossed.Task, committing).WaitAsync(ct);
                Require(crossed.Task.IsCompletedSuccessfully && (await crossed.Task).BackendPid == writePid,
                    "Вторая разрешённая команда не дошла до общего precommit.");
                await using var late = await revoke.BeginTransactionAsync(ct);
                var removing = RevokeAsync(revoke, late, A, "session", Renewed, ct);
                await ObserveWaitAsync(observe, revoke.ProcessID, writePid, advisory: true, removing, ct);
                Require(await SnapshotAsync(observe, A, A1, ct) == baseline, "Ожидающий отзыв увидел незакоммиченные эффекты.");
                finish.SetResult();
                var committed = await committing;
                Require(committed is { Result.Status: VenueBookingMoveStatus.Committed, Phase: VenueBookingMovePhase.Committed } &&
                        committed.Result.Receipt == new VenueBookingMoveReceipt(Booking, Item1, 3),
                    "Первый ответ A1 до отзыва должен содержать квитанцию именно этой брони, позиции и версии.");
                Require(await removing, "После записи должен завершиться ожидающий отзыв сессии.");
                await late.CommitAsync(ct);
            }
            finally
            {
                finish.TrySetResult();
            }
            await AssertAccessDeniedAsync(renewed, later);
            Require(ef.Started == 3 && await SnapshotAsync(observe, A, A1, ct) == new Snapshot(Item1, 3, 2, 2, 2),
                "Запись перед отзывом должна создать ровно по одному durable эффекту, без replay DML.");
            Require(await SnapshotAsync(observe, A, A2, ct) == outsideA2 &&
                    await SnapshotAsync(observe, B, A1, ct) == outsideB, "Независимые A2/B изменены.");
            VenueCalendarCursor? cursor = null;
            if (profiles)
            {
                stage = "страницы календаря D2, смена полномочий и данных";
                cursor = await CheckCalendarAsync(read, b, observe, block, readPid, ct);
            }
            await ReadAsync(b, A1, true);
            stage = "действующая сессия A, смена полномочий и соседний филиал";
            await IssueAsync(block, NewAdmission, ReadSession, createAdmission: false, "1 hour", ct);
            await MoveAsync(Scope(A, ReadSession), later, VenueBookingMovePhase.Replayed);
            await using (var tx = await block.BeginTransactionAsync(ct))
            {
                await SetControlScopeAsync(block, tx, ct);
                await using var restrict = new NpgsqlCommand("""
                    UPDATE migo_c1_read.venue_grant SET move_allowed=false
                    WHERE tenant_id=@tenant AND account_id=@account AND venue_id=@venue AND active AND move_allowed
                    """, block, tx);
                restrict.Parameters.AddWithValue("tenant", A);
                restrict.Parameters.AddWithValue("account", Account);
                restrict.Parameters.AddWithValue("venue", A1);
                Require(await restrict.ExecuteNonQueryAsync(ct) == 1, "Не отозвано разрешение переноса на A1.");
                await tx.CommitAsync(ct);
            }
            await CheckRestrictedSessionAsync();
            await MoveAsync(b, Command(Item5, 1, "d2-other-club"), VenueBookingMovePhase.Committed);
            if (profiles)
            {
                Require(Denied(await read.ReadListAsync(b, A1, 1, null, cursor, ct)),
                    "После переноса нельзя продолжать выдачу из старой версии календаря.");
                await CheckCalendarLimitAsync(read, b, block, ct);
                stage = "календарь D2 на длинной истории";
                await CheckCalendarHistoryAsync(read, b, block, reader, ct);
            }
            Require(ef.Started == 4 && await SnapshotAsync(observe, B, A1, ct) == new Snapshot(Item5, 2, 1, 1, 1) &&
                    await CleanAsync(reader, socket.Run, "migo_d2_reader", ct) == readPid &&
                    await CleanAsync(writer, socket.Run, "migo_d2_writer", ct) == writePid,
                "Контекст/физическое соединение A не должно загрязнить B и следующие leases.");
            if (profiles)
            {
                Console.WriteLine("Joined session D2: venue calendar pages, scoped cursors, invalid projection, concurrent disable and 256-row limit verified.");
                Console.WriteLine("Joined session D2: calendar overlap before limit, window-bound cursors and 256/257 in-window candidates verified.");
                Console.WriteLine("Joined session D2: 10000 historical bookings, two current rows and scoped window index verified.");
                Console.WriteLine("Joined session D2: client-only RLS, own card and pages, binding revoke and reissue verified.");
                Console.WriteLine("Joined session D2: coach-only RLS, venue schedule, reassignment and concurrent revoke verified.");
                Console.WriteLine("Joined session D2: coach card, list and window avoid 1024 unrelated lessons in custom and generic plans.");
                Console.WriteLine("Joined session D2: three simultaneous coach reads, dense 256/257 window, isolated revoke and clean reused backends verified.");
            }
            Console.WriteLine("Joined session D2: fresh incarnation requires new scoped venue membership, no ABA; " +
                "write-first observed before session revoke, exact A1/A2/B snapshots and reused clean backend.");
            Console.WriteLine("Joined session D2: EF, receipt, audit and outbox share one real pending PID/XID; " +
                "PostgreSQL expiry before final authority rolls all back, then authorized commit produces a single effect set.");
            Console.WriteLine("Joined session D2: live A reads A1 only, lost Move denies receipt and new commands, wrong subject and venue denied, B still authorized.");
            return 0;

            async Task CheckRestrictedSessionAsync()
            {
                var current = Scope(A, ReadSession);
                var issued = Command(Item1, 2, "d2-write-first");
                var newMove = Command(Item2, 3, "d2-read-only");
                await ReadAsync(current, A1, true);
                await AssertMoveDeniedAsync(current, issued);
                await AssertMoveDeniedAsync(current, newMove);
                // Both A venues have a real booking with this local ID. A2 has no D2 assignment.
                await AssertAccessDeniedAsync(current, newMove with { Venue = A2, Item = Item3, ExpectedRevision = 1 });
                var wrong = new VerifiedVenueCalendarContext("fixture-a",
                    new(ReadSession, new(A, Id("30000000", 7))));
                await AssertAccessDeniedAsync(wrong, issued);
                await AssertAccessDeniedAsync(Scope(B, ReadSession), Command(Item5, 1, "d2-other-club"));
                Require(await CleanAsync(reader, socket.Run, "migo_d2_reader", ct) == readPid &&
                        await CleanAsync(writer, socket.Run, "migo_d2_writer", ct) == writePid,
                    "После отказов нужны исходные соединения без контекста.");
                await ReadAsync(current, A1, true);
                await ReadAsync(b, A1, true);
                Require(await SnapshotAsync(observe, A, A1, ct) == new Snapshot(Item1, 3, 2, 2, 2) &&
                        await SnapshotAsync(observe, A, A2, ct) == new Snapshot(Item3, 1, 0, 0, 0),
                    "Отказ изменил активную или соседнюю площадку.");
            }

            async Task ReadAsync(VerifiedVenueCalendarContext context, Guid venue, bool allowed)
            {
                var got = await read.ReadObservedAsync(context, venue, Booking, ct);
                // The booking ID repeats across A1, A2 and B. The windows are deliberately distinct.
                var expected = ExpectedRow(context.Session.Scope.TenantId, venue);
                Require(allowed ? got is { Response.Status: ScopedReadStatus.Found, Phase: PostgresReadPhase.FinalMatched }
                                    && got.Response.Row == expected
                                : got is { Response.Status: ScopedReadStatus.Unavailable, Response.Row: null,
                                           Phase: PostgresReadPhase.NoFinalCheck },
                    "Непредвиденный результат/этап joined чтения D2.");
            }

            async Task MoveAsync(VerifiedVenueCalendarContext context, VenueBookingMoveCommand command,
                VenueBookingMovePhase phase)
            {
                var got = await move.MoveObservedAsync(context, command, ct);
                var allowed = phase is VenueBookingMovePhase.Committed or VenueBookingMovePhase.Replayed;
                var expected = new VenueBookingMoveReceipt(command.Booking, command.Item, command.ExpectedRevision + 1);
                Require(got.Phase == phase && (allowed ? got.Result.Status == VenueBookingMoveStatus.Committed
                        && got.Result.Receipt == expected
                    : got.Result is { Receipt: null, Status: VenueBookingMoveStatus.Unavailable }),
                    $"Непредвиденный безопасный этап joined команды: {got.Phase} вместо {phase}.");
            }

            async Task AssertAccessDeniedAsync(VerifiedVenueCalendarContext context, VenueBookingMoveCommand known)
            {
                await ReadAsync(context, known.Venue, false);
                await AssertMoveDeniedAsync(context, known);
            }

            async Task AssertMoveDeniedAsync(VerifiedVenueCalendarContext context, VenueBookingMoveCommand known)
            {
                await MoveAsync(context, known, VenueBookingMovePhase.FirstAccessDenied);
                Require(await move.ReconcileObservedAsync(context, known, ct) is
                        { Result.Receipt: null, Result.Status: VenueBookingMoveStatus.Unavailable, Phase: VenueBookingMovePhase.FirstAccessDenied },
                    "Read-only reconciliation не должно выдавать результат без текущего права.");
            }
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            var reason = error switch
            {
                PostgresException pg => $"SQLSTATE {pg.SqlState}",
                ProofFailure proof => proof.Message,
                _ => error.GetType().Name,
            };
            Console.Error.WriteLine($"Joined session: {stage}: {reason}");
            return 1;
        }
    }

    private static BookingReadRow ExpectedRow(Guid tenant, Guid venue)
    {
        int hour = tenant == A && venue == A1 ? 10 : tenant == A && venue == A2 ? 12
            : tenant == B && venue == A1 ? 14 : throw new ProofFailure("Неизвестная площадка.");
        var start = new DateTimeOffset(2030, 1, 2, hour, 0, 0, TimeSpan.Zero);
        return new(Booking, new(start, start.AddHours(1)), ReadBookingState.Confirmed);
    }

    private static async Task CheckCancellationAsync(NpgsqlDataSource resolver, NpgsqlDataSource writer,
        int pid, VerifiedVenueCalendarContext context, VenueBookingMoveCommand command, CancellationToken ct)
    {
        var ef = new StandEfBookingCas(collectEvidence: true);
        var move = new PostgresVenueBookingMove(resolver, writer, ef, VenueSessionAuthority.Durable);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await move.MoveObservedAsync(context, command, caller.Token, (pending, _) =>
            {
                Require(pending.BackendPid == pid && ef.LastEvidence is { Affected: 1 } evidence &&
                        evidence.Server == pending, "Отмена требует общей незавершённой EF/raw транзакции.");
                caller.Cancel();
                return ValueTask.CompletedTask;
            });
            throw new ProofFailure("Ожидалась отмена вызывающей стороны до COMMIT.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == caller.Token &&
                                                   caller.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Подтверждена отмена вызывающей стороны, а не истечение срока пробы.
        }
    }

    private static async Task CheckBindingAsync(NpgsqlDataSource source, int pid, string run, string role, CancellationToken ct)
    {
        const VenueSessionAuthority durable = VenueSessionAuthority.Durable;
        var a = new StandAccountScope(A, Account);
        var b = new StandAccountScope(B, Account);
        await using (var c = await source.OpenConnectionAsync(ct))
        await using (var attempt = await PostgresAccessAttempt.BeginAsync(c, a, durable, ct))
        {
            var tx = attempt.Transaction;
            Require(c.ProcessID == pid, "Изменился backend до проверки контекста.");
            await tx.SaveAsync("before_scope", ct);
            Require(await attempt.BindAsync(a, ct),
                "Не задан контекст A.");
            Require(!await PostgresVenueAuthority.BindAccessScopeAsync(c, tx, new(B, Id("30000000", 7)), durable, ct) &&
                    !await PostgresVenueAuthority.BindTenantAsync(c, tx, B, ct),
                "Нельзя менять клуб внутри транзакции.");
            await CheckVisibleSessionAsync(c, tx, A, OldSession, ct);

            await tx.SaveAsync("after_scope", ct);
            await using var error = new NpgsqlCommand("SELECT 1 / 0", c, tx);
            try
            {
                await error.ExecuteScalarAsync(ct);
                throw new ProofFailure("Не воспроизведена ошибка SQL после установки контекста.");
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DivisionByZero)
            {
                await tx.RollbackAsync("after_scope", ct);
            }
            Require(!await PostgresVenueAuthority.BindTenantAsync(c, tx, B, ct) &&
                    await attempt.BindAsync(a, ct),
                "После отката к установленному контексту допустим только прежний клуб.");
            await CheckVisibleSessionAsync(c, tx, A, OldSession, ct);

            await tx.RollbackAsync("before_scope", ct);
            await RequireCleanScopeAsync(c, tx, ct);
            Require(!await attempt.BindAsync(b, ct) &&
                    !await attempt.BindAsync(new(A, Id("30000000", 7)), ct),
                "Потеря LOCAL не разрешает менять клуб или пользователя попытки.");
            await RequireCleanScopeAsync(c, tx, ct);
            Require(await attempt.BindAsync(a, ct), "Не восстановлен исходный контекст A.");
            await CheckVisibleSessionAsync(c, tx, A, OldSession, ct);
            await tx.RollbackAsync(ct);
        }
        Require(await CleanAsync(source, run, role, ct) == pid, "Соединение после отката заменено.");
        await using (var c = await source.OpenConnectionAsync(ct))
        await using (var attempt = await PostgresAccessAttempt.BeginAsync(c, b, durable, ct))
        {
            var tx = attempt.Transaction;
            Require(c.ProcessID == pid &&
                    !await PostgresVenueAuthority.BindAccessScopeAsync(c, tx, a, (VenueSessionAuthority)0, ct) &&
                    !await PostgresVenueAuthority.BindAccessScopeAsync(c, tx, new(A, Guid.Empty), durable, ct) &&
                    !await PostgresVenueAuthority.BindTenantAsync(c, tx, Guid.Empty, ct),
                "Некорректный контекст должен отклоняться до привязки.");
            await RequireCleanScopeAsync(c, tx, ct);
            Require(await attempt.BindAsync(b, ct),
                "Новая транзакция на том же backend не получила контекст B.");
            await CheckVisibleSessionAsync(c, tx, B, BSession, ct);
            await tx.CommitAsync(ct);
        }
        Require(await CleanAsync(source, run, role, ct) == pid, "Соединение после COMMIT заменено.");
    }

    private static async Task CheckVisibleSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant,
        Guid session, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT count(*) = 1 AND bool_and(tenant_id = @tenant AND account_id = @account AND session_id = @session)
            FROM migo_session_store.verified_session
            """, c, tx);
        q.Parameters.AddWithValue("tenant", tenant);
        q.Parameters.AddWithValue("account", Account);
        q.Parameters.AddWithValue("session", session);
        Require(await q.ExecuteScalarAsync(ct) is true, "RLS должна показывать ровно свою сессию.");
    }

    private static async Task<int> CleanAsync(NpgsqlDataSource source, string run, string role, CancellationToken ct)
    {
        await using var c = await source.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c, run, role, ct);
        await RequireCleanScopeAsync(c, null, ct);
        return c.ProcessID;
    }

    private static async Task RequireCleanScopeAsync(NpgsqlConnection c, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT NULLIF(current_setting('migo.tenant_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.session_subject_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.d2_session_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.c3_principal_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.c3_venue_id',true),'') IS NULL
               AND NOT EXISTS (SELECT FROM migo_session_store.verified_session)
               AND NOT EXISTS (SELECT FROM migo_c1_read.booking)
               AND NOT has_any_column_privilege('migo_c1_read.session','SELECT')
               AND NOT has_any_column_privilege('migo_c1_read.membership','SELECT')
            """, c, tx);
        Require(await q.ExecuteScalarAsync(ct) is true, "Не подтверждено отсутствие legacy доступа или очистка LOCAL scope.");
    }

    private static async Task<bool> RevokeAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant,
        string kind, Guid id, CancellationToken ct)
    {
        await using (var bound = new NpgsqlCommand("SET LOCAL lock_timeout='2500ms'", c, tx))
            await bound.ExecuteNonQueryAsync(ct);
        Require(await PostgresVenueAuthority.BindTenantAsync(c, tx, tenant, ct), "Нет scope revoker.");
        await using var remove = new NpgsqlCommand("SELECT migo_d2_control.revoke_current(@kind,@account,@id)", c, tx);
        remove.Parameters.AddWithValue("kind", kind);
        remove.Parameters.AddWithValue("account", Account);
        remove.Parameters.AddWithValue("id", id);
        return await remove.ExecuteScalarAsync(ct) is true;
    }

    private static async Task ObserveWaitAsync(NpgsqlConnection observe, int waiter, int blocker, bool advisory,
        Task pending, CancellationToken ct)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watch.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q = new NpgsqlCommand("""
            SELECT @blocker=ANY(pg_catalog.pg_blocking_pids(@waiter))
               AND EXISTS (SELECT FROM pg_catalog.pg_locks WHERE pid=@waiter AND NOT granted
                  AND CASE WHEN @advisory THEN locktype='advisory' AND classid=184161052 AND objsubid=2
                          AND objid::bigint=(pg_catalog.hashtext(@scope)::bigint & 4294967295)
                        ELSE locktype='relation' AND mode='AccessShareLock'
                          AND relation='migo_c1_read.booking'::regclass END)
            """, observe);
        q.Parameters.AddWithValue("waiter", waiter);
        q.Parameters.AddWithValue("blocker", blocker);
        q.Parameters.AddWithValue("advisory", advisory);
        q.Parameters.AddWithValue("scope", A.ToString("D"));
        while (!pending.IsCompleted)
        {
            if (await q.ExecuteScalarAsync(watch.Token) is true)
                return;
            await Task.Delay(12, watch.Token); // Замеряет реальный lock graph, не решает порядок по времени.
        }
        throw new ProofFailure("Нет наблюдаемой PostgreSQL блокировки между ожидаемыми backend.");
    }

    private static async Task WaitUntilExpiredAsync(NpgsqlConnection observe, DateTime expires, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()>=@expiry", observe);
        q.Parameters.AddWithValue("expiry", expires);
        // В callback четыре записи уже проверены по xmin; первый свежий SQL обязан ещё видеть действующий срок.
        Require(await q.ExecuteScalarAsync(ct) is false,
            "Сессия должна быть действующей после наблюдения четырёх записей, до проверки истечения.");
        do
        {
            await Task.Delay(15, ct);
        } while (await q.ExecuteScalarAsync(ct) is not true);
    }

    private static async Task<DateTime> IssueAsync(NpgsqlConnection control, Guid admission, Guid session,
        bool createAdmission, string duration, CancellationToken ct)
    {
        await using var tx = await control.BeginTransactionAsync(ct);
        await SetControlScopeAsync(control, tx, ct);
        if (createAdmission)
        {
            await using var admit = new NpgsqlCommand("""
                INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id)
                VALUES (@tenant,@account,@admission)
                """, control, tx);
            AddAdmission(admit, admission);
            Require(await admit.ExecuteNonQueryAsync(ct) == 1, "Не создана отдельная synthetic инкарнация.");
        }
        await using var q = new NpgsqlCommand("""
            WITH i AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS now)
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            SELECT @tenant,@account,@admission,@session,i.now,i.now+@duration::interval FROM i RETURNING expires_at
            """, control, tx);
        AddAdmission(q, admission);
        q.Parameters.AddWithValue("session", session);
        q.Parameters.AddWithValue("duration", duration);
        if (await q.ExecuteScalarAsync(ct) is not DateTime result)
            throw new ProofFailure("Не получен срок synthetic сессии из PostgreSQL.");
        await tx.CommitAsync(ct);
        return result;
    }

    private static async Task GrantVenueAsync(NpgsqlConnection control, CancellationToken ct)
    {
        await using var tx = await control.BeginTransactionAsync(ct);
        await SetControlScopeAsync(control, tx, ct);
        await using var q = new NpgsqlCommand("""
            INSERT INTO migo_d2_scope.venue_admission VALUES (@tenant,@account,@admission,@venue)
            """, control, tx);
        AddAdmission(q, NewAdmission);
        q.Parameters.AddWithValue("venue", A1);
        Require(await q.ExecuteNonQueryAsync(ct) == 1, "Не подтверждён отдельный grant новой инкарнации.");
        await tx.CommitAsync(ct);
    }

    private static async Task SetControlScopeAsync(NpgsqlConnection control, NpgsqlTransaction tx, CancellationToken ct, Guid? tenant = null)
    {
        await using (var set = new NpgsqlCommand("SET LOCAL ROLE migo_owner", control, tx))
            await set.ExecuteNonQueryAsync(ct);
        Require(await PostgresVenueAuthority.BindTenantAsync(control, tx, tenant ?? A, ct), "Нет fixture scope.");
        await using var gate = new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()", control, tx);
        Require(await gate.ExecuteScalarAsync(ct) is true, "Fixture issuer обязан взять тот же lock.");
    }

    private static async Task<bool> LegacyActiveAsync(NpgsqlConnection control, Guid tenant, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT EXISTS (
              SELECT FROM migo_c1_read.session s JOIN migo_c1_read.membership m USING (tenant_id,account_id)
              WHERE s.tenant_id=@tenant AND s.account_id=@account AND s.session_id=@session
                AND s.revoked_at IS NULL AND m.active AND s.starts_at<=clock_timestamp() AND s.expires_at>clock_timestamp())
            """, control);
        q.Parameters.AddWithValue("tenant", tenant);
        q.Parameters.AddWithValue("account", Account);
        q.Parameters.AddWithValue("session", OldSession);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static async Task<Snapshot> SnapshotAsync(NpgsqlConnection c, Guid tenant, Guid venue, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT b.item_id,b.revision,
              (SELECT count(*) FROM migo_c3_receipt.move_receipt WHERE tenant_id=@tenant AND venue_id=@venue AND booking_id=@booking),
              (SELECT count(*) FROM migo_c7_effect.audit_transition WHERE tenant_id=@tenant AND venue_id=@venue AND booking_id=@booking),
              (SELECT count(*) FROM migo_c7_effect.outbox_event WHERE tenant_id=@tenant AND venue_id=@venue AND booking_id=@booking)
            FROM migo_c1_read.booking b WHERE b.tenant_id=@tenant AND b.venue_id=@venue AND b.id=@booking
            """, c);
        q.Parameters.AddWithValue("tenant", tenant);
        q.Parameters.AddWithValue("venue", venue);
        q.Parameters.AddWithValue("booking", Booking);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            throw new ProofFailure("Не получен независимый снимок точной venue.");
        var snapshot = new Snapshot(r.GetGuid(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4));
        Require(!await r.ReadAsync(ct), "Снимок должен содержать одну карточку.");
        return snapshot;
    }

    private static void AddAdmission(NpgsqlCommand q, Guid admission)
    {
        q.Parameters.AddWithValue("tenant", A);
        q.Parameters.AddWithValue("account", Account);
        q.Parameters.AddWithValue("admission", admission);
    }

    private static Guid Id(string kind, int id) => Guid.Parse($"{kind}-0000-0000-0000-{id:D12}");
    private static VerifiedVenueCalendarContext Scope(Guid tenant, Guid session) =>
        new(tenant == A ? "fixture-a" : "fixture-b", new(session, new(tenant, Account)));
    private static VenueBookingMoveCommand Command(Guid item, long revision, string key) => new(A1, Booking, item, revision, key);
    private sealed record Snapshot(Guid Item, long Revision, long Receipts, long Audits, long Outbox);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }
}

using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class MoveReceiptProof
{
    private sealed record Transition(Guid Tenant, Guid Venue, Guid Booking, long Revision);

    internal static async Task<int> RunEffectsAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var credentials = new string?[4];
        for (var i = 0; i < credentials.Length; i++)
        {
            credentials[i] = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(credentials[i]))
                return 2;
        }

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(16));
            var ct = deadline.Token;
            await using var resolver = PersistentBookingMoveProof.Source(socket, "migo_probe_resolver", credentials[0]!);
            await using var writer = PersistentBookingMoveProof.Source(socket, "migo_c2_writer", credentials[1]!, proveNoReset: true);
            await using var observation = PersistentBookingMoveProof.Source(socket, "migo_bootstrap", credentials[2]!);
            await using var reader = PersistentBookingMoveProof.Source(socket, "migo_c7_reader", credentials[3]!);
            await using var observe = await observation.OpenConnectionAsync(ct);
            await using var read = await reader.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observe, socket.Run, "migo_bootstrap", ct);
            await PersistentBookingMoveProof.IdentityAsync(read, socket.Run, "migo_c7_reader", ct);
            var writePid = await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct);
            Require(new[] { writePid, read.ProcessID, observe.ProcessID }.Distinct().Count() == 3,
                "C7 требует отдельные авторизованные backend для записи и двух наблюдателей.");
            await RequirePermissionDeniedAsync(read, "UPDATE migo_c7_effect.outbox_event SET booking_revision=2", ct);
            await RequirePermissionDeniedAsync(read, "SELECT command_key FROM migo_c3_receipt.move_receipt", ct);
            await RequirePermissionDeniedAsync(read, "SET ROLE migo_c2_writer", ct);

            var a1 = await StateAsync(observe, A, V1, ct);
            var a2 = await StateAsync(observe, A, V2, ct);
            var b1 = await StateAsync(observe, B, V1, ct);
            Require(a1.BookingRevision == 3 && a2.BookingRevision == 1 && b1.BookingRevision == 4 && b1.Receipts == 3 &&
                    b1.Item == B1New, "C7 нужен проверенный источник C5/C6, а не изменённая восстановленная копия.");

            Transition[] expectsA = [new(A, V1, Booking, 2), new(A, V1, Booking, 3)];
            Transition[] expectsB = [
                new(B, V1, Guid.Parse("40000000-0000-0000-0000-000000000006"), 2),
                new(B, V1, Booking, 2), new(B, V1, Booking, 3), new(B, V1, Booking, 4),
            ];
            Transition[] laterB = [.. expectsB, new(B, V1, Booking, 5)];
            await VerifyNegativeEffectSqlAsync(writer, ct);
            await VerifyIndependentAsync(b1, expectsB);
            var effect = new StandEfBookingCas(collectEvidence: true);
            var move = new PostgresVenueBookingMove(resolver, writer, effect, VenueSessionAuthority.LegacyFixture);
            var b = Context("fixture-b", B, Account, 9);
            var revoked = Context("fixture-a", A, Account, 9);
            var known = new VenueBookingMoveCommand(V1, Booking, B1New, 3, "fixture-ef-b");
            var prior = new VenueBookingMoveReceipt(Booking, B1New, 4);
            var command = new VenueBookingMoveCommand(V1, Booking, B1Old, 4, "fixture-c7-b");
            var stale = command with { ExpectedRevision = 3, Key = "fixture-c7-stale" };
            var foreignItem = command with { Item = A1Old, Key = "fixture-c7-fk" };
            var abort = command with { Key = "fixture-force-commit-abort" };

            Expect(await move.ReconcileObservedAsync(b, known, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, prior);
            Expect(await move.MoveObservedAsync(b, known, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Replayed, prior);
            Expect(await move.MoveObservedAsync(revoked, new(V1, Booking, A1New, 3, "fixture-c7-revoked"), ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.FirstAccessDenied);
            Require(effect.Started == 0, "Сверка/replay/отозванная сессия дошли до EF UPDATE.");
            await VerifyIndependentAsync(b1, expectsB);

            Expect(await move.MoveObservedAsync(b, stale, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.ExpectedVersionRejected);
            Expect(await move.MoveObservedAsync(b, foreignItem, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.RelationshipRejected);
            await UnknownAsync(move, b, stale, ct);
            await UnknownAsync(move, b, foreignItem, ct);
            Require(effect.Started == 2, "Не подтверждены ровно две отрицательные попытки EF CAS/FK.");
            await VerifyIndependentAsync(b1, expectsB);

            var (rejected, aborted) = await ObserveNewAsync(abort);
            Expect(rejected, VenueBookingMoveStatus.Indeterminate, VenueBookingMovePhase.CommitConstraintRejected);
            await UnknownAsync(move, b, abort, ct);
            Require(effect.Started == 3 &&
                    await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct) == writePid,
                "Отклонённый COMMIT повторён или lease не очищен.");
            await VerifyIndependentAsync(b1, expectsB);

            // Отдельная сессия истекает после всех четырёх записей, но до финального auth SQL.
            // Никакой writer не меняет уже используемую сессию в обход advisory lock.
            var expiring = Context("fixture-b", B, Account, 10);
            var expiresAt = await CreateExpiringSessionAsync(observe, expiring.Session.SessionId, ct);
            var expire = command with { Key = "fixture-c7-expires" };
            var (lateDeny, expired) = await ObserveNewAsync(expire, expiring, expiresAt);
            Expect(lateDeny, VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.PostWriteAccessDenied);
            await UnknownAsync(move, b, expire, ct);
            Require(expired.Xid != aborted.Xid && expired.BackendPid == aborted.BackendPid &&
                    effect.Started == 4 && await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct) == writePid,
                "Истечение после записей не подтвердило новый XID, отсутствие повторного эффекта и чистый lease.");
            await VerifyIndependentAsync(b1, expectsB);

            // Это новая команда под явным ключом, не автоматическая перепосылка неизвестного исхода.
            var receipt = new VenueBookingMoveReceipt(Booking, B1Old, 5);
            var (applied, succeeded) = await RaceAsync();
            Expect(applied, VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Committed, receipt);
            Require(succeeded.Xid != aborted.Xid && succeeded.Xid != expired.Xid && succeeded.BackendPid == aborted.BackendPid,
                "Новая команда не получила новый XID на том же физическом backend.");
            Expect(await move.ReconcileObservedAsync(b, command, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, receipt);
            Expect(await move.MoveObservedAsync(b, command, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Replayed, receipt);
            Require(effect.Started == 5 &&
                    await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct) == writePid,
                "После единственного COMMIT сверка/replay запустили новую EF запись либо scope не снят.");
            await VerifyIndependentAsync(Applied(b1, B1Old), laterB);

            Console.WriteLine("Persistent receipt 105-05C7: four rows share one PostgreSQL PID/XID; " +
                "pending invisible to independent scoped LOGIN, server rejected COMMIT rolls back all, " +
                "actual session expiry after all four writes yields PostWriteAccessDenied and full rollback, " +
                "one fresh COMMIT, three concurrent writers waited; exact replay, intent conflict and stale revision verified, " +
                "no extra effects, RLS and durable dedup verified.");
            return 0;

            async Task VerifyIndependentAsync(Snapshot expect, Transition[] transitions)
            {
                Require(await StateAsync(observe, A, V1, ct) == a1 && await StateAsync(observe, A, V2, ct) == a2 &&
                        await StateAsync(observe, B, V1, ct) == expect,
                    "Независимый снимок C7 показал незапланированную связь/ревизию/квитанцию.");
                await RequireReaderScopeAsync(read, null, V1, [], ct);
                await RequireReaderScopeAsync(read, A, V1, expectsA, ct);
                await RequireReaderScopeAsync(read, A, V2, [], ct);
                await RequireReaderScopeAsync(read, B, V1, transitions, ct);
            }

            async Task<(ObservedVenueBookingMove, VenueBookingPendingAttempt)> RaceAsync()
            {
                // Один пул на участника. Иначе MaxPoolSize=1 сериализует запросы ещё до PostgreSQL.
                await using var replayPool = NewPool();
                await using var conflictPool = NewPool();
                await using var stalePool = NewPool();
                var replay = await PrepareAsync(replayPool);
                var conflict = await PrepareAsync(conflictPool);
                var rival = await PrepareAsync(stalePool);
                int[] pids = [replay.Pid, conflict.Pid, rival.Pid];
                Require(pids.Distinct().Count() == 3 && !pids.Contains(writePid),
                    "Для четырёх команд нужны разные физические соединения.");
                var otherSession = Context("fixture-b", B, Account, 7);
                var changed = command with { Item = Item(6) };
                var competing = changed with { Key = "fixture-c7-competing" };
                // CAS с устаревшей версией не дойдёт до проверки FK. Подтверждаем цель независимо.
                await using (var target = new NpgsqlCommand("""
                    SELECT EXISTS (SELECT FROM migo_c1_read.booking_item
                                   WHERE tenant_id=@tenant AND venue_id=@venue AND id=@item)
                    """, observe))
                {
                    target.Parameters.AddWithValue("tenant", B);
                    target.Parameters.AddWithValue("venue", V1);
                    target.Parameters.AddWithValue("item", changed.Item);
                    Require(changed.Item != b1.Item && changed.Item != command.Item &&
                            await target.ExecuteScalarAsync(ct) is true,
                        "Для конкурирующего переноса нужна другая допустимая цель в B1.");
                }
                Task<ObservedVenueBookingMove>[] waiting = [];
                ObservedVenueBookingMove[] results;
                (ObservedVenueBookingMove Applied, VenueBookingPendingAttempt Pending) winner;
                try
                {
                    winner = await ObserveNewAsync(command, whilePending: async gateCt =>
                    {
                        // У ожидающих команд свой срок. Они должны пережить выход из callback победителя.
                        waiting = [
                            replay.Api.MoveObservedAsync(otherSession, command, ct).AsTask(),
                            conflict.Api.MoveObservedAsync(b, changed, ct).AsTask(),
                            rival.Api.MoveObservedAsync(b, competing, ct).AsTask(),
                        ];
                        await RequireMoveWaitersAsync(observe, writePid, pids, waiting, gateCt);
                    });
                }
                finally
                {
                    // Владелец первым освобождает блокировку при COMMIT или откате. Закрываем пулы после всех запросов.
                    results = await Task.WhenAll(waiting);
                }

                Require(results.Length == 3, "Не запущены все три конкурирующие команды.");
                Expect(results[0], VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Replayed, receipt);
                Expect(results[1], VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.IntentConflict);
                Expect(results[2], VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.ExpectedVersionRejected);
                Require(replay.Ef.Started == 0 && conflict.Ef.Started == 0 && rival.Ef.Started == 1 &&
                        rival.Ef.LastEvidence is { Affected: 0 } lost && lost.Server.BackendPid == rival.Pid &&
                        lost.Server.Xid != winner.Pending.Xid,
                    "Повтор и конфликт ключа не должны писать, а отдельный устаревший CAS должен затронуть ноль строк.");
                Require(await PersistentBookingMoveProof.CleanWriterAsync(replayPool, socket.Run, ct) == replay.Pid &&
                        await PersistentBookingMoveProof.CleanWriterAsync(conflictPool, socket.Run, ct) == conflict.Pid &&
                        await PersistentBookingMoveProof.CleanWriterAsync(stalePool, socket.Run, ct) == rival.Pid,
                    "После конкурентных команд нужны те же три соединения с пустым контекстом.");
                await UnknownAsync(rival.Api, b, competing, ct);
                return winner;

                NpgsqlDataSource NewPool() =>
                    PersistentBookingMoveProof.Source(socket, "migo_c2_writer", credentials[1]!, proveNoReset: true);

                async Task<(PostgresVenueBookingMove Api, StandEfBookingCas Ef, int Pid)> PrepareAsync(NpgsqlDataSource pool)
                {
                    var cas = new StandEfBookingCas(collectEvidence: true);
                    return (new(resolver, pool, cas, VenueSessionAuthority.LegacyFixture), cas,
                        await PersistentBookingMoveProof.CleanWriterAsync(pool, socket.Run, ct));
                }
            }

            async Task<(ObservedVenueBookingMove, VenueBookingPendingAttempt)> ObserveNewAsync(
                VenueBookingMoveCommand intent, VerifiedVenueCalendarContext? context = null, DateTime? expires = null,
                Func<CancellationToken, Task>? whilePending = null)
            {
                VenueBookingPendingAttempt? observed = null;
                var result = await move.MoveObservedAsync(context ?? b, intent, ct, async (pending, gateCt) =>
                {
                    Require(observed is null && pending.BackendPid == writePid &&
                            effect.LastEvidence is { Affected: 1 } ef && pending == ef.Server,
                        "EF CAS, receipt, audit и outbox не подтверждены в одном XID.");
                    observed = pending;
                    if (whilePending is not null)
                        await whilePending(gateCt);
                    await VerifyIndependentAsync(b1, expectsB);
                    if (expires is { } cutoff)
                        await ObserveActualExpiryAsync(observe, cutoff, gateCt);
                }, beforeFinalAuthority: expires is not null);
                Require(observed is not null, "Нет предкоммитного наблюдения четырёх строк.");
                return (result, observed!.Value);
            }
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Persistent receipt: неожиданный SQLSTATE {error.SqlState}.");
            return 1;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                                      TimeoutException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Persistent receipt: {(error is ProofFailure failure ? failure.Message : error.GetType().Name)}.");
            return 1;
        }
    }

    private static async Task RequireMoveWaitersAsync(NpgsqlConnection observer, int holder, int[] pids,
        Task[] commands, CancellationToken ct)
    {
        // Проверяем всех ожидающих в одном снимке, независимо от порядка их входа в очередь.
        await using var q = new NpgsqlCommand("""
            SELECT count(DISTINCT pid) = cardinality(@pids)
            FROM pg_catalog.pg_locks
            WHERE pid = ANY(@pids) AND NOT granted AND locktype='advisory' AND mode='ExclusiveLock'
              AND classid=184161052 AND objsubid=2
              AND objid::bigint=(pg_catalog.hashtext(@tenant)::bigint & 4294967295)
              AND @holder=ANY(pg_catalog.pg_blocking_pids(pid))
            """, observer);
        q.Parameters.AddWithValue("pids", pids);
        q.Parameters.AddWithValue("tenant", B.ToString("D"));
        q.Parameters.AddWithValue("holder", holder);
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watch.CancelAfter(TimeSpan.FromSeconds(2));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(16));
        try
        {
            while (!commands.Any(task => task.IsCompleted))
            {
                if (await q.ExecuteScalarAsync(watch.Token) is true)
                    return;
                await timer.WaitForNextTickAsync(watch.Token);
            }
        }
        catch (OperationCanceledException) when (watch.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ProofFailure("Не подтверждено одновременное ожидание трёх команд на блокировке клуба B.");
        }
        throw new ProofFailure("Команда завершилась до подтверждения ожидания в PostgreSQL.");
    }

    private static async Task<DateTime> CreateExpiringSessionAsync(NpgsqlConnection observe, Guid session, CancellationToken ct)
    {
        await using var insert = new NpgsqlCommand("""
            WITH time_at_setup AS MATERIALIZED (SELECT clock_timestamp() AS now)
            INSERT INTO migo_c1_read.session (tenant_id,account_id,session_id,starts_at,expires_at)
            SELECT @tenant,@account,@session,now-interval '1 minute',now+interval '2 seconds'
            FROM time_at_setup
            RETURNING expires_at
            """, observe);
        insert.Parameters.AddWithValue("tenant", B);
        insert.Parameters.AddWithValue("account", Account);
        insert.Parameters.AddWithValue("session", session);
        return await insert.ExecuteScalarAsync(ct) is DateTime expiry
            ? expiry : throw new ProofFailure("Не установлено время истечения отдельной сессии C7.");
    }

    private static async Task ObserveActualExpiryAsync(NpgsqlConnection observe, DateTime cutoff, CancellationToken ct)
    {
        await using var expired = new NpgsqlCommand("SELECT clock_timestamp() >= @cutoff", observe);
        expired.Parameters.AddWithValue("cutoff", cutoff);
        Require(await expired.ExecuteScalarAsync(ct) is false, "C7 не наблюдал четыре записи до истечения сессии.");
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(15));
        // Барьер открывает только факт на PostgreSQL clock; интервал опроса ничего не доказывает.
        do
        {
            await poll.WaitForNextTickAsync(ct);
        } while (await expired.ExecuteScalarAsync(ct) is not true);
    }

    private static async Task RequireReaderScopeAsync(NpgsqlConnection read, Guid? tenant, Guid venue,
        Transition[] expected, CancellationToken ct)
    {
        await using var tx = await read.BeginTransactionAsync(ct);
        await using (var mode = new NpgsqlCommand("SET TRANSACTION READ ONLY", read, tx))
            await mode.ExecuteNonQueryAsync(ct);
        if (tenant is { } scope)
            await BindEffectsScopeAsync(read, tx, scope, venue, ct);
        // Нет прикладного WHERE tenant/venue: проверяем сам RLS и строго обе независимые таблицы.
        await using var sql = new NpgsqlCommand("""
            SELECT false AS queued,tenant_id,venue_id,booking_id,booking_revision,event_kind,event_version
              FROM migo_c7_effect.audit_transition
            UNION ALL
            SELECT true,tenant_id,venue_id,booking_id,booking_revision,event_kind,event_version
              FROM migo_c7_effect.outbox_event
            ORDER BY queued,booking_id,booking_revision
            """, read, tx);
        await using (var rows = await sql.ExecuteReaderAsync(ct))
        {
            foreach (var queued in new[] { false, true })
                foreach (var key in expected)
                    Require(await rows.ReadAsync(ct) && rows.GetBoolean(0) == queued &&
                            new Transition(rows.GetGuid(1), rows.GetGuid(2), rows.GetGuid(3), rows.GetInt64(4)) == key &&
                            rows.GetString(5) == "booking.item_moved" && rows.GetInt16(6) == 1,
                        "Ограниченный reader получил не ожидаемые scope, формат или последовательность audit/outbox.");
            Require(!await rows.ReadAsync(ct), "Reader увидел лишний переход или чужую область.");
        }
        await tx.CommitAsync(ct);
    }

    private static async Task BindEffectsScopeAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        Guid tenant, Guid venue, CancellationToken ct)
    {
        Require(await PostgresVenueAuthority.BindTenantAsync(c, tx, tenant, ct), "Контекст tenant C7 не установлен.");
        await using var scope = new NpgsqlCommand("SELECT set_config('migo.c3_venue_id',@venue,true)", c, tx);
        scope.Parameters.AddWithValue("venue", venue.ToString("D"));
        await scope.ExecuteNonQueryAsync(ct);
    }

    private static async Task VerifyNegativeEffectSqlAsync(NpgsqlDataSource writer, CancellationToken ct)
    {
        await using var c = await writer.OpenConnectionAsync(ct);
        const string audit = """
            INSERT INTO migo_c7_effect.audit_transition(tenant_id,venue_id,booking_id,booking_revision)
            VALUES (@tenant,@venue,@booking,@revision)
            """;
        const string outbox = """
            INSERT INTO migo_c7_effect.outbox_event(tenant_id,venue_id,booking_id,booking_revision)
            VALUES (@tenant,@venue,@booking,@revision)
            """;
        const string explicitKind = """
            INSERT INTO migo_c7_effect.audit_transition(tenant_id,venue_id,booking_id,booking_revision,event_kind)
            VALUES (@tenant,@venue,@booking,@revision,'booking.item_moved')
            """;
        await RejectAsync(B, V1, B, V1, 5, explicitKind, "42501"); // даже допустимый вид задаёт только БД
        await RejectAsync(null, V1, B, V1, 5, audit, "42501");
        await RejectAsync(A, V1, A, V2, 2, audit, "42501");
        await RejectAsync(A, V1, B, V1, 5, outbox, "42501");
        await RejectAsync(B, V1, B, V1, 4, audit, "23505"); // уже есть точный переход
        await RejectAsync(B, V1, B, V1, 5, outbox, "23503"); // audit для этой ревизии ещё нет

        async Task RejectAsync(Guid? tenant, Guid venue, Guid targetTenant, Guid targetVenue, long revision,
            string statement, string expectedState)
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            if (tenant is { } scope)
                await BindEffectsScopeAsync(c, tx, scope, venue, ct);
            await using var sql = new NpgsqlCommand(statement, c, tx);
            sql.Parameters.AddWithValue("tenant", targetTenant);
            sql.Parameters.AddWithValue("venue", targetVenue);
            sql.Parameters.AddWithValue("booking", Booking);
            sql.Parameters.AddWithValue("revision", revision);
            try
            {
                await sql.ExecuteNonQueryAsync(ct);
            }
            catch (PostgresException error) when (error.SqlState == expectedState)
            {
                await tx.RollbackAsync(ct);
                return;
            }
            throw new ProofFailure($"C7 не подтвердил отказ {expectedState} под ограниченной ролью.");
        }
    }
}

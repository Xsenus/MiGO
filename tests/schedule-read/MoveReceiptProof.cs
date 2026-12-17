using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class MoveReceiptProof
{
    private static readonly Guid A = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid V1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid V2 = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Account = Guid.Parse("30000000-0000-0000-0000-000000000007");
    private static readonly Guid Other = Guid.Parse("30000000-0000-0000-0000-000000000008");
    private static readonly Guid Booking = Guid.Parse("40000000-0000-0000-0000-000000000007");
    private static readonly Guid A1Old = Item(1);
    private static readonly Guid A1New = Item(2);
    private static readonly Guid A2Item = Item(3);
    private static readonly Guid B1Old = Item(4);
    private static readonly Guid B1New = Item(5);
    private const string Key = "MiGO_fixture_Move";

    internal static async Task<int> RunAsync(string path, bool reopened, bool proveAbort = false, bool proveEf = false)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var secrets = new string?[reopened ? 4 : 3];
        for (var i = 0; i < secrets.Length; i++)
        {
            secrets[i] = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(secrets[i]))
                return 2;
        }

        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var ct = deadline.Token;
            await using var resolver = PersistentBookingMoveProof.Source(socket, "migo_probe_resolver", secrets[0]!);
            await using var writer = PersistentBookingMoveProof.Source(socket, "migo_c2_writer", secrets[1]!, proveNoReset: true);
            await using var admin = PersistentBookingMoveProof.Source(socket, "migo_bootstrap", secrets[2]!, maxPool: 2);
            await using var observe = await admin.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observe, socket.Run, "migo_bootstrap", ct);
            var writerPid = await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct);
            Require(writerPid != observe.ProcessID, "Нужен независимый наблюдатель состояния.");
            var effects = new StandEfBookingCas(collectEvidence: proveEf);
            var api = new PostgresVenueBookingMove(resolver, writer, effects, VenueSessionAuthority.LegacyFixture);
            var a = Context("fixture-a", A, Account, 7);
            var aNext = Context("fixture-a", A, Account, 9);
            var b = Context("fixture-b", B, Account, 7);
            var fromAnotherAccount = Context("fixture-a", A, Other, 8);
            var intent = new VenueBookingMoveCommand(V1, Booking, A1New, 1, Key);
            var aReceipt = new VenueBookingMoveReceipt(Booking, A1New, 2);
            var a1 = await StateAsync(observe, A, V1, ct);
            var a2 = await StateAsync(observe, A, V2, ct);
            var b1 = await StateAsync(observe, B, V1, ct);

            if (proveEf)
            {
                await RunEfWriteAsync(api, effects, writer, observe, socket.Run, writerPid, a1, a2, b1, ct);
                return 0;
            }

            if (proveAbort)
            {
                await RunRequestAbortAsync(api, writer, observe, socket.Run, writerPid, a1, a2, b1, ct);
                return 0;
            }

            if (!reopened)
            {
                Require(a1.Item == A1Old && a1.BookingRevision == 1 && a1.Receipts == 0, "Начальный снимок C3 неверен.");
                var committed = await api.MoveObservedAsync(a, intent, ct);
                Expect(committed, VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Committed, aReceipt);
                Require(await StateAsync(observe, A, V1, ct) == Applied(a1, A1New) &&
                        await StateAsync(observe, A, V2, ct) == a2 && await StateAsync(observe, B, V1, ct) == b1,
                    "Первый COMMIT не сохранил одну связь, одну ревизию и одну квитанцию.");
                // Ответ не передаётся следующим вызовам: процесс завершается, C3 replay начинается только в новом процессе.
                Console.WriteLine("Persistent receipt 105-05C3: actual COMMIT; acknowledgement discarded by synthetic driver.");
                return 0;
            }

            Require(a1.Item == A1New && a1.BookingRevision == 2 && a1.Receipts == 1 &&
                    a2.Item == A2Item && a2.Receipts == 0 && b1.Item == B1Old && b1.Receipts == 0,
                "После завершения первого процесса нет нужного committed снимка.");
            // Самое первое обращение к хранимому ключу здесь — read-only сверка, а не повтор команды.
            Expect(await api.ReconcileObservedAsync(aNext, intent, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, aReceipt);
            Require(await StateAsync(observe, A, V1, ct) == a1 && await StateAsync(observe, A, V2, ct) == a2 &&
                    await StateAsync(observe, B, V1, ct) == b1,
                "Read-only сверка изменила связи, ревизии или число квитанций до replay.");
            await RequireUnavailableStorageAsync(api, aNext, intent, admin, observe, writerPid, socket.Run, ct);
            Require(await StateAsync(observe, A, V1, ct) == a1, "Неуспешная сверка изменила сохранённый результат.");
            Expect(await api.MoveObservedAsync(aNext, intent, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Replayed, aReceipt);
            Require(await StateAsync(observe, A, V1, ct) == a1, "Совпавшая квитанция вызвала второй UPDATE.");

            await UnknownAsync(api, fromAnotherAccount, intent, ct);
            await UnknownAsync(api, b, intent, ct);
            await UnknownAsync(api, aNext, intent with { Key = Key.ToLowerInvariant() }, ct);
            var atAnotherVenue = intent with { Venue = V2, Item = A2Item };
            await UnknownAsync(api, aNext, atAnotherVenue, ct);
            Expect(await api.MoveObservedAsync(aNext, atAnotherVenue, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.IntentConflict);
            var changed = intent with { Item = A1Old };
            Expect(await api.ReconcileObservedAsync(aNext, changed, ct),
                VenueBookingMoveStatus.Indeterminate, VenueBookingMovePhase.IntentConflict);
            Expect(await api.MoveObservedAsync(aNext, changed, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.IntentConflict);

            var stale = intent with { Item = A1Old, Key = "fixture-stale-cas" };
            Expect(await api.MoveObservedAsync(aNext, stale, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.ExpectedVersionRejected);
            await UnknownAsync(api, aNext, stale, ct);
            var badLink = intent with { Item = B1New, ExpectedRevision = 2, Key = "fixture-bad-link" };
            Expect(await api.MoveObservedAsync(aNext, badLink, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.RelationshipRejected);
            await UnknownAsync(api, aNext, badLink, ct);
            var abort = intent with { Item = A1Old, ExpectedRevision = 2, Key = "fixture-force-commit-abort" };
            Expect(await api.MoveObservedAsync(aNext, abort, ct),
                VenueBookingMoveStatus.Indeterminate, VenueBookingMovePhase.CommitConstraintRejected);
            await UnknownAsync(api, aNext, abort, ct);
            Require(await StateAsync(observe, A, V1, ct) == a1 && await StateAsync(observe, A, V2, ct) == a2 &&
                    await StateAsync(observe, B, V1, ct) == b1,
                "CAS, конфликт, ошибка FK или отклонённый сервером COMMIT оставили частичное состояние.");

            var otherTenant = intent with { Item = B1New };
            var bReceipt = new VenueBookingMoveReceipt(Booking, B1New, 2);
            Expect(await api.MoveObservedAsync(b, otherTenant, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Committed, bReceipt);
            Expect(await api.MoveObservedAsync(b, otherTenant, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Replayed, bReceipt);

            await using var revokeSource = PersistentBookingMoveProof.Source(socket, "migo_c2_revoker_a", secrets[3]!);
            await using var revoke = await revokeSource.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(revoke, socket.Run, "migo_c2_revoker_a", ct);
            await using (var tx = await revoke.BeginTransactionAsync(ct))
            {
                Require(await PersistentBookingMoveProof.RevokeAsync(revoke, tx, A, ct, account: Account),
                    "Нет ожидаемого коммита отзыва уже известной квитанции.");
                await tx.CommitAsync(ct);
            }

            Expect(await api.ReconcileObservedAsync(aNext, intent, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.FirstAccessDenied);
            Expect(await api.MoveObservedAsync(aNext, intent, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.FirstAccessDenied);
            Expect(await api.ReconcileObservedAsync(b, otherTenant, ct),
                VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, bReceipt);
            Require(await StateAsync(observe, A, V1, ct) == a1 && await StateAsync(observe, A, V2, ct) == a2 &&
                    await StateAsync(observe, B, V1, ct) == Applied(b1, B1New) &&
                    await PersistentBookingMoveProof.CleanWriterAsync(writer, socket.Run, ct) == writerPid,
                "Второй процесс не подтвердил точный снимок и чистое возвращение соединения.");

            Console.WriteLine("Persistent receipt 105-05C3: second process read-only reconciliation, exact replay without UPDATE, " +
                "scope and auth isolation, real read lock timeout remains unknown, CAS/FK/deferred COMMIT rollback.");
            return 0;
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Persistent receipt: неожиданный SQLSTATE {error.SqlState}.");
            return 1;
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or
                                      OperationCanceledException or TimeoutException or System.Net.Sockets.SocketException or IOException or
                                      HttpRequestException)
        {
            Console.Error.WriteLine($"Persistent receipt: {(error is ProofFailure failure ? failure.Message : error.GetType().Name)}.");
            return 1;
        }
    }

    private static async Task RequireUnavailableStorageAsync(PostgresVenueBookingMove api,
        VerifiedVenueCalendarContext context, VenueBookingMoveCommand intent, NpgsqlDataSource admin,
        NpgsqlConnection observer, int readerPid, string run, CancellationToken ct)
    {
        await using var blocker = await admin.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(blocker, run, "migo_bootstrap", ct);
        Require(blocker.ProcessID != observer.ProcessID && blocker.ProcessID != readerPid,
            "Сбой сверки требует отдельного блокирующего backend.");
        await using var tx = await blocker.BeginTransactionAsync(ct);
        await using (var hold = new NpgsqlCommand(
            "LOCK TABLE migo_c3_receipt.move_receipt IN ACCESS EXCLUSIVE MODE", blocker, tx))
            await hold.ExecuteNonQueryAsync(ct);

        // Только read-only lookup уже известного результата. Нет команды Move, повтора или сетевого обрыва.
        var waiting = api.ReconcileObservedAsync(context, intent, ct).AsTask();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(15));
        await using var query = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM pg_stat_activity WHERE pid=@reader AND @blocker=ANY(pg_blocking_pids(pid))
                                                           AND query LIKE '/* migo-c3-receipt */%')
            """, observer);
        query.Parameters.AddWithValue("reader", readerPid);
        query.Parameters.AddWithValue("blocker", blocker.ProcessID);
        while (await query.ExecuteScalarAsync(limit.Token) is not true)
        {
            Require(!waiting.IsCompleted, "Не наблюдалось ожидаемое SQL-ожидание именно при сверке.");
            await poll.WaitForNextTickAsync(limit.Token);
        }
        Expect(await waiting, VenueBookingMoveStatus.Indeterminate, VenueBookingMovePhase.StorageFailure);
        await tx.RollbackAsync(ct);
    }

    private sealed record Snapshot(Guid Item, long BookingRevision, long VenueRevision, int Receipts);
    private static Snapshot Applied(Snapshot before, Guid item) => before with
    {
        Item = item, BookingRevision = before.BookingRevision + 1, VenueRevision = before.VenueRevision + 1,
        Receipts = before.Receipts + 1,
    };

    private static async Task<Snapshot> StateAsync(NpgsqlConnection observe, Guid tenant, Guid venue, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT b.item_id,b.revision,v.data_revision,
                   (SELECT count(*)::int FROM migo_c3_receipt.move_receipt r
                    WHERE r.tenant_id=b.tenant_id AND r.venue_id=b.venue_id AND r.booking_id=b.id)
            FROM migo_c1_read.booking b JOIN migo_c1_read.venue_calendar_projection v
                 ON (v.tenant_id,v.venue_id)=(b.tenant_id,b.venue_id)
            WHERE b.tenant_id=@tenant AND b.venue_id=@venue AND b.id=@booking
            """, observe);
        q.Parameters.AddWithValue("tenant", tenant);
        q.Parameters.AddWithValue("venue", venue);
        q.Parameters.AddWithValue("booking", Booking);
        await using var row = await q.ExecuteReaderAsync(ct);
        Require(await row.ReadAsync(ct), "Не найден проверяемый полный снимок.");
        var result = new Snapshot(row.GetGuid(0), row.GetInt64(1), row.GetInt64(2), row.GetInt32(3));
        Require(!await row.ReadAsync(ct), "Повтор ID в одной области.");
        return result;
    }

    private static async Task UnknownAsync(PostgresVenueBookingMove api, VerifiedVenueCalendarContext context,
        VenueBookingMoveCommand command, CancellationToken ct) =>
        Expect(await api.ReconcileObservedAsync(context, command, ct),
            VenueBookingMoveStatus.Indeterminate, VenueBookingMovePhase.NoReceipt);

    private static void Expect(ObservedVenueBookingMove result, VenueBookingMoveStatus status,
        VenueBookingMovePhase phase, VenueBookingMoveReceipt? receipt = null) =>
        Require(result.Result == new VenueBookingMoveResult(status, receipt) && result.Phase == phase,
            $"Не подтверждён безопасный исход {phase}; не раскрываем ключ, параметры или данные.");

    private static VerifiedVenueCalendarContext Context(string route, Guid tenant, Guid account, int session) =>
        new(route, new(Guid.Parse($"50000000-0000-0000-0000-{session:D12}"), new(tenant, account)));
    private static Guid Item(int n) => Guid.Parse($"60000000-0000-0000-0000-{n:D12}");
    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new ProofFailure(message);
    }
}

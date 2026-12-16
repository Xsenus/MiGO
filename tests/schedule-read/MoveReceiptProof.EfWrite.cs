using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class MoveReceiptProof
{
    private static async Task RunEfWriteAsync(PostgresVenueBookingMove api, StandEfBookingCas effects,
        NpgsqlDataSource writer, NpgsqlConnection observe, string run, int writerPid,
        Snapshot a1, Snapshot a2, Snapshot b1, CancellationToken ct)
    {
        Require(a1 is { BookingRevision: 2, Receipts: 1 } && a1.Item == A1New &&
                a2 is { BookingRevision: 1, Receipts: 0 } && a2.Item == A2Item &&
                b1 is { BookingRevision: 3, Receipts: 2 } && b1.Item == B1Old,
            "C5 нужен проверенный исходный снимок C3/C4.");
        Require(observe.ProcessID != writerPid, "Нужен независимый backend для снимков.");
        var a = Context("fixture-a", A, Other, 8);
        var b = Context("fixture-b", B, Account, 9);
        var applyA = new VenueBookingMoveCommand(V1, Booking, A1Old, 2, "fixture-ef-a");
        var applyB = new VenueBookingMoveCommand(V1, Booking, B1New, 3, "fixture-ef-b");
        var receiptA = new VenueBookingMoveReceipt(Booking, A1Old, 3);
        var receiptB = new VenueBookingMoveReceipt(Booking, B1New, 4);
        var contextIds = new HashSet<Guid>();
        var xids = new HashSet<string>(StringComparer.Ordinal);

        async Task RequireStatesAsync(Snapshot expectedA, Snapshot expectedB)
        {
            Require(await StateAsync(observe, A, V1, ct) == expectedA &&
                    await StateAsync(observe, A, V2, ct) == a2 &&
                    await StateAsync(observe, B, V1, ct) == expectedB,
                "Независимый SQL-снимок A1/A2/B не подтвердил связи, ревизии и квитанции.");
        }

        void RequireEf(int affected, VenueBookingPendingAttempt? raw = null)
        {
            var ef = effects.LastEvidence;
            Require(ef is not null && ef.Affected == affected && ef.Server.BackendPid == writerPid &&
                    contextIds.Add(ef.Context) && xids.Add(ef.Server.Xid) &&
                    (raw is null || raw == ef.Server),
                "Нет уникального EF DbContext/XID и того же настоящего PID/XID у raw SQL.");
        }

        async Task<ObservedVenueBookingMove> CheckAttemptAsync(VerifiedVenueCalendarContext context,
            VenueBookingMoveCommand command, Snapshot expectedA, Snapshot expectedB)
        {
            var sawPending = false;
            var start = effects.Started;
            var result = await api.MoveObservedAsync(context, command, ct, async (raw, _) =>
            {
                Require(!sawPending, "Один вход в предкоммитную проверку на попытку.");
                sawPending = true;
                // Оба xmin наблюдаются в raw SQL именно внутри того XID, который подтвердил EF.
                RequireEf(affected: 1, raw);
                await RequireStatesAsync(expectedA, expectedB);
            });
            Require(sawPending && effects.Started == start + 1,
                "Не было ровно одного завершённого EF DML и заявки перед фактическим COMMIT.");
            return result;
        }

        // Если ошибочный route дойдёт до writer, единственный lease занят: это не может выдать ожидаемый ранний NoAccess.
        await using (var held = await writer.OpenConnectionAsync(ct))
            Expect(await api.MoveObservedAsync(a with { RegisteredPublicId = "fixture-b" }, applyA, ct),
                VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.NoAccess);
        var wrongVenue = applyA with { Venue = V2, Item = A2Item, Key = "fixture-ef-venue-denied" };
        Expect(await api.MoveObservedAsync(a, wrongVenue, ct),
            VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.FirstAccessDenied);
        Require(effects.Started == 0, "Отказ маршрута или площадки дошёл до EF DML.");
        await RequireStatesAsync(a1, b1);

        Expect(await CheckAttemptAsync(a, applyA, a1, b1),
            VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Committed, receiptA);
        var savedA = Applied(a1, A1Old);
        Expect(await api.MoveObservedAsync(a, applyA, ct),
            VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Replayed, receiptA);
        Require(effects.Started == 1, "Совпавшая квитанция повторила EF UPDATE или его попытку.");
        await RequireStatesAsync(savedA, b1);

        // CAS и уже вставленная raw квитанция реально видны своему XID, но constraint срабатывает при COMMIT.
        var rejected = applyB with { Key = "fixture-force-commit-abort" };
        Expect(await CheckAttemptAsync(b, rejected, savedA, b1),
            VenueBookingMoveStatus.Indeterminate, VenueBookingMovePhase.CommitConstraintRejected);
        await UnknownAsync(api, b, rejected, ct);
        Require(effects.Started == 2 && await PersistentBookingMoveProof.CleanWriterAsync(writer, run, ct) == writerPid,
            "Сверка после отклонённого COMMIT повторила запись или lease не очищен.");
        await RequireStatesAsync(savedA, b1);

        // У A1 версия устарела, но у одноимённой записи A2 такая версия ещё есть. Без venue-предиката
        // CAS затронул бы её, несмотря на верный tenant GUC; требуем именно ноль затронутых строк.
        var stale = applyA with { Key = "fixture-ef-stale", ExpectedRevision = a2.BookingRevision, Item = A2Item };
        Expect(await api.MoveObservedAsync(a, stale, ct),
            VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.ExpectedVersionRejected);
        RequireEf(affected: 0);
        var foreignItem = applyB with { Key = "fixture-ef-foreign-link", Item = A1Old };
        Expect(await api.MoveObservedAsync(b, foreignItem, ct),
            VenueBookingMoveStatus.Unavailable, VenueBookingMovePhase.RelationshipRejected);
        await UnknownAsync(api, a, stale, ct);
        await UnknownAsync(api, b, foreignItem, ct);
        Require(effects.Started == 4, "Stale CAS и FK должны по одному разу запустить EF, а сверка — ни разу.");
        await RequireStatesAsync(savedA, b1);

        // Новый явный ключ; отсутствие квитанции отклонённой команды ничего не разрешает перепослать автоматически.
        Expect(await CheckAttemptAsync(b, applyB, savedA, b1),
            VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Committed, receiptB);
        Expect(await api.ReconcileObservedAsync(b, applyB, ct),
            VenueBookingMoveStatus.Committed, VenueBookingMovePhase.Reconciled, receiptB);
        Require(effects.Started == 5 && await PersistentBookingMoveProof.CleanWriterAsync(writer, run, ct) == writerPid,
            "Явная отдельная запись B не сохранила тот же чистый физический lease.");
        await RequireStatesAsync(savedA, Applied(b1, B1New));
        Console.WriteLine("Persistent receipt 105-05C5: one EF CAS and raw receipt on same PostgreSQL PID/XID; " +
            "fixed borrowed connection/transaction, fresh tracker-free contexts, route/venue deny, rollback after EF/claim, exact A1/A2/B.");
    }
}

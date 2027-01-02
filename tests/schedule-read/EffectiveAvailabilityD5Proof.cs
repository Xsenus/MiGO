using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static class EffectiveAvailabilityD5Proof
{
    private static readonly Guid A = Id('1', 1), B = Id('1', 2), Venue1 = Id('2', 1), Venue2 = Id('2', 2);
    private static readonly Guid Account = Id('3', 6), Resource1 = Id('3', 1), Resource2 = Id('3', 2),
        Coach = Id('3', 3), BOnly = Id('3', 4), Original = Id('7', 6), ASession = Id('5', 6), BSession = Id('5', 16);

    internal static async Task<int> RunAsync(string path)
    {
        var socket = StandSocket.Find(path);
        if (socket is null || !Console.IsInputRedirected)
            return 2;
        var passwords = new string[3];
        for (var i=0; i<passwords.Length; i++)
        {
            var credential = await Console.In.ReadLineAsync();
            if (!StandSocket.IsPassword(credential))
                return 2;
            passwords[i]=credential!;
        }
        var stage="PG18 scope и каталог IANA";
        try
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct=limit.Token;
            await using var resolver=PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",passwords[0]);
            await using var writer=PersistentBookingMoveProof.Source(socket,"migo_d4_writer",passwords[1],proveNoReset:true);
            await using var admin=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",passwords[2],maxPool:2);
            await using var observe=await admin.OpenConnectionAsync(ct);
            await using var publisher=await admin.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observe,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(publisher,socket.Run,"migo_bootstrap",ct);
            var writerPid=await CleanAsync(writer,socket.Run,ct);
            Require(new[] {observe.ProcessID,publisher.ProcessID,writerPid}.Distinct().Count()==3,"Нужны отдельные fixture backend.");
            var confirm=new PostgresBookingConfirm(resolver,writer);
            var history = new PostgresServiceBookingHistory(resolver, writer);
            var a=new VerifiedVenueCalendarContext("fixture-a",new(ASession,new(A,Account)));
            var b=new VerifiedVenueCalendarContext("fixture-b",new(BSession,new(B,Account)));
            var siteA1=await DayAsync(observe,A,Venue1,ct);
            var siteA2=await DayAsync(observe,A,Venue2,ct);
            var siteB=await DayAsync(observe,B,Venue1,ct);
            Require(siteA1.Zone=="Europe/Berlin" && siteA2.Zone=="Asia/Novosibirsk" && siteB.Zone=="UTC" &&
                    siteA1.Start!=siteA2.Start && siteA1.Start!=siteB.Start &&
                    siteB.Start==new DateTimeOffset(2044,1,15,0,0,0,TimeSpan.Zero),
                "Local midnight обязан исходить из IANA каталога, не timezone подключения или клиента.");
            stage = "D5 history directory";
            var berlin = new HistoryVenue(A, Venue1, "Берлин", siteA1.Zone, [Resource1]);
            var directory = ServiceHistoryCatalogProof.Open(history);
            Require(await directory.ListAsync(a, ct) is { Length: 0 },
                "A D2 admission alone exposed a confirmation venue.");
            await GrantAsync(publisher,siteA1,ct);
            Require(await directory.ListAsync(a, ct) is [{ Name: "Берлин", Courts: 2 }] &&
                await directory.ListAsync(b, ct) is { Length: 0 }, "A single grant exposed another venue or club.");
            foreach (var invalid in new[] { berlin with { Zone = siteB.Zone }, berlin with { Courts = [Resource2] },
                berlin with { Courts = [Coach] } })
                Require(await new ServiceHistoryDirectory(history, [invalid]).ListAsync(a, ct) is null,
                    "The catalogue did not reject a wrong zone, court or coach.");
            var a2Permit=await GrantAsync(publisher,siteA2,ct);
            await GrantAsync(publisher,siteB,ct);

            stage="отсутствие политики и успешная запись";
            var gameStart=siteA1.Start.AddHours(9);
            var services=new ServiceBookingProof(resolver,writer,confirm,A,B,Venue1,Resource1,Coach,gameStart);
            var first=services.Intent(a);
            Require(first==services.Intent(b),"The two clubs should share an identical test intent.");
            var legacy=first with { Service=null, ExpectedPublication=null };
            foreach (var mode in new[] { ConfirmAvailabilityMode.D4FixtureOnly, ConfirmAvailabilityMode.D6CompanionOnly })
            {
                var wrong = new PostgresBookingConfirm(resolver,writer,mode);
                Require(await wrong.ConfirmObservedAsync(a,legacy,ct) is
                            {Phase:ConfirmBookingPhase.NoAccess,Result.Receipt:null}
                        && await wrong.ConfirmObservedAsync(b,legacy,ct) is
                            {Phase:ConfirmBookingPhase.NoAccess,Result.Receipt:null},
                    "Отдельный тестовый профиль нельзя использовать вместо общей команды D5.");
            }
            await DenyAsync(a,first,AvailabilityDecision.Unavailable);
            Require(await AuditedSnapshotAsync(observe,ct)==new Counts(0,0,0,0,0),"При отсутствии версии не должно быть книги/квитанции.");
            await PublishAsync(publisher,siteA1,1,Edition.Normal,ct);
            await PublishAsync(publisher,siteA2,1,Edition.Normal,ct);
            await PublishAsync(publisher,siteB,1,Edition.Normal,ct);
            stage="D5 service selection";
            await services.CheckBeforeAsync(a,b,ct);
            await services.CheckStartsAsync(a, b, false, ct);
            stage = "D5 web lesson selection before confirmation";
            await using (var locked = await publisher.BeginTransactionAsync(ct))
            {
                await using var fence = new NpgsqlCommand("""
                    LOCK TABLE migo_booking.booking,migo_booking.booking_snapshot,
                        migo_booking.snapshot_requirement,migo_booking.allocation,migo_d4_confirm.receipt,
                        migo_d4_effect.audit_transition,migo_d4_effect.outbox_event,
                        migo_d5_availability.service_price IN SHARE MODE
                    """, publisher, locked);
                await fence.ExecuteNonQueryAsync(ct);
                await services.CheckLessonWebAsync(history, a, b, ct);
                await locked.RollbackAsync(ct);
            }
            Require(await AuditedSnapshotAsync(observe, ct) == new Counts(0,0,0,0,0), "Lesson read changed the ledger.");
            Console.WriteLine("D5 web lessons: D2 and Next.js read A 45 and B 30/45/60/90, exact choice verified, second device isolated, stale view, club switch and changed amount denied, writes blocked.");
            stage = "D5 service selection";
            var tabChoice = ServiceChoiceDocument.Encode(services.Submitted) ??
                throw new ProofFailure("The displayed choice could not be saved before confirmation.");
            static Guid Partition(VerifiedVenueCalendarContext actor, Guid venue) =>
                CalendarPartition.For(new(new(actor.Session.Scope.TenantId, RoleScopeKind.Venue, venue),
                    actor.Session.Scope.AccountId));
            var tabA = Partition(a, Venue1);
            var tabB = Partition(b, Venue1);
            Require(tabA != tabB && tabA != Partition(a, Venue2), "D2 calendar storage crossed venues or clubs.");
            stage="D5 service offers before booking";
            var offers = await services.Offers.BeforeAsync(a, b, ct);
            Require(await AuditedSnapshotAsync(observe,ct)==new Counts(0,0,0,0,0),"Offers must not create bookings.");
            stage="D5 price expiry after pending D4 effects";
            var priced = services.SelectedIntent(a);
            Require(await confirm.ConfirmObservedAsync(a, priced, ct) is
                { Phase: ConfirmBookingPhase.PriceChanged, Result.Receipt: null },
                "A checksum alone must not create a booking.");
            var alternative = await services.ExpirePendingAsync(a, ct);
            Require(await confirm.ReconcileAsync(a, alternative, ct) is
                    { Phase: ConfirmBookingPhase.MissingReceipt, Result.Receipt: null } &&
                await AuditedSnapshotAsync(observe, ct) == new Counts(0,0,0,0,0),
                "A price expired after DML left a partial confirmation.");
            stage="D5 service confirmation during reload";
            ObservedConfirm accepted;
            await using (var barrier = await publisher.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(publisher, barrier, A, ct);
                var writing = services.ConfirmSelectionAsync(a, ct).AsTask();
                await ObserveTenantWaitAsync(observe, writerPid, publisher.ProcessID, writing, ct);
                Require(services.Reload() == ServiceReload.InUse, "A waiting confirmation lost its service edition.");
                await barrier.RollbackAsync(ct);
                accepted = await writing;
            }
            Require(accepted is {Phase:ConfirmBookingPhase.Committed,Result.Status:ConfirmBookingStatus.Confirmed,
                Result.Receipt:not null},"Current complete policy и (пока) пустая D3 книга должны дать запись.");
            var existing=accepted.Result.Receipt!.Value;
            stage="D5 service offers after booking";
            await services.Offers.AfterAsync(a, b, offers, ct);
            await services.CheckStartsAsync(a, b, true, ct);
            var onlyPair=new Counts(1,1,2,2,1);
            Require(await AuditedSnapshotAsync(observe,ct)==onlyPair,"Допуск должен зафиксировать одну пару и квитанцию.");

            stage="D5 future tariff after booking";
            var draftHistory = new ServiceDraftHistoryProof(history, existing.Booking);
            var tariffHistory = await services.Offers.CheckFutureRateAsync(a, b, confirm, services.Submitted, draftHistory, ct);
            var originalPrice = await services.RecoverAsync(a, ct);
            Require(originalPrice is { Status: ConfirmationLookupStatus.Confirmed, Price: { MinorUnits: 1100,
                        Slices: [{ MinorUnitsPerHour: 1200 }, { MinorUnitsPerHour: 1800 }] } } &&
                    originalPrice.Receipt == existing &&
                    originalPrice.Price.QuoteId == services.Offers.DisplayedClaim.QuoteId &&
                    await AuditedSnapshotAsync(observe, ct) == onlyPair,
                "A future rate changed the stored price, original receipt or ledger.");
            Console.WriteLine("D5 future rate: A interval repriced to 1300, original booking and receipt still 1100, B selection still 1800. Staff revocation denied, one local audit row after replay.");
            Console.WriteLine("D5 batch rates: two windows in revision 3, 1400 across five slices, one additional audit row after replay, original 1100 and B 1800 unchanged.");
            TariffArchiveProof.Send(tariffHistory);

            stage="D5 service edition changed while reading";
            var selected = await services.SelectAfternoonsAsync(a, b, ct);
            Require(await services.AfternoonAsync(a, false, ct) == AvailabilityDecision.Eligible,
                "The control slot must be free under the original service edition.");
            await using (var barrier = await publisher.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(publisher, barrier, A, ct);
                var reading = services.AfternoonAsync(a, false, ct).AsTask();
                await ObserveTenantWaitAsync(observe, writerPid, publisher.ProcessID, reading, ct);
                Require(services.Reload() == ServiceReload.Applied, "A preview cannot pin a service edition.");
                await barrier.RollbackAsync(ct);
                Require(await reading == AvailabilityDecision.Unavailable, "A stale preview survived the edition change.");
            }
            stage="D5 service schedule revision";
            await services.CheckAheadAsync(a, ct);
            await using (var publication = await publisher.BeginTransactionAsync(ct))
            {
                // Identical open windows. Only the publication number can invalidate the free afternoon.
                await WriteEditionAsync(publisher, publication, siteA1, 2, Edition.Normal, ct);
                Require(await LatestAsync(observe, siteA1, ct) == 1, "Uncommitted publication became visible.");
                var blocked = services.StaleWriteAsync(a, ct).AsTask();
                await ObserveTenantWaitAsync(observe, writerPid, publisher.ProcessID, blocked, ct);
                await publication.CommitAsync(ct);
                Require(await blocked is { Phase: ConfirmBookingPhase.AvailabilityRejected,
                    Availability: AvailabilityDecision.Unavailable, Result.Receipt: null },
                    "Waiting confirmation used a stale service publication.");
            }
            Require(await LatestAsync(observe, siteA1, ct) == 2, "New service publication missing.");
            await services.CheckLaggingAsync(a, ct);
            var fresh = await services.CheckPublishedAfternoonsAsync(selected.A, selected.B, ct);
            Require(services.Reload() == ServiceReload.Unchanged &&
                await services.AfternoonAsync(a, true, ct) == AvailabilityDecision.Eligible &&
                await services.AfternoonAsync(a, false, ct) == AvailabilityDecision.Unavailable &&
                await services.AfternoonAsync(b, false, ct) == AvailabilityDecision.Eligible &&
                await AuditedSnapshotAsync(observe, ct) == onlyPair,
                "Failed to isolate the service change or the preview affected the ledger.");
            Console.WriteLine("D5 service publication: early instance denied, stale confirmation rejected after tenant wait, " +
                "free and busy hidden, current price accepted, B unchanged.");
            Console.WriteLine("D5 service reload: confirmation held its edition, same-process update accepted after commit, " +
                "stale read suppressed, current A and unchanged B eligible.");

            stage="D5 tariff changed during confirmation";
            var waiting = await services.SelectForConfirmationAsync(a, b, ct);
            const string waitingKey = "fixture-d5-priced-wait";
            var waitingPrice = await waiting.PrepareAsync(waitingKey, ct);
            var rates = waiting.RevisedTariff();
            ServicePriceTerms firstUpdate;
            await using (var barrier = await publisher.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(publisher, barrier, A, ct);
                var writing = services.ConfirmAfternoonAsync(waiting, waitingKey, waitingPrice, ct).AsTask();
                await ObserveTenantWaitAsync(observe, writerPid, publisher.ProcessID, writing, ct);
                firstUpdate = waiting.Receive(rates);
                await barrier.RollbackAsync(ct);
                Require(await writing is { Phase: ConfirmBookingPhase.PriceChanged, Result.Receipt: null },
                    "A new price must invalidate even an equal-total confirmation waiting for the tenant.");
            }
            Require(await AuditedSnapshotAsync(observe, ct) == onlyPair &&
                    await services.AfternoonAsync(a, true, ct) == AvailabilityDecision.Eligible,
                "A repriced confirmation left effects or occupied a resource.");

            stage="D5 tariff changed during a selection";
            await using (var barrier = await publisher.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(publisher, barrier, A, ct);
                var checking = fresh.CheckAsync(ct).AsTask();
                await ObserveTenantWaitAsync(observe, writerPid, publisher.ProcessID, checking, ct);
                var revised = fresh.Receive(rates);
                await barrier.RollbackAsync(ct);
                Require(await checking is null, "A waiting selection survived a change in tariff.");
                Require(!ReferenceEquals(waiting.Book, fresh.Book) &&
                        !ReferenceEquals(firstUpdate.Version, revised.Version) &&
                        firstUpdate.Version.SameDefinition(revised.Version),
                    "Expected the same publication in two independent books.");
                await waiting.CheckNewPriceAsync(firstUpdate, selected.B, ct);
                await fresh.CheckNewPriceAsync(revised, selected.B, ct);
            }
            Require(await AuditedSnapshotAsync(observe, ct) == onlyPair, "A tariff update affected the ledger.");
            Console.WriteLine("D5 tariff: two independent books accepted one publication, waiting confirmation and selection declined, equal total in A, B unchanged.");

            stage="D5 shared tariff before commit";
            await services.CheckLiveTariffAsync(a, b, rates, ct);
            Require(await AuditedSnapshotAsync(observe, ct) == onlyPair &&
                    await services.AfternoonAsync(a, true, ct) == AvailabilityDecision.Eligible,
                "A provisional booking survived a shared tariff change.");
            Console.WriteLine("D5 shared tariff: repriced after inserts, all effects rolled back, both books require a new selection, B unchanged.");

            stage="D5 tariff announcement before archive delivery";
            await services.CheckReplicaAsync(a, b, rates, sendNotice: true, ct);
            Require(await AuditedSnapshotAsync(observe, ct) == onlyPair &&
                    await services.AfternoonAsync(a, true, ct) == AvailabilityDecision.Eligible,
                "A provisional booking survived the tariff announcement.");
            Console.WriteLine("D5 replica: notice after inserts rolled back A, no old or new offers until valid data, fresh choice required at 1100, B stayed 1800.");

            stage="D5 publisher changed without an announcement";
            await services.CheckReplicaAsync(a, b, rates, sendNotice: false, ct);
            var stillBooked = await services.RecoverAsync(a, ct);
            Require(stillBooked is { Status: ConfirmationLookupStatus.Confirmed, Price.MinorUnits: 1100 } &&
                    stillBooked.Receipt == existing && await AuditedSnapshotAsync(observe, ct) == onlyPair &&
                    await services.AfternoonAsync(a, true, ct) == AvailabilityDecision.Eligible,
                "The silent update left provisional effects or changed an existing receipt.");
            Console.WriteLine("D5 publisher: revision changed after inserts without notice, A rolled back, two readers refreshed at 1100, B stayed 1800, original booking retained.");

            stage="D5 tariff history after suspension";
            await services.CheckTariffHistoryAsync(a, b, rates, ct);
            Require(await AuditedSnapshotAsync(observe, ct) == onlyPair &&
                    await services.AfternoonAsync(a, true, ct) == AvailabilityDecision.Eligible,
                "A tariff reload changed the ledger or occupied the court.");
            Console.WriteLine("D5 tariff history: restart from pause and live catch-up agree, old version IDs rejected, B unchanged, no ledger writes.");

            stage="перерыв/исключение/сутки/целая пара";
            var pauseEdge=At(Venue1,Resource1,siteA1.Start.AddHours(10),siteA1.Start.AddHours(10.5),"fixture-d5-pause",false);
            await DenyAsync(a,pauseEdge with { Court=pauseEdge.Court with { After=1 } },AvailabilityDecision.Break);
            await DenyAsync(a,At(Venue1,Resource1,siteA1.Start.AddHours(12).AddMinutes(5),
                siteA1.Start.AddHours(12).AddMinutes(10),"fixture-d5-closed-first",false),AvailabilityDecision.ClosedException);
            await DenyAsync(a,At(Venue1,Resource1,siteA1.Start.AddHours(6),siteA1.Start.AddHours(7),
                "fixture-d5-no-hours",false),AvailabilityDecision.OutsideHours);
            await DenyAsync(a,At(Venue1,Resource1,siteA1.End.AddMinutes(-10),siteA1.End.AddMinutes(1),
                "fixture-d5-next-day",false),AvailabilityDecision.OutsideHorizon);
            var coachPause=At(Venue1,Resource1,siteA1.Start.AddHours(13),siteA1.Start.AddHours(14),
                "fixture-d5-whole-pair",true);
            await DenyAsync(a,coachPause with { Coach=coachPause.Coach!.Value with { After=1 } },AvailabilityDecision.Break);
            // The court ends before 14:00. Only the coach's four-minute buffer reaches the break.
            var micro=coachPause with { Key="fixture-d5-coach-edge", End=coachPause.End.AddMinutes(-4).AddTicks(10),
                Court=new ConfirmResource(Resource1,60,120), Coach=new ConfirmResource(Coach,180,240) };
            await DenyAsync(a,micro,AvailabilityDecision.Break);
            var edge=DateTimeOffset.MinValue.AddSeconds(180);
            var malformed=micro with { Start=edge, End=edge.AddHours(1), Key="fixture-d5-invalid-pair" };
            await DenyAsync(a,malformed,AvailabilityDecision.Unavailable);
            await DenyAsync(b,malformed,AvailabilityDecision.Unavailable);
            await DenyAsync(a,At(Venue2,Resource2,gameStart,gameStart.AddHours(1),"fixture-d5-shared-coach",true),
                AvailabilityDecision.Occupied);
            stage="D5 typed placement";
            var currentPair = services.CurrentIntent(a);
            // Different keys ensure these are new decisions, not a replay fingerprint mismatch.
            await DenyAsync(a,currentPair with { Key="d5-invalid-coach", Coach=new(Resource2,0,0) },
                AvailabilityDecision.Unavailable);
            await DenyAsync(a,currentPair with { Key="d5-swapped", Court=new(Coach,0,0), Coach=new(Resource1,0,0) },
                AvailabilityDecision.Unavailable);
            await DenyAsync(b,first with { Key="d5-coach-as-court", Court=new(Coach,0,0), Coach=null },
                AvailabilityDecision.Unavailable);
            await DenyAsync(a,first with { Key="d5-unplaced", Venue=Venue2 }, AvailabilityDecision.Unavailable);
            var bridgeActor = a with
            {
                Session = a.Session with { SessionId = BookingAvailabilityReadProof.RevokedBridge }
            };
            await StartBridgeSessionAsync(publisher,A,bridgeActor.Session.SessionId,ct);
            await VerifyBoundedBridgeAsync(writer,siteA2,gameStart,a2Permit,revoked:false,ct);
            stage = "D5 history cancellation and revocation during tenant wait";
            await new HistoryDeviceRevocationProof(history, bridgeActor, existing.Booking)
                .CheckAsync(Venue1, b, CheckHistoryDuringRevocationAsync, ct);
            stage = "D5 typed placement after revocation";
            await VerifyBoundedBridgeAsync(writer,siteA2,gameStart,a2Permit,revoked:true,ct);
            await services.CheckRevokedSlotAsync(bridgeActor, ct);
            await BookingAvailabilityReadProof.CheckSharedCoachAsync(new PostgresBookingAvailability(resolver,writer),ct);
            Require(await AuditedSnapshotAsync(observe,ct)==onlyPair,"Отказ по политике/общему тренеру оставил книгу или receipt.");

            Console.WriteLine("D5 placement: four invalid confirmations denied before occupancy and receipt, " +
                "scoped pair accepted, wrong permission, admission, venue, type and revoked session denied.");

            // Без буфера тот же конец ровно на начале перерыва допустим; одинаковые ID клуба B отдельны.
            Require(await confirm.ConfirmObservedAsync(a,pauseEdge,ct) is {Phase:ConfirmBookingPhase.Committed},
                "Half-open граница должна проходить.");
            var other=await services.ConfirmAsync(b,ct);
            Require(other is {Phase:ConfirmBookingPhase.Committed,Result.Receipt:not null} &&
                    other.Result.Receipt!=existing,"Тот же ключ в B должен создать независимую пару.");
            var baseline=new Counts(3,3,5,5,3);
            Require(await AuditedSnapshotAsync(observe,ct)==baseline,"Неверное число подтверждений/квитанций.");
            stage = "D5 West priced booking after the legacy same-key pair";
            var westHistory = new ServiceDraftHistoryProof(history, existing.Booking, other.Result.Receipt!.Value.Booking);
            var westPrice = await services.ConfirmWestAsync(a, b, confirm, westHistory, history, ct);
            var west = westPrice.Receipt;
            baseline = new Counts(4,4,7,7,4);
            Require(west.Booking != existing.Booking && west.Booking != other.Result.Receipt!.Value.Booking &&
                    await services.AfternoonAsync(b, false, ct) == AvailabilityDecision.Occupied &&
                    await services.AfternoonAsync(a, true, ct) == AvailabilityDecision.Eligible &&
                    await AuditedSnapshotAsync(observe, ct) == baseline,
                "The additional priced booking must affect only the West afternoon.");
            Console.WriteLine("D5 staff draft: A agreed 1100, current 1300, proposed 1400. B agreed 1800, proposed 1500. Equal morning plan denied, no preview writes." +
                " Without tab: time and ID matched both full previews, wrong offset, buffer, foreign and unpriced denied." +
                " Ordinary receipt unchanged across refusal, unpriced denied by time and ID." +
                " Published history by time and ID: A 1100/1300/1400/paused, B 1950 less 150, no later rates." +
                " Stale group: 450 to 650 blocked, disjoint rows reviewed at 2 and published once at 3." +
                " Resolution: 1250 or 1400 by time and ID, kept current row, alternative and old choices denied." +
                " History preview: 650 to 450, 1400 to 1200 by time and ID, booked 1100 unchanged, paused publication denied.");
            Console.WriteLine("Availability D5: catalog IANA midnight/UTC horizons, Current empty D3 permits one pair; exact buffer adjacency " +
                "accepted, 1 us coach break and malformed A/B pairs denied before receipt, closed/outside bounds and shared coach A1/A2 isolated.");

            stage="полнота, отсутствующая будущая область и immutable публикация";
            var a2Demand=At(Venue2,Resource2,siteA1.Start.AddHours(15),siteA1.Start.AddHours(15.5),
                "fixture-d5-no-resource",true);
            await PublishAsync(publisher,siteA2,2,Edition.MissingCoach,ct);
            await DenyAsync(a,a2Demand,AvailabilityDecision.Unavailable);
            await PublishAsync(publisher,siteA2,3,Edition.EmptyCourt,ct);
            await DenyAsync(a,a2Demand with { Coach=null },AvailabilityDecision.OutsideHours);
            await PublishAsync(publisher,siteA2,4,Edition.IncompleteCoach,ct);
            await DenyAsync(a,a2Demand,AvailabilityDecision.Unavailable);
            await RejectAmendmentAsync(publisher,siteA2,ct);
            Require(await AuditedSnapshotAsync(observe,ct)==baseline,"Неизвестный/пустой снимок оставил D4 эффект.");
            Console.WriteLine("Availability D5: missing resource and mismatched complete counts fail closed; explicit valid zero openings is closed, " +
                "published facts cannot be amended, bounded bridge returns clipped occupancy and rejects unrelated resource/permission or revoked D1 session.");

            stage="реальная смена версии под тем же tenant gate";
            var pending=At(Venue1,Resource1,siteA1.Start.AddHours(15),siteA1.Start.AddHours(15.5),
                "fixture-d5-publication-race",false);
            await using (var publication=await publisher.BeginTransactionAsync(ct))
            {
                await WriteEditionAsync(publisher,publication,siteA1,3,Edition.Closed,ct);
                Require(await LatestAsync(observe,siteA1,ct)==2,"Незавершённая publication не видна наблюдателю.");
                var blocked=confirm.ConfirmObservedAsync(a,pending,ct).AsTask();
                await ObserveTenantWaitAsync(observe,writerPid,publisher.ProcessID,blocked,ct);
                await publication.CommitAsync(ct);
                Require(await blocked is {Phase:ConfirmBookingPhase.AvailabilityRejected,
                    Availability:AvailabilityDecision.ClosedException,Result.Receipt:null},
                    "После ожидания нельзя опираться на старое открытое расписание.");
            }
            Require(await LatestAsync(observe,siteA1,ct)==3,"Новая версия должна сохраниться.");
            await PublishAsync(publisher,siteA1,4,Edition.Stale,ct);
            await DenyAsync(a,pending,AvailabilityDecision.Unavailable);
            await PublishAsync(publisher,siteA1,5,Edition.Future,ct);
            await DenyAsync(a,pending,AvailabilityDecision.Unavailable);
            stage="D2, повтор и сверка после смены расписания";
            IBookingConfirmationLookup lookup=confirm;
            var anotherSession=BookingAvailabilityReadProof.RevokedLookup;
            var another=new VerifiedVenueCalendarContext("fixture-a",new(anotherSession,new(A,Account)));
            await StartBridgeSessionAsync(publisher,A,anotherSession,ct);
            var active=await lookup.LookupAsync(another,priced,ct);
            Require(active is {Status:ConfirmationLookupStatus.Confirmed} && active.Receipt==existing,
                "Новый действующий сеанс того же сотрудника должен увидеть исходное подтверждение.");
            stage="D5 priced recovery during D2 revocation";
            var beforeRevocation = await services.RecoverAsync(another, ct);
            IServiceSelectionLookup selections = new PostgresBookingConfirm(resolver, writer);
            var beforeRetirement = await selections.LookupSelectionAsync(another, services.Submitted, ct);
            var replacementTab = Partition(another, Venue1);
            Require(await history.FindAsync(another, ServiceBookingHistoryProof.Time, ct) is { } own &&
                    own.Booking == existing.Booking, "The new D2 session could not find the original court time.");
            Require(tabA == replacementTab &&
                    await ServiceChoiceDocument.CheckAsync(selections, another, tabChoice, ct) is not null,
                "The pending choice was lost after a new D2 session for the same assignment.");
            Require(beforeRetirement is { Status: ConfirmationLookupStatus.Confirmed, Price.MinorUnits: 1100 } &&
                    beforeRetirement.Receipt == existing, "Expected selection recovery in the replacement session.");
            Require(beforeRevocation is { Status: ConfirmationLookupStatus.Confirmed, Price.MinorUnits: 1100 } &&
                    beforeRevocation.Receipt == existing, "Expected the original priced receipt before revocation.");
            await using (var revocation = await publisher.BeginTransactionAsync(ct))
            {
                await WriteBridgeSessionAsync(publisher, revocation, A, anotherSession, true, ct);
                var awaitingReceipt = services.RecoverAsync(another, ct).AsTask();
                await ObserveTenantWaitAsync(observe, writerPid, publisher.ProcessID, awaitingReceipt, ct);
                await revocation.CommitAsync(ct);
                Require(await awaitingReceipt is { Status: ConfirmationLookupStatus.Unavailable, Price: null, Receipt: null },
                    "A lookup waiting behind revocation returned a partial or stale confirmation.");
            }
            Require(await CleanAsync(writer, socket.Run, ct) == writerPid &&
                    await AuditedSnapshotAsync(observe, ct) == baseline,
                "Revoked lookup changed the backend, context, ledger or effects.");
            stage="D5 recovery with writes blocked";
            await using (var locked=await publisher.BeginTransactionAsync(ct))
            {
                // Даже SELECT D5 блокируется. Replay успешной квитанции не перечитывает политику и не делает новую запись.
                await using var q=new NpgsqlCommand("""
                    LOCK TABLE migo_d5_availability.edition,migo_d5_availability.publication,
                      migo_d5_availability.resource_scope,migo_d5_availability.effective_window IN ACCESS EXCLUSIVE MODE
                    """,publisher,locked);
                await q.ExecuteNonQueryAsync(ct);
                await using var fence=new NpgsqlCommand("""
                    LOCK TABLE migo_booking.booking,migo_booking.booking_snapshot,
                        migo_booking.snapshot_requirement,migo_booking.allocation,migo_d4_confirm.receipt,
                        migo_d4_effect.audit_transition,migo_d4_effect.outbox_event,
                        migo_d5_availability.service_price IN SHARE MODE
                    """,publisher,locked);
                await fence.ExecuteNonQueryAsync(ct);
                stage = "D5 history without tab or key";
                Require(await ServiceBookingHistoryProof.FindAsync(history, a, b, another, ct) == existing.Booking,
                    "History returned a different booking from the original.");
                await ServiceBookingHistoryProof.CheckPlansAsync(writer, a, existing.Booking, ct);
                await ServiceBookingHistoryProof.CheckPlansAsync(writer, b, west.Booking, ct,
                    ServiceBookingHistoryProof.WestTime);
                stage = "D5 web history";
                await ServiceHistoryWebProof.CheckAsync(history, Venue1, existing.Booking, west.Booking, a, b, another, ct);
                Console.WriteLine("D5 web history: shared staff login, current view and logout, two devices, Next.js and D2 on source with writes blocked, exact time and ID agreed at 1100, 2/1/0 venues for A/B/revoked, wrong placement, site and stale view denied, live A reorder during final D2 denied the pending receipt, both devices recovered court 2 at 1100, B unchanged, initial list changed twice during final D2, 503 then retry on both A devices, separate order publisher, cold and resumed desks at A4 B1, B retained its own UTC receipt at 1800 by time and ID.");
                Console.WriteLine("D5 booking history: without a tab, exact court time and booking ID agree at 1100, 12 scoped plans with both common buffer edges and overflow limits, writes blocked, B denied A, ID lookup cancelled during wait, time lookup denied after D2 revocation, held HTTP receipt denied with 403, B device still current, same clean backend.");
                stage = "D5 recovery with writes blocked";
                await services.CheckReceiptsAsync(a,b,another,existing,other.Result.Receipt!.Value,westPrice,ct);
                var bySelection = await ServiceBookingProof.CheckSelectionRecoveryAsync(selections,
                    services.Submitted, services.AlternativeQuote, a, b, another, ct);
                Require(bySelection.Receipt == existing && bySelection.Price is { } recovered &&
                        originalPrice.Price is { } saved && saved.Slices.SequenceEqual(recovered.Slices) &&
                        saved with { Slices = recovered.Slices } == recovered,
                    "Selection recovery did not match the originally committed receipt and price.");
                Console.WriteLine("D5 choice recovery: original selection matched without service configuration, no duplicate, wrong offer, resources, key, club and revoked session denied.");
                var tabReply = await ServiceChoiceDocument.CheckAsync(selections, a, tabChoice, ct);
                Require(tabReply == "{\"booking\":\"" + existing.Booking + "\",\"choice\":" + tabChoice + "}" &&
                        await ServiceChoiceDocument.CheckAsync(selections, b, tabChoice, ct) is null &&
                        await ServiceChoiceDocument.CheckAsync(selections, another, tabChoice, ct) is null,
                    "Tab recovery lost the original booking or crossed a club or access boundary.");
                // Private synthetic input to the offline Web Storage check. Never include it in stand logs.
                Console.WriteLine($"D5 tab transfer: {tabChoice}\t{tabReply}\t{tabA:D}\t{tabB:D}\t{replacementTab:D}");
                await services.CheckTariffComparisonAsync(a, b, another, tariffHistory, selections,
                    new(existing, services.Submitted.Displayed, originalPrice.Price!), westPrice, ct);
                Require(await confirm.ConfirmObservedAsync(a,alternative,ct) is
                            { Phase:ConfirmBookingPhase.ReceiptMismatch, Result.Receipt:null } &&
                        await confirm.ConfirmObservedAsync(a,first,ct) is
                            { Phase:ConfirmBookingPhase.ReceiptMismatch, Result.Receipt:null },
                    "A second quote or a plain command was treated as the original selection.");
                var replay=await confirm.ConfirmObservedAsync(a,priced,ct);
                var reconcile=await confirm.ReconcileAsync(a,priced,ct);
                Require(replay.Phase==ConfirmBookingPhase.Replayed && replay.Result.Receipt==existing &&
                        reconcile.Phase==ConfirmBookingPhase.Reconciled && reconcile.Result.Receipt==existing,
                    "Готовая квитанция под действующим правом не должна зависеть от нового расписания.");
                Require(await lookup.LookupAsync(another,priced,ct) is
                            {Status:ConfirmationLookupStatus.Unavailable,Receipt:null}
                        && await confirm.ConfirmAsync(another,priced,ct) is
                            {Status:ConfirmBookingStatus.Unavailable,Receipt:null},
                    "Отозванный сеанс D2 получил доступ к прежней квитанции.");
                var currentB=await lookup.LookupAsync(b,first,ct);
                var currentA=await lookup.LookupAsync(a,priced,ct);
                Require(currentB.Status==ConfirmationLookupStatus.Confirmed && currentB.Receipt==other.Result.Receipt
                        && currentA.Status==ConfirmationLookupStatus.Confirmed && currentA.Receipt==existing,
                    "Повторное использование соединения перепутало квитанции двух клубов.");
                Require(await lookup.LookupAsync(a,priced with {End=priced.End.AddTicks(10)},ct) is
                            {Status:ConfirmationLookupStatus.Indeterminate,Receipt:null},
                    "Изменение окончания на микросекунду не должно выдать прежнюю квитанцию.");
                await locked.CommitAsync(ct);
            }
            Require(await AuditedSnapshotAsync(observe,ct)==baseline, "Replay changed the audit or occupancy.");
            Console.WriteLine("D5 priced confirmation: tariff changed during wait, expiry rolled back pending rows, original replayed, equal-total replacement and missing selection denied.");
            stage="реальное истечение политики после всех строк до COMMIT";
            await PublishAsync(publisher,siteB,2,Edition.ShortLease,ct);
            var expires=await FreshUntilAsync(observe,siteB,2,ct);
            var slow=At(Venue1,Resource1,siteB.Start.AddHours(16),siteB.Start.AddHours(16.5),"fixture-d5-expiry-after-dml",true);
            var pendingSeen=false;
            var afterWrites=await confirm.ConfirmObservedAsync(b,slow,ct,async (attempt,token) =>
            {
                Require(!pendingSeen && attempt.BackendPid==writerPid && attempt.Xid.Length>0 &&
                        await AuditedSnapshotAsync(observe,token)==baseline,"Неполный pending XID или незакоммиченные эффекты видны.");
                pendingSeen=true;
                await using var clock=new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()>=@until",observe);
                clock.Parameters.AddWithValue("until",expires);
                Require(await clock.ExecuteScalarAsync(token) is false,
                    "Когда все строки уже в XID, версия должна ещё быть действующей.");
                do { await Task.Delay(12,token); } while(await clock.ExecuteScalarAsync(token) is not true);
            });
            Require(pendingSeen && afterWrites is {Phase:ConfirmBookingPhase.AvailabilityChanged,Result.Receipt:null} &&
                    await confirm.ReconcileAsync(b,slow,ct) is {Phase:ConfirmBookingPhase.MissingReceipt,Result.Receipt:null},
                "PG expiry после полного D4 DML не откатил книгу и reservation квитанции.");
            Require(await AuditedSnapshotAsync(observe,ct)==baseline && await CleanAsync(writer,socket.Run,ct)==writerPid,
                "Обновление расписания/повтор изменили effects либо оставили LOCAL scope.");
            Console.WriteLine("Availability D5: actual publisher/Confirm wait on same tenant gate observes newer closed edition; " +
                "stale/future latest never fall back, final expiry rolls back all pending writes, prior receipt skips policy lookup.");
            stage="D6A canonical hold остаётся busy до атомарного release";
            await PublishAsync(publisher,siteB,3,Edition.Normal,ct);
            var reserved=At(Venue1,Resource1,siteB.Start.AddHours(18),siteB.Start.AddHours(19),"fixture-d5-hold-companion",false);
            var holdId=Guid.NewGuid();
            var holdSnapshot=Guid.NewGuid();
            DateTimeOffset leaseEnd;
            await using (var held=await publisher.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(publisher,held,siteB.Tenant,ct);
                await PostgresLedgerInsert.LockAsync(publisher,held,siteB.Tenant,[reserved.Court.Id],ct);
                await using var clock=new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()+interval '1200 milliseconds'",publisher,held);
                await using (var rows=await clock.ExecuteReaderAsync(ct))
                {
                    Require(await rows.ReadAsync(ct),"Нет свежего PG clock для показательного удержания.");
                    leaseEnd=rows.GetFieldValue<DateTimeOffset>(0);
                }
                var header=new LedgerInsertHeader(siteB.Tenant,Venue1,holdId,holdSnapshot,reserved.Start,reserved.End,false);
                await PostgresLedgerInsert.InsertHoldHeaderAsync(publisher,held,header,leaseEnd,ct);
                await PostgresLedgerInsert.InsertAllocationAsync(publisher,held,header,
                    new(reserved.Court.Id,Guid.NewGuid(),Guid.NewGuid(),0,0),false,ct,held:true);
                await held.CommitAsync(ct);
            }
            stage="D4 exact receipt на committed held";
            var originalHold=await HoldReceiptImageAsync(observe,siteB,holdId,holdSnapshot,ct);
            Require(originalHold is {BookingState:"held",AllocationState:"held",ReceiptExists:false},
                "Нужен существующий held/snapshot/hold allocation без receipt.");
            await RejectNonConfirmedReceiptAsync(writer,siteB,holdId,holdSnapshot,"fixture-d6-held-false-success",ct);
            Require(await HoldReceiptImageAsync(observe,siteB,holdId,holdSnapshot,ct)==originalHold
                    && await AuditedSnapshotAsync(observe,ct)==new Counts(5,5,8,8,4),
                "Откат ложной D4 квитанции изменил факты held.");
            stage="D6A hold остаётся busy по часам до release";
            await using (var clock=new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()>=@until",observe))
            {
                clock.Parameters.AddWithValue("until",leaseEnd);
                Require(await clock.ExecuteScalarAsync(ct) is false,"Нужна первая проверка до срока удержания.");
                await DenyAsync(b,reserved,AvailabilityDecision.Occupied);
                Require(await clock.ExecuteScalarAsync(ct) is false,"Первый Busy должен наблюдаться до истечения.");
                while(await clock.ExecuteScalarAsync(ct) is not true)
                    await Task.Delay(10,ct);
            }
            await DenyAsync(b,reserved,AvailabilityDecision.Occupied);
            Require(await AuditedSnapshotAsync(observe,ct)==new Counts(5,5,8,8,4),"D5 создал receipt пока D6 hold активен в GiST.");
            await using (var release=await publisher.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(publisher,release,siteB.Tenant,ct);
                await PostgresLedgerInsert.LockAsync(publisher,release,siteB.Tenant,[reserved.Court.Id],ct);
                // Только companion witness для D5, production Confirm не исполняет этот переход.
                await using var q=new NpgsqlCommand("""
                    UPDATE migo_booking.booking SET state='expired' WHERE tenant_id=@tenant AND id=@hold AND state='held';
                    UPDATE migo_booking.allocation SET state='released' WHERE tenant_id=@tenant AND booking_id=@hold AND state='held'
                    """,publisher,release);
                q.Parameters.AddWithValue("tenant",siteB.Tenant);
                q.Parameters.AddWithValue("hold",holdId);
                Require(await q.ExecuteNonQueryAsync(ct)==2,"Не освобождён полный D6A court-only fixture.");
                await release.CommitAsync(ct);
            }
            stage="D4 exact receipt на committed expired";
            var expiredHold=await HoldReceiptImageAsync(observe,siteB,holdId,holdSnapshot,ct);
            Require(expiredHold is {BookingState:"expired",AllocationState:"released",ReceiptExists:false},
                "Нужен точный сохранённый expired snapshot без квитанции.");
            await RejectNonConfirmedReceiptAsync(writer,siteB,holdId,holdSnapshot,"fixture-d6-expired-false-success",ct);
            Require(await HoldReceiptImageAsync(observe,siteB,holdId,holdSnapshot,ct)==expiredHold
                    && await AuditedSnapshotAsync(observe,ct)==new Counts(5,5,8,8,4),
                "Откат ложной D4 квитанции изменил факты expired.");

            stage="подтверждение после release и exact replay/reconcile";
            var newConfirmed=await confirm.ConfirmObservedAsync(b,reserved,ct);
            Require(newConfirmed is {Phase:ConfirmBookingPhase.Committed,Result.Receipt:not null}
                    && await AuditedSnapshotAsync(observe,ct)==new Counts(6,6,9,9,5),
                "D5 должен после release ровно один раз записать новое подтверждение и его квитанцию.");
            var sameReplay=await confirm.ConfirmObservedAsync(b,reserved,ct);
            var sameReconcile=await confirm.ReconcileAsync(b,reserved,ct);
            Require(sameReplay.Phase==ConfirmBookingPhase.Replayed && sameReplay.Result.Receipt==newConfirmed.Result.Receipt
                    && sameReconcile.Phase==ConfirmBookingPhase.Reconciled && sameReconcile.Result.Receipt==newConfirmed.Result.Receipt
                    && await AuditedSnapshotAsync(observe,ct)==new Counts(6,6,9,9,5)
                    && await HoldReceiptImageAsync(observe,siteB,holdId,holdSnapshot,ct)==expiredHold,
                "Exact replay/reconcile не должны менять подтверждённый результат или expired историю.");
            Console.WriteLine("Availability D5: canonical D6A hold is busy before and after TTL until PostgreSQL releases it; " +
                "authorized D4 raw receipt for exact held/expired snapshot is deferred-FK denied, live Confirm/replay/read-only reconcile succeeds after release.");
            Console.WriteLine("Availability D5: five confirmations, five exact audit/outbox pairs. " +
                "Revoked D2 session denied, same-key B and A reconciled under no-write locks, " +
                "one microsecond change inconclusive, expired policy rolled back all effects.");
            stage="D6C3B2A same-lease availability decision parity";
            await D5DecisionParityProof.RunAsync(socket.Run,resolver,writer,publisher,observe,a,b,siteA1,siteA2,siteB,ct);
            stage="D5 advisory before archive";
            await BookingAvailabilityReadProof.CompareAsync(resolver,writer,socket.Run,ct);
            return 0;

            // Reuse the bridge session and the one-connection D4 pool. No additional login or fixture row.
            async Task CheckHistoryDuringRevocationAsync()
            {
                var byId = new ServiceHistoryQuery(Venue1, existing.Booking, null, null);
                var time = ServiceBookingHistoryProof.Time;
                var original = await history.FindAsync(bridgeActor, byId, ct);
                Require(original is { MinorUnits: 1100 } && original.Booking == existing.Booking &&
                        await history.FindAsync(bridgeActor, time, ct) == original,
                    "The bridge session could not read the exact booking before revocation.");
                await using var tx = await publisher.BeginTransactionAsync(ct);
                await WriteBridgeSessionAsync(publisher, tx, A, bridgeActor.Session.SessionId, true, ct);
                using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var cancelled = history.FindAsync(bridgeActor, byId, stop.Token).AsTask();
                    await ObserveTenantWaitAsync(observe, writerPid, publisher.ProcessID, cancelled, ct);
                    await stop.CancelAsync();
                    try
                    {
                        await cancelled;
                        throw new ProofFailure("A cancelled history search returned an answer.");
                    }
                    catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.CancellationToken == stop.Token) { }
                }
                Require(await CleanAsync(writer, socket.Run, ct) == writerPid,
                    "Cancellation lost the D4 connection or left a scope on it.");
                var waiting = history.FindAsync(bridgeActor, time, ct).AsTask();
                await ObserveTenantWaitAsync(observe, writerPid, publisher.ProcessID, waiting, ct);
                await tx.CommitAsync(ct);
                Require(await waiting is null && await CleanAsync(writer, socket.Run, ct) == writerPid &&
                        await history.FindAsync(a, time, ct) == original &&
                        await CleanAsync(writer, socket.Run, ct) == writerPid,
                    "Revoked history survived the wait or affected the active session on the same connection.");
            }

            async Task DenyAsync(VerifiedVenueCalendarContext context, ConfirmBookingCommand command,AvailabilityDecision expected)
            {
                var result=await confirm.ConfirmObservedAsync(context,command,ct);
                Require(result.Phase==ConfirmBookingPhase.AvailabilityRejected &&
                        result.Availability==expected && result.Result.Receipt is null,
                    $"Ожидался отказ D5 {expected}; получено {result.Phase}/{result.Availability}.");
            }
        }
        catch(Exception ex) when(ex is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            var why=ex switch { PostgresException pg=>$"SQLSTATE {pg.SqlState}",ProofFailure check=>check.Message,_=>ex.GetType().Name };
            Console.Error.WriteLine($"Availability D5 runtime: {stage}: {why}");
            return 1;
        }
    }

    private static async Task<Counts> AuditedSnapshotAsync(NpgsqlConnection observer,CancellationToken ct)
    {
        var counts = await SnapshotAsync(observer,ct);
        // Only the independent observer can see these tables. Never send event data to the writer.
        await using var q = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM migo_d4_effect.audit_transition)=@n
               AND (SELECT count(*) FROM migo_d4_effect.outbox_event)=@n
               AND (SELECT count(*) FROM migo_d5_availability.service_price)=CASE WHEN @n=0 THEN 0 WHEN @n<4 THEN 1 ELSE 2 END
               AND (SELECT count(*) FROM migo_d5_availability.service_price p
                    JOIN migo_d4_confirm.receipt receipt USING (tenant_id,venue_id,principal_id,booking_id,snapshot_id)
                    WHERE p.xmin=receipt.xmin AND p.tenant_id=@a AND receipt.command_key='fixture-d5-confirmed')
                    =CASE WHEN @n=0 THEN 0 ELSE 1 END
               AND (SELECT count(*) FROM migo_d5_availability.service_price p
                    JOIN migo_d4_confirm.receipt receipt USING (tenant_id,venue_id,principal_id,booking_id,snapshot_id)
                    WHERE p.xmin=receipt.xmin AND p.tenant_id=@b AND receipt.command_key='fixture-d5-west')
                    =CASE WHEN @n<4 THEN 0 ELSE 1 END
               AND count(*)=@n AND count(DISTINCT r.xmin::text)=@n
               AND coalesce(bool_and(r.xmin=a.xmin AND a.xmin=o.xmin AND a.recorded_at=o.recorded_at
                                     AND a.event_kind='booking.confirmed' AND a.event_version=1),true)
            FROM migo_d4_confirm.receipt r
            JOIN migo_d4_effect.audit_transition a USING (tenant_id,venue_id,booking_id,snapshot_id)
            JOIN migo_d4_effect.outbox_event o USING (tenant_id,venue_id,booking_id,snapshot_id,event_kind,event_version)
            """, observer);
        q.Parameters.AddWithValue("n",counts.Receipts);
        q.Parameters.AddWithValue("a",A);
        q.Parameters.AddWithValue("b",B);
        Require(await q.ExecuteScalarAsync(ct) is true,
            "Не совпали подтверждения D5, аудит и события либо они записаны в разных транзакциях.");
        return counts;
    }

    private sealed record HoldReceiptImage(string BookingState,string AllocationState,bool ReceiptExists,string Facts);

    private static async Task<HoldReceiptImage> HoldReceiptImageAsync(NpgsqlConnection observer,LocalDay day,
        Guid booking,Guid snapshot,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT b.state,a.state,EXISTS (
                    SELECT FROM migo_d4_confirm.receipt r
                    WHERE (r.tenant_id,r.booking_id,r.snapshot_id)=(b.tenant_id,b.id,s.id)),
                  jsonb_build_array(to_jsonb(b),to_jsonb(s),to_jsonb(a))::text
            FROM migo_booking.booking b
            JOIN migo_booking.booking_snapshot s
              ON (s.tenant_id,s.booking_id,s.id)=(b.tenant_id,b.id,b.current_snapshot_id)
            JOIN migo_booking.allocation a
              ON (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=(s.tenant_id,s.booking_id,s.id,s.venue_id)
            WHERE (b.tenant_id,b.id,s.id,s.venue_id)=(@tenant,@booking,@snapshot,@venue)
            """,observer);
        q.Parameters.AddWithValue("tenant",day.Tenant); q.Parameters.AddWithValue("booking",booking);
        q.Parameters.AddWithValue("snapshot",snapshot); q.Parameters.AddWithValue("venue",day.Venue);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct),"Независимый наблюдатель не нашёл точного committed hold.");
        var image=new HoldReceiptImage(rows.GetString(0),rows.GetString(1),rows.GetBoolean(2),rows.GetString(3));
        Require(!await rows.ReadAsync(ct),"Ожидается ровно один committed court-only allocation.");
        return image;
    }

    private static async Task RejectNonConfirmedReceiptAsync(NpgsqlDataSource writer,LocalDay day,Guid booking,
        Guid snapshot,string key,CancellationToken ct)
    {
        await using var c=await writer.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        var scope=new StandAccountScope(day.Tenant,Account);
        Require(await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,scope,VenueSessionAuthority.Durable,ct),
            "Нужен тот же действующий D4 login/scope.");
        await using(var lockTenant=new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()",c,tx))
            Require(await lockTenant.ExecuteScalarAsync(ct) is true,"Не получен tenant gate D4.");
        var selection=new BookingSelection(new(day.Tenant,RoleScopeKind.Venue,day.Venue),Account);
        Require(await PostgresVenueAuthority.ObserveConfirmAsync(c,tx,selection,BSession,ct) is not null,
            "Негативный сценарий D4 должен получить действующую D1 сессию и Confirm permission.");
        await using(var bind=new NpgsqlCommand("SELECT pg_catalog.set_config('migo.d4_venue_id',@venue,true)",c,tx))
        {
            bind.Parameters.AddWithValue("venue",day.Venue.ToString("D"));
            await bind.ExecuteNonQueryAsync(ct);
        }
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_d4_confirm.receipt(tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id)
            VALUES (@tenant,@account,'confirm_booking',@key,@digest,@venue,@booking,@snapshot)
            """,c,tx);
        q.Parameters.AddWithValue("tenant",day.Tenant); q.Parameters.AddWithValue("account",Account);
        q.Parameters.AddWithValue("key",key); q.Parameters.AddWithValue("digest",new byte[32]);
        q.Parameters.AddWithValue("venue",day.Venue);
        q.Parameters.AddWithValue("booking",booking); q.Parameters.AddWithValue("snapshot",snapshot);
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Авторизованный INSERT должен дойти до точного deferred FK, не до отказа RLS.");
        try { await tx.CommitAsync(ct); }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.ForeignKeyViolation &&
                                        ex.ConstraintName=="d6_receipt_requires_confirmed") { return; }
        throw new ProofFailure("D4 success receipt зафиксирован без confirmed снимка.");
    }

    internal enum Edition { Normal, MissingCoach, EmptyCourt, IncompleteCoach, Closed, Stale, Future, ShortLease, SplitOpening, GapOpening, OverPolicyCap }
    internal sealed record LocalDay(Guid Tenant,Guid Venue,string Zone,DateTimeOffset Start,DateTimeOffset End);
    internal sealed record Counts(long Booking,long Snapshots,long Requirements,long Allocations,long Receipts);

    internal static async Task<LocalDay> DayAsync(NpgsqlConnection c,Guid tenant,Guid venue,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT timezone_name,(TIMESTAMP '2044-01-15 00:00:00' AT TIME ZONE timezone_name),
                (TIMESTAMP '2044-01-16 00:00:00' AT TIME ZONE timezone_name)
            FROM migo_catalog.venue WHERE tenant_id=@tenant AND id=@venue
            """,c);
        q.Parameters.AddWithValue("tenant",tenant);
        q.Parameters.AddWithValue("venue",venue);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct),"Нет фактической IANA зоны площадки.");
        return new(tenant,venue,rows.GetString(0),rows.GetFieldValue<DateTimeOffset>(1),rows.GetFieldValue<DateTimeOffset>(2));
    }

    internal static async Task PublishAsync(NpgsqlConnection c,LocalDay day,long version,Edition kind,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await WriteEditionAsync(c,tx,day,version,kind,ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task WriteEditionAsync(NpgsqlConnection c,NpgsqlTransaction tx,LocalDay day,long version,
        Edition kind,CancellationToken ct)
    {
        await OwnerGateAsync(c,tx,day.Tenant,ct);
        await WriteLockedEditionAsync(c,tx,day,version,kind,ct);
    }

    internal static async Task WriteLockedEditionAsync(NpgsqlConnection c,NpgsqlTransaction tx,LocalDay day,long version,
        Edition kind,CancellationToken ct)
    {
        await using(var insert=new NpgsqlCommand("""
            WITH n AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS now)
            INSERT INTO migo_d5_availability.edition
            SELECT @tenant,@venue,@revision,@zone,tstzrange(@lo,@hi,'[)'),
                n.now+@from_seconds*interval '1 second',n.now+@until_seconds*interval '1 second' FROM n
            """,c,tx))
        {
            Site(insert,day,version);
            insert.Parameters.AddWithValue("zone",day.Zone);
            insert.Parameters.AddWithValue("lo",day.Start);
            insert.Parameters.AddWithValue("hi",day.End);
            insert.Parameters.AddWithValue("from_seconds",kind==Edition.Future?3600:kind==Edition.Stale?-7200:-3600);
            insert.Parameters.AddWithValue("until_seconds",kind==Edition.Future?7200:kind==Edition.Stale?-3600:kind==Edition.ShortLease?2:3600);
            Require(await insert.ExecuteNonQueryAsync(ct)==1,"Не создана immutable edition.");
        }

        var court=day.Venue==Venue1?Resource1:Resource2;
        Guid[] resources=kind==Edition.MissingCoach?[court]:[court,Coach];
        foreach(var resource in resources)
        {
            var home=day.Tenant==A && day.Venue==Venue1;
            List<ScheduleWindow> openings=kind==Edition.EmptyCourt && resource==court?[]:
                kind is Edition.SplitOpening or Edition.GapOpening ?
                [new(day.Start,day.Start.AddHours(9.5)),new(day.Start.AddHours(9.5).AddSeconds(kind==Edition.GapOpening?1:0),day.End)] :
                home?[new(day.Start.AddHours(8),day.Start.AddHours(18))]:[new(day.Start,day.End)];
            List<ScheduleWindow> breaks=home?resource==court?
                [new(day.Start.AddHours(10.5),day.Start.AddHours(11)),new(day.Start.AddHours(12),day.Start.AddHours(12.25))]
                :[new(day.Start.AddHours(14),day.Start.AddHours(14.5))]:[];
            List<ScheduleWindow> closed=kind==Edition.Closed?[new(day.Start,day.End)]:home && resource==court?
                [new(day.Start.AddHours(12),day.Start.AddHours(12.5))]:[];
            await using(var declare=new NpgsqlCommand("""
                INSERT INTO migo_d5_availability.resource_scope VALUES (@tenant,@venue,@revision,@resource,@open,@break,@closed)
                """,c,tx))
            {
                Site(declare,day,version);
                declare.Parameters.AddWithValue("resource",resource);
                declare.Parameters.AddWithValue("open",kind==Edition.OverPolicyCap&&resource==court?256:openings.Count);
                declare.Parameters.AddWithValue("break",breaks.Count+(kind==Edition.IncompleteCoach && resource==Coach?1:0));
                declare.Parameters.AddWithValue("closed",closed.Count);
                Require(await declare.ExecuteNonQueryAsync(ct)==1,"Не объявлен точный ресурс выпуска.");
            }

            List<ScheduleWindow>[] classes=[openings,breaks,closed];
            for(var k=0;k<classes.Length;k++)
                for(var i=0;i<classes[k].Count;i++)
                {
                    var span=classes[k][i];
                    await using var window=new NpgsqlCommand("""
                        INSERT INTO migo_d5_availability.effective_window
                        VALUES (@tenant,@venue,@revision,@resource,@kind,@ordinal,tstzrange(@lo,@hi,'[)'))
                        """,c,tx);
                    Site(window,day,version);
                    window.Parameters.AddWithValue("resource",resource);
                    window.Parameters.AddWithValue("kind",(short)(k+1));
                    window.Parameters.AddWithValue("ordinal",(short)(i+1));
                    window.Parameters.AddWithValue("lo",span.Start);
                    window.Parameters.AddWithValue("hi",span.End);
                    Require(await window.ExecuteNonQueryAsync(ct)==1,"Не записано exact effective window.");
                }
        }
        // Намеренно некорректная, но запечатанная версия: объявлено 256 windows, реально 257.
        // Никакого изменения D5 ограничений; лишняя строка другого kind использует свой ordinal.
        if(kind==Edition.OverPolicyCap)
        {
            await using var over=new NpgsqlCommand("""
                INSERT INTO migo_d5_availability.effective_window
                SELECT @tenant,@venue,@revision,@resource,1,k,tstzrange(@lo,@hi,'[)')
                FROM generate_series(2,256) row(k);
                INSERT INTO migo_d5_availability.effective_window
                VALUES (@tenant,@venue,@revision,@resource,2,1,tstzrange(@lo,@hi,'[)'));
                """,c,tx);
            Site(over,day,version);
            over.Parameters.AddWithValue("resource",court);
            over.Parameters.AddWithValue("lo",day.Start);
            over.Parameters.AddWithValue("hi",day.End);
            Require(await over.ExecuteNonQueryAsync(ct)==256,"Нет отдельной опубликованной overflow policy фикстуры.");
        }
        await using var publish=new NpgsqlCommand("INSERT INTO migo_d5_availability.publication VALUES (@tenant,@venue,@revision)",c,tx);
        Site(publish,day,version);
        Require(await publish.ExecuteNonQueryAsync(ct)==1,"Не закрыта версия для проверки.");
    }

    private static async Task RejectAmendmentAsync(NpgsqlConnection c,LocalDay day,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,day.Tenant,ct);
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_d5_availability.effective_window
            VALUES (@tenant,@venue,@revision,@resource,2,1,tstzrange(@lo,@hi,'[)'))
            """,c,tx);
        Site(q,day,4);
        q.Parameters.AddWithValue("resource",Coach);
        q.Parameters.AddWithValue("lo",day.Start);
        q.Parameters.AddWithValue("hi",day.Start.AddMinutes(15));
        try { await q.ExecuteNonQueryAsync(ct); }
        catch(PostgresException ex) when(ex is {SqlState:"23514",ConstraintName:"d5_immutable_policy"}) { return; }
        throw new ProofFailure("Нельзя дозаполнить опубликованную версию.");
    }

    private static async Task VerifyBoundedBridgeAsync(NpgsqlDataSource writer,LocalDay day,DateTimeOffset start,
        Guid permit,bool revoked,CancellationToken ct)
    {
        // Доверенные тестовые реквизиты. Проверяем только урезанный интерфейс, не внешний прямой SQL доступ.
        var session=BookingAvailabilityReadProof.RevokedBridge;
        var lo=start.AddMinutes(10);
        var hi=start.AddMinutes(20);
        await using var c=await writer.OpenConnectionAsync(ct);
        if (revoked)
        {
            // The same scope, resource, grant and existing occupancy must now be unavailable.
            await ExpectBridgeDeniedAsync(Coach,permit);
            await VerifyPlacementAsync(false, Resource2, Coach, Original, permit);
            return;
        }
        await using(var tx=await c.BeginTransactionAsync(ct))
        {
            await BindBridgeAsync(c,tx,day,ct);
            await using var q=Bridge(c,tx,Coach,permit,session,lo,hi);
            await using(var rows=await q.ExecuteReaderAsync(ct))
                Require(await rows.ReadAsync(ct) && rows.GetGuid(0)==Venue1 &&
                        rows.GetFieldValue<DateTimeOffset>(1)==lo && rows.GetFieldValue<DateTimeOffset>(2)==hi &&
                        rows.GetString(3)=="confirmed" && !await rows.ReadAsync(ct),
                    "Bridge должен вернуть canonical coach A1 из контекста A2, обрезав обе границы.");
            await tx.CommitAsync(ct);
        }
        await VerifyPlacementAsync(true, Resource2, Coach, Original, permit);
        await VerifyPlacementAsync(true, Resource2, null, Original, permit);
        await VerifyPlacementAsync(false, Resource2, Coach, Original, Guid.NewGuid());
        await VerifyPlacementAsync(false, Resource2, Coach, Guid.NewGuid(), permit);
        await VerifyPlacementAsync(false, Resource1, Coach, Original, permit);
        await VerifyPlacementAsync(false, Coach, Resource2, Original, permit);
        await VerifyPlacementAsync(false, Resource2, Resource2, Original, permit);
        await VerifyPlacementAsync(false, Resource2, BOnly, Original, permit);
        await ExpectBridgeDeniedAsync(BOnly,permit);
        await ExpectBridgeDeniedAsync(Coach,Guid.NewGuid());

        async Task VerifyPlacementAsync(bool expected,Guid court,Guid? coach,Guid admission,Guid permission)
        {
            await using var tx=await c.BeginTransactionAsync(ct);
            await BindBridgeAsync(c,tx,day,ct);
            var pair=new BookingWindow(day.Venue,new(court,0,0),
                coach is { } id ? new ConfirmResource(id,0,0) : null,lo,hi);
            var allowed=await BookingPlacement.MatchesAsync(c,tx,pair,new(1,1,admission,permission),session,ct);
            Require(allowed==expected,"D5 placement must independently validate current scope, session and both types.");
            await tx.RollbackAsync(ct);
        }

        async Task ExpectBridgeDeniedAsync(Guid resource,Guid permission)
        {
            await using var tx=await c.BeginTransactionAsync(ct);
            await BindBridgeAsync(c,tx,day,ct);
            await using var q=Bridge(c,tx,resource,permission,session,lo,hi);
            try { await q.ExecuteNonQueryAsync(ct); }
            catch(PostgresException ex) when(ex.SqlState=="42501") { return; }
            throw new ProofFailure("Bridge выдал результат без exact размещения, Confirm или текущей D1 сессии.");
        }
    }

    private static NpgsqlCommand Bridge(NpgsqlConnection c,NpgsqlTransaction tx,Guid resource,Guid permit,Guid session,
        DateTimeOffset lo,DateTimeOffset hi)
    {
        var q=new NpgsqlCommand("""
            SELECT venue_id,starts_at,ends_at,state FROM migo_d5_bridge.read_occupancy(
                       @resource,tstzrange(@lo,@hi,'[)'),2,1,@admission,@permission,@session)
            """,c,tx);
        q.Parameters.AddWithValue("resource",resource);
        q.Parameters.AddWithValue("lo",lo);
        q.Parameters.AddWithValue("hi",hi);
        q.Parameters.AddWithValue("admission",Original);
        q.Parameters.AddWithValue("permission",permit);
        q.Parameters.AddWithValue("session",session);
        return q;
    }

    private static async Task StartBridgeSessionAsync(NpgsqlConnection c,Guid tenant,Guid session,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await WriteBridgeSessionAsync(c, tx, tenant, session, false, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task WriteBridgeSessionAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid tenant,
        Guid session, bool revoke, CancellationToken ct)
    {
        await OwnerGateAsync(c,tx,tenant,ct);
        await using var q=new NpgsqlCommand(revoke ? """
            UPDATE migo_session_store.verified_session SET revoked_at=pg_catalog.clock_timestamp()
            WHERE (tenant_id,account_id,admission_id,session_id)=(@tenant,@actor,@admission,@session)
            """ : """
            WITH n AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS now)
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            SELECT @tenant,@actor,@admission,@session,n.now,n.now+interval '1 hour' FROM n
            """,c,tx);
        q.Parameters.AddWithValue("tenant",tenant);
        q.Parameters.AddWithValue("actor",Account);
        q.Parameters.AddWithValue("admission",Original);
        q.Parameters.AddWithValue("session",session);
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Не записан точный синтетический факт сессии bridge.");
    }

    private static async Task<DateTime> FreshUntilAsync(NpgsqlConnection c,LocalDay day,long revision,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT valid_until FROM migo_d5_availability.edition
            WHERE (tenant_id,venue_id,revision)=(@tenant,@venue,@revision)
            """,c);
        Site(q,day,revision);
        return await q.ExecuteScalarAsync(ct) is DateTime expiry
            ? expiry : throw new ProofFailure("Не наблюдается точный PostgreSQL срок публикации.");
    }

    private static async Task BindBridgeAsync(NpgsqlConnection c,NpgsqlTransaction tx,LocalDay day,CancellationToken ct)
    {
        Require(await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,new(day.Tenant,Account),VenueSessionAuthority.Durable,ct),
            "Нет D4 tenant/subject scope.");
        await using var q=new NpgsqlCommand("SELECT set_config('migo.d4_venue_id',@venue,true)",c,tx);
        q.Parameters.AddWithValue("venue",day.Venue.ToString("D"));
        await q.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<Guid> GrantAsync(NpgsqlConnection c,LocalDay day,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,day.Tenant,ct);
        var grant=Guid.NewGuid();
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_d4_confirm.venue_permission(tenant_id,principal_id,admission_id,venue_id,permission_id)
            VALUES (@tenant,@subject,@admission,@venue,@id)
            """,c,tx);
        q.Parameters.AddWithValue("tenant",day.Tenant);
        q.Parameters.AddWithValue("venue",day.Venue);
        q.Parameters.AddWithValue("subject",Account);
        q.Parameters.AddWithValue("admission",Original);
        q.Parameters.AddWithValue("id",grant);
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Не выдано отдельное fixture Confirm право.");
        await tx.CommitAsync(ct);
        return grant;
    }

    internal static async Task OwnerGateAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,CancellationToken ct)
    {
        await using(var role=new NpgsqlCommand("SET LOCAL ROLE migo_owner",c,tx))
            await role.ExecuteNonQueryAsync(ct);
        Require(await PostgresVenueAuthority.BindTenantAsync(c,tx,tenant,ct),"Нет scope policy issuer.");
        await using var gate=new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()",c,tx);
        Require(await gate.ExecuteScalarAsync(ct) is true,"Fixture publisher обязан соблюдать тот же D4 tenant gate.");
    }

    internal static async Task ObserveTenantWaitAsync(NpgsqlConnection c,int waiter,int blocker,Task pending,CancellationToken ct)
    {
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q=new NpgsqlCommand("""
            SELECT @blocker=ANY(pg_catalog.pg_blocking_pids(@waiter))
                AND EXISTS(SELECT FROM pg_catalog.pg_locks WHERE pid=@waiter AND NOT granted
                    AND locktype='advisory' AND classid=184161052 AND objsubid=2)
            """,c);
        q.Parameters.AddWithValue("blocker",blocker);
        q.Parameters.AddWithValue("waiter",waiter);
        while(!pending.IsCompleted)
        {
            if(await q.ExecuteScalarAsync(timer.Token) is true)
                return;
            await Task.Delay(12,timer.Token);
        }
        throw new ProofFailure("Нет фактического ожидания writer до COMMIT издателя.");
    }

    internal static async Task<long> LatestAsync(NpgsqlConnection c,LocalDay day,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT max(revision) FROM migo_d5_availability.publication WHERE tenant_id=@tenant AND venue_id=@venue
            """,c);
        q.Parameters.AddWithValue("tenant",day.Tenant);
        q.Parameters.AddWithValue("venue",day.Venue);
        return (long)(await q.ExecuteScalarAsync(ct) ?? throw new ProofFailure("Нет publication."));
    }

    internal static async Task<Counts> SnapshotAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM migo_booking.booking),(SELECT count(*) FROM migo_booking.booking_snapshot),
                   (SELECT count(*) FROM migo_booking.snapshot_requirement),(SELECT count(*) FROM migo_booking.allocation),
                   (SELECT count(*) FROM migo_d4_confirm.receipt)
            """,c);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct),"Не получен независимый снимок.");
        return new(rows.GetInt64(0),rows.GetInt64(1),rows.GetInt64(2),rows.GetInt64(3),rows.GetInt64(4));
    }

    internal static async Task<int> CleanAsync(NpgsqlDataSource writer,string run,CancellationToken ct)
    {
        await using var c=await writer.OpenConnectionAsync(ct);
        return await CleanAsync(c, run, ct);
    }

    internal static async Task<int> CleanAsync(NpgsqlConnection c, string run, CancellationToken ct)
    {
        await PersistentBookingMoveProof.IdentityAsync(c,run,"migo_d4_writer",ct);
        await using var q=new NpgsqlCommand("""
            SELECT NULLIF(current_setting('migo.tenant_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.d4_venue_id',true),'') IS NULL
               AND NULLIF(current_setting('migo.session_subject_id',true),'') IS NULL
               AND NOT EXISTS (SELECT FROM migo_d5_availability.publication)
               AND NOT EXISTS (SELECT FROM migo_d4_confirm.receipt)
               AND NOT EXISTS (SELECT booking_id FROM migo_d5_availability.service_price)
            """,c);
        Require(await q.ExecuteScalarAsync(ct) is true,"Нет чистого raw LOCAL scope на том же writer PID.");
        return c.ProcessID;
    }

    private static ConfirmBookingCommand At(Guid venue,Guid court,DateTimeOffset start,DateTimeOffset end,string key,bool pair) =>
        new(venue,new(court,0,0),pair?new ConfirmResource(Coach,0,0):null,start,end,key);
    private static Guid Id(char family,int id)=>Guid.Parse($"{family}0000000-0000-0000-0000-{id:D12}");
    private static void Site(NpgsqlCommand q,LocalDay day,long revision)
    {
        q.Parameters.AddWithValue("tenant",day.Tenant);
        q.Parameters.AddWithValue("venue",day.Venue);
        q.Parameters.AddWithValue("revision",revision);
    }
    private static void Require(bool ok,string message)
    {
        if(!ok)
            throw new ProofFailure(message);
    }
}

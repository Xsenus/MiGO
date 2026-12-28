using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldEffectsProof;

namespace MiGO.Schedule.ReadProbe;

internal static class EnrolledHoldExecutionProof
{
    private static readonly Guid A=Id(1,1),B=Id(1,2),Venue=Id(2,1),OtherVenue=Id(2,2),Account=Id(3,6),
        Court=Id(3,1),Coach=Id(3,3),Admission=Id(7,6),ASession=Id(5,6),BSession=Id(5,16);
    private const string FirstKey="fixture-enrolled-confirm";

    internal static async Task<int> RunAsync(string path,bool effects=false)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var keys=new string[effects?9:7];
        for(var i=0;i<keys.Length;i++)
        {
            var input=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(input))return 2;
            keys[i]=input!;
        }
        var stage="isolation setup";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(24));
            var ct=budget.Token;
            await using var resolver=PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",keys[0]);
            await using var wa=PersistentBookingMoveProof.Source(socket,"migo_d6b4b_a",keys[1],proveNoReset:true);
            await using var reopened=PersistentBookingMoveProof.Source(socket,"migo_d6b4b_a",keys[1],proveNoReset:true);
            await using var wb=PersistentBookingMoveProof.Source(socket,"migo_d6b4b_b",keys[2],proveNoReset:true);
            await using var prep=PersistentBookingMoveProof.Source(socket,"migo_d6b4_a",keys[3]);
            await using var d4=PersistentBookingMoveProof.Source(socket,"migo_d4_writer",keys[4]);
            await using var revoke=PersistentBookingMoveProof.Source(socket,"migo_d2_revoker_a",keys[5]);
            await using var admin=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",keys[6],maxPool:2);
            await using var owner=await admin.OpenConnectionAsync(ct);
            await using var observer=await admin.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            var writerPid=await CleanAsync(wa,socket.Run,"migo_d6b4b_a",ct);
            var reopenedPid=await CleanAsync(reopened,socket.Run,"migo_d6b4b_a",ct);
            var bPid=await CleanAsync(wb,socket.Run,"migo_d6b4b_b",ct);
            Require(new[]{writerPid,reopenedPid,bPid,owner.ProcessID,observer.ProcessID}.Distinct().Count()==5,
                "Нужны независимые физические PG backends, включая reconcile.");
            var a=new VerifiedVenueCalendarContext("fixture-a",new(ASession,new(A,Account)));
            var b=new VerifiedVenueCalendarContext("fixture-b",new(BSession,new(B,Account)));
            var ea=new StandEnrolledExecutor(resolver,wa);
            var eb=new StandEnrolledExecutor(resolver,wb);
            var recover=new StandEnrolledExecutor(resolver,reopened);
            var aDay=await DayAsync(observer,A,Venue,ct);
            var a2Day=await DayAsync(observer,A,OtherVenue,ct);
            var bDay=await DayAsync(observer,B,Venue,ct);
            await GrantAsync(owner,aDay,ct);
            if(!effects) await GrantAsync(owner,a2Day,ct); // D6B5 pre-recorder proof already issued the exact same synthetic A2 grant.
            await GrantAsync(owner,bDay,ct);
            var first=Target(1);
            var other=Target(2);
            var forcedFailure=Target(4);
            var start=aDay.Start.AddHours(9);
            await SeedAsync(owner,A,first,Court,start,start.AddHours(1),ct);
            await SeedAsync(owner,B,first,Court,start,start.AddHours(1),ct);
            await SeedAsync(owner,A,other,Court,start.AddHours(4),start.AddHours(4.5),ct);
            if(effects)
                await SeedAsync(owner,A,forcedFailure,Court,start.AddMinutes(335),start.AddMinutes(350),ct);
            var initialEffectImage=effects?await ImageEffectsAsync(observer,ct):"";

            stage="conservative SQL barrier and actual actor isolation";
            await PublishAsync(owner,aDay,1,Edition.SplitOpening,ct);
            await PublishAsync(owner,bDay,1,Edition.Normal,ct);
            var before=await ImageAsync(observer,ct);
            var firstShape=await ShapeAsync(observer,A,first,ct);
            await using(var c=await wa.OpenConnectionAsync(ct))
            await using(var tx=await c.BeginTransactionAsync(ct))
            {
                Require(await StandEnrolledExecutor.BindLeaseAsync(c,tx,a,first,false,ct),"Нет синтетического tenant lock.");
                Require(await StandEnrolledAvailability.CheckExecutionAsync(c,tx,A,first,ct) is
                    {Phase:EnrolledAvailabilityPhase.Eligible,Revision:1},"Обычный D5 должен принять смежные openings.");
                Require(!await StandEnrolledExecutor.ApplyAsync(c,tx,FirstKey,1,ct),
                    "Узкий SQL guard намеренно не принимает окно, покрытое двумя смежными openings.");
            }
            await PublishAsync(owner,aDay,2,Edition.Normal,ct);
            await using(var c=await wa.OpenConnectionAsync(ct))
            await using(var tx=await c.BeginTransactionAsync(ct))
            {
                Require(await StandEnrolledExecutor.BindLeaseAsync(c,tx,a,first,false,ct),"Нет tenant lock для положительной ревизии.");
                await PostgresLedgerInsert.LockAsync(c,tx,A,[Court,Coach],ct);
                Require(await StandEnrolledExecutor.ApplyAsync(c,tx,FirstKey,2,ct)&&
                        await StandEnrolledExecutor.PendingAsync(c,tx,FirstKey,ct)&&await ImageAsync(observer,ct)==before,
                    "До supersession тот же raw scope/key на открытой ревизии должен получить фактический pending effect.");
                await tx.RollbackAsync(ct);
            }
            Require(await NoWitnessAsync(observer,ct)&&await ImageAsync(observer,ct)==before,
                "Контроль открытой ревизии должен целиком откатиться.");
            await PublishAsync(owner,aDay,3,Edition.Closed,ct);
            await RequireRawDenied(wa,a,first,FirstKey,3,ct);
            await RequireRawDenied(wa,a,first,FirstKey,2,ct); // Был реальный SQL success, изменилось лишь опубликованное правило.
            await RequireRawDenied(wa,a,first with {Venue=OtherVenue},FirstKey,3,ct);
            Require(await ea.ExecuteAsync(b,first,FirstKey,ct)==EnrolledExecution.Denied &&
                    await ea.ExecuteAsync(a,first,FirstKey,ct)==EnrolledExecution.PolicyDenied,"Closed или чужой клуб не должны записаться.");
            await RawPrivilegesAsync(wa,prep,d4,a,first,ct,effects);
            Require(await ImageAsync(observer,ct)==before&&(!effects||await ImageEffectsAsync(observer,ct)==initialEffectImage),
                "Нет эффектов закрытия, split openings или запрещённого raw.");
            Console.WriteLine("Enrolled executor D6B4B: general D5 accepts split openings, private DB guard denies conservatively; same raw open revision passes pending then cannot write once a newer closed edition is published; wrong scope and raw DML/old roles denied.");

            stage="exact in-place, same XID, authorized replay and reconcile";
            await PublishAsync(owner,aDay,4,Edition.Normal,ct);
            var pending=false;
            Task<EnrolledExecution>? competing=null;
            var committed=await ea.ExecuteAsync(a,first,FirstKey,ct,async (attempt,token)=>
            {
                Require(!pending&&attempt.BackendPid==writerPid&&await ImageAsync(observer,token)==before
                        &&(!effects||await ImageEffectsAsync(observer,token)==initialEffectImage),
                    "Same-XID pending root/pair/receipt не должны быть видны независимому backend.");
                pending=true;
                competing=recover.ExecuteAsync(a,first,FirstKey,token);
                await EnrolledHoldPrepareProof.WaitLockAsync(observer,reopenedPid,writerPid,A,competing,token,rowWait:false);
            });
            Require(pending&&committed==EnrolledExecution.Committed && competing is not null &&
                    await competing==EnrolledExecution.Replayed && await NoWitnessAsync(observer,ct) &&
                    await ShapeAsync(observer,A,first,ct)==firstShape &&
                    await OutcomeAsync(observer,A,first,ct)==new Outcome("confirmed",2,1,4),
                "Только original IDs/snapshot pair и ровно одна durable квитанция в текущей policy.");
            Require(await eb.ExecuteAsync(b,first,FirstKey,ct)==EnrolledExecution.Committed &&
                    await OutcomeAsync(observer,B,first,ct)==new Outcome("confirmed",2,1,1),
                "Клуб B может отдельно подтвердить совпадающие local IDs и ключ.");
            if(effects)
            {
                var a2=RecoveredA2Target; // Это настоящий still-held root, на котором до recorder совершился отказ 23503.
                Require(await CountAsync(observer,A,first,ct)==(1,1)&&await CountAsync(observer,B,first,ct)==(1,1)&&
                        await CountAsync(observer,A,other,ct)==(0,0)&&await CountAsync(observer,A,a2,ct)==(0,0),
                    "Требуется по exact audit/outbox на committed A/B и ноль на ещё held целях.");
                Require(await ea.ExecuteAsync(a,a2,"fixture-d6b5-confirm-a2",ct)==EnrolledExecution.Committed &&
                        await OutcomeAsync(observer,A,a2,ct)==new Outcome("confirmed",2,1,1) &&
                        await CountAsync(observer,A,a2,ct)==(1,1) && await NoWitnessAsync(observer,ct),
                    "До A1 negative должен существовать реальный отдельно авторизованный A2 audit/outbox.");
                Console.WriteLine("Enrolled effects D6B5: exact audit/outbox in existing same-XID witness; invisible before commit; actual same-key waiter creates no duplicate; independent live A2 promotion has one audit and one outbox, held target has none.");
            }
            var after=await ImageAsync(observer,ct);
            var committedEffects=effects?await ImageEffectsAsync(observer,ct):"";
            var alternativeSession=Id(5,78);
            _=await IssueSessionAsync(owner,alternativeSession,shortLived:false,ct);
            var alternative=a with {Session=new(alternativeSession,new(A,Account))};
            await PublishAsync(owner,aDay,5,Edition.Closed,ct);
            Require(await recover.ReconcileAsync(a,first,FirstKey,ct)==EnrolledExecution.Replayed &&
                    await recover.ReconcileAsync(alternative,first,FirstKey,ct)==EnrolledExecution.Replayed &&
                    await ea.ExecuteAsync(a,first,FirstKey,ct)==EnrolledExecution.Replayed &&
                    await ea.ExecuteAsync(a,other,FirstKey,ct)==EnrolledExecution.Denied &&
                    await recover.ReconcileAsync(a,other,FirstKey,ct)==EnrolledExecution.Indeterminate &&
                    await ea.ExecuteAsync(a,first,FirstKey+"-new",ct)==EnrolledExecution.Denied &&
                    await ImageAsync(observer,ct)==after,
                "Новая closed policy не переписывает готовый exact result; чужое намерение или новый key не дают нового эффекта.");
            await NoOldReceiptVisibilityAsync(d4,b,first,ct);
            var ordinary=new PostgresBookingConfirm(resolver,d4,ConfirmAvailabilityMode.D6CompanionOnly);
            var originalD4=new ConfirmBookingCommand(Venue,new(Court,0,0),null,start.AddHours(7),start.AddHours(7.5),FirstKey);
            Require(await ordinary.ReconcileAsync(b,originalD4,ct) is {Phase:ConfirmBookingPhase.MissingReceipt} &&
                    await ordinary.ConfirmObservedAsync(b,originalD4,ct) is {Phase:ConfirmBookingPhase.Committed,Result.Receipt:not null},
                "Старый D4 на same key использует своё пространство, не enrolled receipt.");
            Console.WriteLine("Enrolled executor D6B4B: in-place exact pair/receipt in one XID; actual same-key contender waits on tenant then replays; independent PG reconciliation with another live session of same admission has no effect; B and ordinary D4 namespace separate.");
            if(effects)
            {
                await VerifyObserversAsync(socket,keys[7],keys[8],ct);
                Require(await ImageEffectsAsync(observer,ct)==committedEffects,
                    "Replay, reconcile и legitimate ordinary D4 не должны дописывать enrolled effects.");
                Console.WriteLine("Enrolled effects D6B5: independent raw observers see only their A1/B1 narrow metadata, not existing cross-tenant/A2 effects, empty scope or booking IDs; legacy D4 and replay leave both images unchanged.");
            }

            stage="late session authority and real deferred TTL rejection";
            await PublishAsync(owner,aDay,6,Edition.Normal,ct);
            var later=await ImageAsync(observer,ct);
            await RebindDeniedAsync(wa,observer,a,alternative,other,later,ct);
            if(effects) Require(await ImageEffectsAsync(observer,ct)==committedEffects,"Rebind rollback изменил effects.");
            Require(await NoWitnessAsync(observer,ct) &&
                    await recover.ReconcileAsync(alternative,other,"fixture-pending-rebind",ct)==EnrolledExecution.Indeterminate,
                "Подмена незавершённой сессии не оставила квитанции или scoped witness.");
            var shortSession=Id(5,77);
            var sessionDeadline=await IssueSessionAsync(owner,shortSession,shortLived:true,ct);
            var afterEffects=false;
            var late=await ea.ExecuteAsync(a with {Session=new(shortSession,new(A,Account))},other,"fixture-session-ttl",ct,
                async (pendingWrite,token)=>
            {
                Require(!afterEffects&&pendingWrite.BackendPid==writerPid&&await ImageAsync(observer,token)==later,
                    "Нужно настоящее same-XID ожидание после записи всех эффектов.");
                afterEffects=true;
                await WaitExpiryAsync(observer,sessionDeadline,token);
            });
            Require(afterEffects&&late==EnrolledExecution.RolledBack&&await NoWitnessAsync(observer,ct)&&await ImageAsync(observer,ct)==later&&
                    (!effects||await ImageEffectsAsync(observer,ct)==committedEffects)&&
                    await recover.ReconcileAsync(a,other,"fixture-session-ttl",ct)==EnrolledExecution.Indeterminate,
                "При поздней потере D1 сессии не должно остаться пары, receipt или смены state.");
            var shortHold=Target(3);
            var holdDeadline=await SeedAsync(owner,A,shortHold,Court,start.AddHours(6),start.AddHours(6.25),ct,
                TimeSpan.FromMilliseconds(1750));
            var beforeRaw=await ImageAsync(observer,ct);
            const string rawKey="fixture-deferred-late";
            await using(var c=await wa.OpenConnectionAsync(ct))
            await using(var tx=await c.BeginTransactionAsync(ct))
            {
                Require(await StandEnrolledExecutor.BindLeaseAsync(c,tx,a,shortHold,false,ct),"Нет raw tenant lock.");
                await PostgresLedgerInsert.LockAsync(c,tx,A,[Court,Coach],ct);
                Require(await StandEnrolledExecutor.ApplyAsync(c,tx,rawKey,6,ct) &&
                        await StandEnrolledExecutor.PendingAsync(c,tx,rawKey,ct) &&
                        await ImageAsync(observer,ct)==beforeRaw,"До позднего отказа должны существовать все pending SQL эффекты.");
                await WaitExpiryAsync(observer,holdDeadline,ct);
                try
                {
                    await tx.CommitAsync(ct); // Намеренно не вызываем explicit precommit probe после expiry.
                    throw new ProofFailure("Deferred DB guard пропустил истёкший hold.");
                }
                catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.CheckViolation&&ex.ConstraintName=="d6b4b_precommit") { }
            }
            Require(await ImageAsync(observer,ct)==beforeRaw&&await NoWitnessAsync(observer,ct)&&
                    (!effects||await ImageEffectsAsync(observer,ct)==committedEffects)&&await recover.ReconcileAsync(a,shortHold,rawKey,ct)==EnrolledExecution.Indeterminate,
                "Подтверждённый отказ DB COMMIT не оставляет эффектов.");
            Console.WriteLine("Enrolled executor D6B4B: pending DML cannot rebind to another live D1 session of same admission; explicit and deferred checks deny. Late session/hold TTL roll back all effects; no retained witness, receipt or history change.");

            if(effects)
            {
                stage="D6B5 deferred fixture constraint after all effects";
                await using var c=await wa.OpenConnectionAsync(ct);
                await using var tx=await c.BeginTransactionAsync(ct);
                Require(await StandEnrolledExecutor.BindLeaseAsync(c,tx,a,forcedFailure,false,ct),"Нет tenant lock для deferred fixture.");
                await PostgresLedgerInsert.LockAsync(c,tx,A,[Court,Coach],ct);
                Require(await StandEnrolledExecutor.ApplyAsync(c,tx,"fixture-d6b5-fault",6,ct)&&
                        await StandEnrolledExecutor.PendingAsync(c,tx,"fixture-d6b5-fault",ct)&&
                        await ImageAsync(observer,ct)==beforeRaw&&await ImageEffectsAsync(observer,ct)==committedEffects,
                    "Перед самим deferred fault должны существовать exact pending ledger, receipt, audit и outbox.");
                try
                {
                    await tx.CommitAsync(ct);
                    throw new ProofFailure("Не сработал отдельный fixture constraint после pending effects.");
                }
                catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.CheckViolation&&
                                                   ex.ConstraintName=="d6b5_fixture_outbox_reject") { }
                Require(await ImageAsync(observer,ct)==beforeRaw&&await ImageEffectsAsync(observer,ct)==committedEffects&&
                        await NoWitnessAsync(observer,ct),"Deferred constraint оставил часть книги или след аудита/outbox.");
                Console.WriteLine("Enrolled effects D6B5: rebind/session TTL/hold TTL and a distinct deferred outbox constraint after all same-XID pending effects leave exactly the previous immutable audit/outbox and ledger/receipt images.");
            }

            stage="tenant ordered revoke and exact cleanup";
            await using(var c=await revoke.OpenConnectionAsync(ct))
            await using(var tx=await c.BeginTransactionAsync(ct))
            {
                Require(await PostgresVenueAuthority.BindTenantAsync(c,tx,A,ct),"Нет scoped revoke.");
                await using var q=new NpgsqlCommand("SELECT migo_d2_control.revoke_current('admission',@account,@admission)",c,tx);
                q.Parameters.AddWithValue("account",Account);q.Parameters.AddWithValue("admission",Admission);
                Require(await q.ExecuteScalarAsync(ct)is true,"Нужен реальный revoke D1.");
                var wait=ea.ExecuteAsync(a,first,FirstKey,ct);
                await EnrolledHoldPrepareProof.WaitLockAsync(observer,writerPid,c.ProcessID,A,wait,ct,rowWait:false);
                await tx.CommitAsync(ct);
                Require(await wait==EnrolledExecution.Denied,"Даже exact replay должен заново проверить committed revoke.");
            }
            Require(await recover.ReconcileAsync(a,first,FirstKey,ct)==EnrolledExecution.Indeterminate &&
                    await ea.ExecuteAsync(a,other,"fixture-after-revoke",ct)==EnrolledExecution.Denied &&
                    await eb.ReconcileAsync(b,first,FirstKey,ct)==EnrolledExecution.Replayed &&
                    await ImageAsync(observer,ct)==beforeRaw&&await NoWitnessAsync(observer,ct)&&
                    (!effects||await ImageEffectsAsync(observer,ct)==committedEffects)&&
                    await CleanAsync(wa,socket.Run,"migo_d6b4b_a",ct)==writerPid &&
                    await CleanAsync(reopened,socket.Run,"migo_d6b4b_a",ct)==reopenedPid,
                "Не раскрываем результат после отзыва, B независимо и прежние leases очищены.");
            Console.WriteLine("Enrolled executor D6B4B: native revoke-first wait denies prior receipt and new effect under old admission; B remains authorized and same physical leases are clean.");
            if(effects)
            {
                Console.WriteLine("Enrolled effects D6B5: actual revoke-first and foreign held scope create no row; successful audit and outbox remain immutable and undispatched.");
                stage="seed independent D6B6 held target";
                await SeedAsync(owner,B,Target(86),Court,bDay.Start.AddHours(11.25),bDay.Start.AddHours(11.75),ct);
            }
            return 0;
        }
        catch(Exception e)
        {
            var safe=e is ProofFailure?e.Message:e is PostgresException pg?$"{pg.SqlState}/{pg.ConstraintName}":e.GetType().Name;
            Console.Error.WriteLine($"Enrolled executor D6B4B runtime: {stage}: {safe}");
            return 1;
        }
    }

    internal static async Task<int> RunRestoreAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var keys=new string[6];
        for(var i=0;i<keys.Length;i++)
        {
            var input=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(input))return 2;
            keys[i]=input!;
        }
        const string freshKey="fixture-d6b6-new-effect";
        var stage="fresh roles and independent PIDs";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(14));
            var ct=budget.Token;
            await using var resolver=PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",keys[0]);
            await using var wa=PersistentBookingMoveProof.Source(socket,"migo_d6b4b_a",keys[1],proveNoReset:true);
            await using var wb=PersistentBookingMoveProof.Source(socket,"migo_d6b4b_b",keys[2],proveNoReset:true);
            await using var admin=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",keys[5]);
            await using var observer=await admin.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            var pidA=await CleanAsync(wa,socket.Run,"migo_d6b4b_a",ct);
            var pidB=await CleanAsync(wb,socket.Run,"migo_d6b4b_b",ct);
            Require(new[]{pidA,pidB,observer.ProcessID}.Distinct().Count()==3,"Нужны независимые restore backends.");
            var a=new VerifiedVenueCalendarContext("fixture-a",new(ASession,new(A,Account)));
            var b=new VerifiedVenueCalendarContext("fixture-b",new(BSession,new(B,Account)));
            var recoveredA=new StandEnrolledExecutor(resolver,wa);
            var recoveredB=new StandEnrolledExecutor(resolver,wb);
            var first=Target(1);
            var fresh=Target(86);
            var before=await ImageAsync(observer,ct);
            var effects=await ImageEffectsAsync(observer,ct);
            var shape=await ShapeAsync(observer,B,fresh,ct);
            Require(await OutcomeAsync(observer,B,first,ct)==new Outcome("confirmed",2,1,1) &&
                    await CountAsync(observer,B,first,ct)==(1,1) && await CountAsync(observer,B,fresh,ct)==(0,0),
                "Нет отличимых восстановленных confirmed и independent held целей.");
            await VerifyObserversAsync(socket,keys[3],keys[4],ct);
            await using(var reader=await wb.OpenConnectionAsync(ct))
            {
                await PrivilegeDenied(reader,"INSERT INTO migo_d6b5_effect.outbox_event(tenant_id) SELECT NULL::uuid WHERE false",ct);
                await PrivilegeDenied(reader,"SELECT migo_d6b5_effect.pending_same_xid()",ct);
                await using var tx=await reader.BeginTransactionAsync(ct);
                Require(reader.ProcessID==pidB && await StandEnrolledExecutor.BindLeaseAsync(reader,tx,b,first,true,ct),
                    "Нет отдельного read-only scoped lease.");
                await using var q=new NpgsqlCommand("SELECT current_setting('transaction_read_only')='on'",reader,tx);
                Require(await q.ExecuteScalarAsync(ct)is true && await StandEnrolledExecutor.LookupAsync(reader,tx,FirstKey,ct)==2,
                    "Ожидается реально read-only lookup существующей квитанции.");
            }

            stage="restore reconcile without effect or permission fallback";
            Require(await recoveredB.ReconcileAsync(b,first,FirstKey,ct)==EnrolledExecution.Replayed &&
                    await recoveredB.ReconcileAsync(b,fresh,"fixture-d6b6-unknown-only",ct)==EnrolledExecution.Indeterminate &&
                    await recoveredA.ReconcileAsync(a,first,FirstKey,ct)==EnrolledExecution.Indeterminate &&
                    await recoveredA.ExecuteAsync(a,first,FirstKey,ct)==EnrolledExecution.Denied &&
                    await recoveredA.ExecuteAsync(a,Target(2),freshKey,ct)==EnrolledExecution.Denied &&
                    await recoveredB.ReconcileAsync(a,first,FirstKey,ct)==EnrolledExecution.Indeterminate &&
                    await ImageAsync(observer,ct)==before && await ImageEffectsAsync(observer,ct)==effects &&
                    await NoWitnessAsync(observer,ct) && await CleanAsync(wb,socket.Run,"migo_d6b4b_b",ct)==pidB,
                "Reconcile не должен раскрыть отозванную/чужую квитанцию или создать эффект для неизвестного.");
            Console.WriteLine("Enrolled restore D6B6: fresh physical backends and actual READ ONLY lookup; exact B reconciliation without writes; committed A revoke still denies old receipt and held transition; missing outcome remains unknown.");

            stage="one separately commanded unrelated effect";
            var observed=false;
            Require(await recoveredB.ExecuteAsync(b,fresh,freshKey,ct,async (attempt,token)=>
                {
                    Require(attempt.BackendPid==pidB && await ImageAsync(observer,token)==before &&
                            await ImageEffectsAsync(observer,token)==effects,"Independent backend saw pending effects.");
                    observed=true;
                })==EnrolledExecution.Committed && observed &&
                await OutcomeAsync(observer,B,fresh,ct)==new Outcome("confirmed",2,1,1) &&
                await ShapeAsync(observer,B,fresh,ct)==shape && await CountAsync(observer,B,fresh,ct)==(1,1),
                "Только отдельно заданная новая команда B должна произвести один exact набор.");
            var after=await ImageAsync(observer,ct);
            var afterEffects=await ImageEffectsAsync(observer,ct);
            Require(after!=before && afterEffects!=effects &&
                    await recoveredB.ExecuteAsync(b,fresh,freshKey,ct)==EnrolledExecution.Replayed &&
                    await recoveredB.ReconcileAsync(b,fresh,freshKey,ct)==EnrolledExecution.Replayed &&
                    await ImageAsync(observer,ct)==after && await ImageEffectsAsync(observer,ct)==afterEffects &&
                    await NoWitnessAsync(observer,ct) && await CleanAsync(wb,socket.Run,"migo_d6b4b_b",ct)==pidB,
                "Повтор новой команды не меняет pending, историю или scoped lease.");
            Console.WriteLine("Enrolled restore D6B6: unrelated held B pair promoted once in place; exactly one new receipt/audit/outbox; same-key replay and re-reconcile changed nothing; no dispatch.");
            return 0;
        }
        catch(Exception e)
        {
            var safe=e is ProofFailure?e.Message:e is PostgresException pg?$"{pg.SqlState}/{pg.ConstraintName}":e.GetType().Name;
            Console.Error.WriteLine($"Enrolled restore D6B6 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task RequireRawDenied(NpgsqlDataSource source,VerifiedVenueCalendarContext context,
        HolderTarget h,string key,long revision,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        Require(await StandEnrolledExecutor.BindLeaseAsync(c,tx,context,h,false,ct),"Нет tenant lock у trusted raw fixture actor.");
        await PostgresLedgerInsert.LockAsync(c,tx,context.Session.Scope.TenantId,[Court,Coach],ct);
        Require(!await StandEnrolledExecutor.ApplyAsync(c,tx,key,revision,ct),"Raw executor пропустил closed/stale/foreign target.");
    }

    private static async Task RawPrivilegesAsync(NpgsqlDataSource newSource,NpgsqlDataSource prepare,NpgsqlDataSource d4,
        VerifiedVenueCalendarContext context,HolderTarget target,CancellationToken ct,bool effects)
    {
        await using(var actor=await newSource.OpenConnectionAsync(ct))
        {
            await PrivilegeDenied(actor,"SET ROLE migo_d6b4b_write_guard",ct);
            await PrivilegeDenied(actor,"UPDATE migo_booking.booking SET state='confirmed' WHERE false",ct);
            await PrivilegeDenied(actor,"SELECT session_mark FROM migo_d6b4b_exec.pending_scope",ct);
            await PrivilegeDenied(actor,"INSERT INTO migo_d4_confirm.receipt(tenant_id) SELECT NULL::uuid WHERE false",ct);
            if(effects)
            {
                await PrivilegeDenied(actor,"SELECT event_version FROM migo_d6b5_effect.audit_transition",ct);
                await PrivilegeDenied(actor,"INSERT INTO migo_d6b5_effect.outbox_event(tenant_id) SELECT NULL::uuid WHERE false",ct);
                await PrivilegeDenied(actor,"SELECT migo_d6b5_effect.pending_same_xid()",ct);
            }
        }
        await using(var read=await prepare.OpenConnectionAsync(ct))
            await PrivilegeDenied(read,"SELECT migo_d6b4b_exec.apply('fixture-old-prepare',2)",ct);
        await using var w=await d4.OpenConnectionAsync(ct);
        await using var tx=await w.BeginTransactionAsync(ct);
        Require(await PostgresVenueAuthority.BindAccessScopeAsync(w,tx,context.Session.Scope,VenueSessionAuthority.Durable,ct),
            "Нет текущей A области обычного D4.");
        await using(var bind=new NpgsqlCommand("SELECT set_config('migo.d4_venue_id',@venue,true)",w,tx))
        {
            bind.Parameters.AddWithValue("venue",target.Venue.ToString("D"));
            await bind.ExecuteNonQueryAsync(ct);
        }
        await using var bad=new NpgsqlCommand("""
            INSERT INTO migo_d4_confirm.receipt(tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id)
            VALUES (@tenant,@account,'promote_enrolled_hold','fixture-d4-forged',sha256('fixture'::bytea),@venue,@booking,@snapshot)
            """,w,tx);
        bad.Parameters.AddWithValue("tenant",A);bad.Parameters.AddWithValue("account",Account);
        bad.Parameters.AddWithValue("venue",target.Venue);bad.Parameters.AddWithValue("booking",target.Booking);
        bad.Parameters.AddWithValue("snapshot",target.Snapshot);
        try { await bad.ExecuteNonQueryAsync(ct); }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.InsufficientPrivilege) { return; }
        throw new ProofFailure("Старый D4 raw actor смог писать другую операцию.");
    }

    private static async Task NoOldReceiptVisibilityAsync(NpgsqlDataSource source,VerifiedVenueCalendarContext context,
        HolderTarget target,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        Require(await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,context.Session.Scope,VenueSessionAuthority.Durable,ct),
            "Нет исходного scoped LOGIN D4 для raw чтения.");
        await using var q=new NpgsqlCommand("""
            SELECT count(operation) FROM migo_d4_confirm.receipt
            WHERE operation='promote_enrolled_hold' AND booking_id=@booking
            """,c,tx);
        q.Parameters.AddWithValue("booking",target.Booking);
        await using(var scope=new NpgsqlCommand("SELECT set_config('migo.d4_venue_id',@venue,true)",c,tx))
        {
            scope.Parameters.AddWithValue("venue",target.Venue.ToString("D"));
            await scope.ExecuteNonQueryAsync(ct);
        }
        Require(await q.ExecuteScalarAsync(ct)is 0L,"Обычный raw D4 не должен видеть новую already committed операцию.");
    }

    private static async Task PrivilegeDenied(NpgsqlConnection c,string sql,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await using var q=new NpgsqlCommand(sql,c,tx);
        try { await q.ExecuteNonQueryAsync(ct); }
        catch(PostgresException e) when(e.SqlState==PostgresErrorCodes.InsufficientPrivilege) { return; }
        throw new ProofFailure("Raw actor получил неположенное право.");
    }

    private static async Task RebindDeniedAsync(NpgsqlDataSource source,NpgsqlConnection observer,
        VerifiedVenueCalendarContext initial,VerifiedVenueCalendarContext alternative,HolderTarget target,
        string before,CancellationToken ct)
    {
        const string key="fixture-pending-rebind";
        await using var c=await source.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        Require(await StandEnrolledExecutor.BindLeaseAsync(c,tx,initial,target,false,ct),"Нет scoped lease для rebind negative.");
        await PostgresLedgerInsert.LockAsync(c,tx,A,[Court,Coach],ct);
        Require(await StandEnrolledExecutor.ApplyAsync(c,tx,key,6,ct)&&await StandEnrolledExecutor.PendingAsync(c,tx,key,ct)&&
            await ImageAsync(observer,ct)==before,"Нужны все действительные pending SQL эффекты исходной сессии.");
        // Воспроизводим только разрешённую синтетическую смену тестового session selection в том же lease.
        // Этот новый session допустим для независимого read-only Replay уже совершённой другой exact операции.
        await StandEnrolledAvailability.BindTargetAsync(c,tx,alternative,target,ct,execute:true);
        Require(!await StandEnrolledExecutor.PendingAsync(c,tx,key,ct),
            "Нельзя заменить исходную текущую сессию во время незавершённого COMMIT.");
        try
        {
            await tx.CommitAsync(ct);
            throw new ProofFailure("Deferred guard позволил COMMIT после подмены живой сессии.");
        }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.CheckViolation&&ex.ConstraintName=="d6b4b_precommit") { }
        Require(await ImageAsync(observer,ct)==before,"Независимый снимок после смены сессии должен остаться неизменным.");
    }

    private static async Task<bool> NoWitnessAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT NOT EXISTS(SELECT FROM migo_d6b4b_exec.pending_scope)",c);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static async Task<DateTimeOffset> IssueSessionAsync(NpgsqlConnection c,Guid session,bool shortLived,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,A,ct);
        await using var q=new NpgsqlCommand("""
            WITH n AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() now)
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            SELECT @tenant,@account,@admission,@session,n.now,n.now+@seconds*interval '1 millisecond' FROM n RETURNING expires_at
            """,c,tx);
        q.Parameters.AddWithValue("tenant",A);q.Parameters.AddWithValue("account",Account);
        q.Parameters.AddWithValue("admission",Admission);q.Parameters.AddWithValue("session",session);
        q.Parameters.AddWithValue("seconds",shortLived?1750:3600000);
        var until=await q.ExecuteScalarAsync(ct) is DateTime db?new DateTimeOffset(db):throw new ProofFailure("Нет срока живой D1 сессии.");
        await tx.CommitAsync(ct);
        return until;
    }

    private sealed record Outcome(string State,long Allocations,long Receipts,long Revision);
    private static async Task<Outcome> OutcomeAsync(NpgsqlConnection c,Guid tenant,HolderTarget target,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT b.state,(SELECT count(*) FROM migo_booking.allocation a
                     WHERE (a.tenant_id,a.booking_id,a.snapshot_id)=(b.tenant_id,b.id,b.current_snapshot_id) AND a.state='confirmed'),
                   (SELECT count(*) FROM migo_d4_confirm.receipt r
                     WHERE (r.tenant_id,r.booking_id,r.snapshot_id,r.principal_id,r.operation)=
                     (b.tenant_id,b.id,b.current_snapshot_id,b.holder_account_id,'promote_enrolled_hold')),
                   (SELECT r.enrolled_policy_revision FROM migo_d4_confirm.receipt r
                     WHERE (r.tenant_id,r.booking_id)=(b.tenant_id,b.id))
            FROM migo_booking.booking b WHERE (b.tenant_id,b.id,b.current_snapshot_id)=(@tenant,@booking,@snapshot)
            """,c);
        Bind(q,tenant,target);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct)&&!rows.IsDBNull(3),"Не получен точный durable result.");
        return new(rows.GetString(0),rows.GetInt64(1),rows.GetInt64(2),rows.GetInt64(3));
    }

    private static async Task<string> ShapeAsync(NpgsqlConnection c,Guid tenant,HolderTarget target,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT jsonb_build_array(
              (SELECT to_jsonb(b)-ARRAY['state','allocation_state','promoted_at','promotion_receipt_booking_id','enrolled_promotion_booking_id']
                   FROM migo_booking.booking b WHERE (b.tenant_id,b.id,b.current_snapshot_id)=(@tenant,@booking,@snapshot)),
              (SELECT to_jsonb(s) FROM migo_booking.booking_snapshot s WHERE (s.tenant_id,s.booking_id,s.id)=(@tenant,@booking,@snapshot)),
              (SELECT jsonb_agg(to_jsonb(r) ORDER BY id) FROM migo_booking.snapshot_requirement r
                   WHERE (r.tenant_id,r.booking_id,r.snapshot_id)=(@tenant,@booking,@snapshot)),
              (SELECT jsonb_agg(to_jsonb(a)-'state' ORDER BY id) FROM migo_booking.allocation a
                   WHERE (a.tenant_id,a.booking_id,a.snapshot_id)=(@tenant,@booking,@snapshot)))::text
            """,c);
        Bind(q,tenant,target);
        return await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Нет независимой формы immutable пары.");
    }

    private static void Bind(NpgsqlCommand q,Guid tenant,HolderTarget h)
    {
        q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("booking",h.Booking);
        q.Parameters.AddWithValue("snapshot",h.Snapshot);
    }

    private static async Task<int> CleanAsync(NpgsqlDataSource source,string run,string role,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c,run,role,ct);
        await using var q=new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT FROM unnest(ARRAY['migo.tenant_id','migo.session_subject_id','migo.d6b4b_venue_id',
                    'migo.d6b4b_booking_id','migo.d6b4b_snapshot_id','migo.d6b4b_session_id']) name
                WHERE nullif(current_setting(name,true),'') IS NOT NULL)
            AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory' AND classid IN (184161052,184161053))
            """,c);
        Require(await q.ExecuteScalarAsync(ct)is true,"Physical lease оставил scoped context или lock.");
        return c.ProcessID;
    }

    private static HolderTarget Target(int item)=>new(Venue,Id(8,item),Id(9,item));
    private static Guid Id(int family,int id)=>Guid.Parse($"{family}0000000-0000-0000-0000-{id:D12}");
    private static void Require(bool ok,string message){if(!ok)throw new ProofFailure(message);}
}

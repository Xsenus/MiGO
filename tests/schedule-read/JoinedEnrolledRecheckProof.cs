using System.Data;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;
using NpgsqlTypes;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

internal static class JoinedEnrolledRecheckProof
{
    private static readonly Guid A=Id(1,1), B=Id(1,2), A1=Id(2,1), A2=Id(2,2), Court=Id(3,1),
        A2Court=Id(3,2),Coach=Id(3,3),Holder=Id(3,6),HolderAdmission=Id(7,6),HolderSession=Id(5,6);
    private const int Pad=60;

    private readonly record struct Demand(Guid Venue,Guid? Court,Guid? Coach,
        DateTimeOffset CourtLo,DateTimeOffset CourtHi,DateTimeOffset CoachLo,DateTimeOffset CoachHi);
    private sealed record Principal(VerifiedVenueCalendarContext Context,Guid Admission);

    internal static async Task<int> RunAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var passwords=new string[5];
        for(var i=0;i<passwords.Length;i++)
        {
            var s=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(s))return 2;
            passwords[i]=s!;
        }
        var stage="fixture/setup";
        void Mark(string name)
        {
            stage=name;
            Console.Error.WriteLine($"Enrolled observation D6C2 stage: {name}");
        }
        try
        {
            Mark(stage);
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct=budget.Token;
            await using var resolver=PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",passwords[0]);
            await using var sa=PersistentBookingMoveProof.Source(socket,"migo_d6c2_a",passwords[1],proveNoReset:true);
            await using var sb=PersistentBookingMoveProof.Source(socket,"migo_d6c2_b",passwords[2],proveNoReset:true);
            await using var d4=PersistentBookingMoveProof.Source(socket,"migo_d4_writer",passwords[3]);
            await using var admin=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",passwords[4],maxPool:2);
            await using var owner=await admin.OpenConnectionAsync(ct);
            await using var observer=await admin.OpenConnectionAsync(ct);
            await using var ca=await sa.OpenConnectionAsync(ct);
            await using var cb=await sb.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(ca,socket.Run,"migo_d6c2_a",ct);
            await PersistentBookingMoveProof.IdentityAsync(cb,socket.Run,"migo_d6c2_b",ct);
            Require(new[]{owner.ProcessID,observer.ProcessID,ca.ProcessID,cb.ProcessID}.Distinct().Count()==4,
                "Нужны реальные отдельные backend.");

            var a=new Principal(new("fixture-a",new(Id(5,91),new(A,Id(3,91)))),Id(7,91));
            var b=new Principal(new("fixture-b",new(Id(5,92),new(B,Id(3,91)))),Id(7,91));
            var confirmOnly=new Principal(new("fixture-a",new(Id(5,93),new(A,Id(3,92)))),Id(7,92));
            foreach(var principal in new[]{a,b,confirmOnly})
                Require(await PostgresVenueAuthority.MatchesRouteAsync(resolver,principal.Context,ct),
                    "Нужен действующий реальный route каждого участника.");
            await SeedPrincipalAsync(owner,a,[A1,A2],hold:true,ct);
            await SeedPrincipalAsync(owner,b,[A1],hold:true,ct);
            await SeedPrincipalAsync(owner,confirmOnly,[A1],hold:false,ct);
            var own=new VerifiedVenueCalendarContext("fixture-a",new(HolderSession,new(A,Holder)));
            await using(var tx=await owner.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(owner,tx,A,ct);
                await using var q=new NpgsqlCommand("""
                    INSERT INTO migo_d6b2_fixture.permit(tenant_id,account_id,admission_id,venue_id)
                    VALUES (@tenant,@subject,@admission,@venue)
                    """,owner,tx);
                AddIds(q,own.Session.Scope,HolderAdmission,A1);
                Require(await q.ExecuteNonQueryAsync(ct)==1,"У прежнего владельца нужен отдельный Hold permit.");
                await tx.CommitAsync(ct);
            }
            var dayA=await DayAsync(observer,A,A1,ct);
            var dayA2=await DayAsync(observer,A,A2,ct);
            var dayB=await DayAsync(observer,B,A1,ct);
            await PublishAsync(owner,dayA,1,Edition.Normal,ct);
            await PublishAsync(owner,dayA2,1,Edition.Normal,ct);
            await PublishAsync(owner,dayB,1,Edition.Normal,ct);
            var old=At(dayA,A1,9);
            var old2=At(dayA,A1,13.25);
            var shared=At(dayA,A2,11.25,A2Court); // Один UTC интервал в обоих разных IANA днях.
            var oldB=At(dayB,A1,9);
            var ends=new List<DateTimeOffset>
            {
                await SeedAsync(owner,A,Target(A1,1),Court,old.CourtLo.AddSeconds(Pad),old.CourtHi.AddSeconds(-Pad),ct,TimeSpan.FromSeconds(1)),
                await SeedAsync(owner,A,Target(A1,2),Court,old2.CourtLo.AddSeconds(Pad),old2.CourtHi.AddSeconds(-Pad),ct,TimeSpan.FromSeconds(1)),
                await SeedAsync(owner,A,Target(A2,3),A2Court,shared.CourtLo.AddSeconds(Pad),shared.CourtHi.AddSeconds(-Pad),ct,TimeSpan.FromSeconds(1)),
                await SeedAsync(owner,B,Target(A1,1),Court,oldB.CourtLo.AddSeconds(Pad),oldB.CourtHi.AddSeconds(-Pad),ct,TimeSpan.FromSeconds(1)),
            };
            var stillLive=At(dayA,A1,15.5);
            await SeedAsync(owner,A,Target(A1,4),Court,stillLive.CourtLo.AddSeconds(Pad),stillLive.CourtHi.AddSeconds(-Pad),ct);
            var sharedLive=At(dayA,A2,16.25,A2Court);
            var sharedLiveTarget=Target(A2,5);
            await SeedAsync(owner,A,sharedLiveTarget,A2Court,sharedLive.CourtLo.AddSeconds(Pad),
                sharedLive.CourtHi.AddSeconds(-Pad),ct);
            var settled=At(dayA,A1,17);
            var legacyConfirm=new PostgresBookingConfirm(resolver,d4,ConfirmAvailabilityMode.D6CompanionOnly);
            var booked=await legacyConfirm.ConfirmObservedAsync(confirmOnly.Context,AsConfirm(settled,"fixture-d6c2-settled"),ct);
            Require(booked is {Phase:ConfirmBookingPhase.Committed,Result.Receipt:not null},"Нужно уже подтверждённое точное назначение с receipt.");
            await PastAsync(observer,ends.Max(),ct);
            var baseline=await ImageAsync(observer,ct);

            Mark("scope-controls");
            Require(await ObserveAsync(ca,a.Context,old,ct,expectLocks:true) &&
                    await ObserveAsync(ca,a.Context,old2,ct) &&
                    await ObserveAsync(cb,b.Context,oldB,ct,expectLocks:true) &&
                    !await ObserveAsync(ca,b.Context,oldB,ct) &&
                    !await ObserveAsync(ca,confirmOnly.Context,old,ct) &&
                    !await ObserveAsync(ca,own,old,ct),
                "Новый Hold-only scope, другой tenant, Confirm-only и прежний собственный hold должны различаться.");
            Require(await ObserveAsync(ca,a.Context,shared,ct) &&
                    !await ObserveAsync(ca,a.Context,old with {Venue=A2},ct) &&
                    !await ObserveAsync(ca,a.Context,shared with {Venue=A1,Court=Court},ct),
                "Полностью допущенный A2 не может увидеть A1 pair, а A1 не должен принять один общий coach A2 за пару.");
            Mark("foreign-resource");
            await ForeignResourceDoesNotWaitAsync(owner,observer,ca,a.Context,shared with {Venue=A1},ct);
            // Другое, ещё не истёкшее A2 удержание. A1 court свободен на этом окне, общий coach реально занят.
            Require(await IsLiveAsync(observer,sharedLiveTarget,ct) && !await ObserveAsync(ca,a.Context,sharedLive,ct),
                "У A2 должна существовать фактически не истёкшая отдельная пара; различающая проверка её отрицает.");
            _=await EnrolledRecheckReadProof.ObserveBusyAsync(d4,socket.Run,confirmOnly.Context,
                AsConfirm(sharedLive with {Venue=A1,Court=Court},"fixture-d6c2-shared"),ct);
            Require(await IsLiveAsync(observer,sharedLiveTarget,ct),"При D5 Busy А2 shared hold ещё обязан быть live.");
            Console.WriteLine("Enrolled observation D6C2: exact expired foreign-held pair for current Hold-only A and B, not Confirm-only/own/other tenant. Permitted A2 cannot see A1 pair. A1 rejected A2-only resource while its real lock was still held, without taking advisory locks. Distinct verified unexpired A2 shared coach still yields ordinary D5 Busy.");

            Mark("policy-controls");
            Require(!await ObserveAsync(ca,a.Context,old with {Coach=null},ct) &&
                    !await ObserveAsync(ca,a.Context,old with {CoachLo=old2.CoachLo,CoachHi=old2.CoachHi},ct) &&
                    !await ObserveAsync(ca,a.Context,old with {CourtLo=old.CourtLo.AddTicks(10)},ct) &&
                    !await ObserveAsync(ca,a.Context,stillLive,ct) &&
                    !await ObserveAsync(ca,a.Context,settled,ct) &&
                    !await ObserveAsync(ca,a.Context,old,ct,readOnly:false),
                "Нельзя смешать две реальные пары, пропустить ресурс, сдвинуть границу, принять live/confirmed или использовать read-write lease.");
            await PublishAsync(owner,dayA,2,Edition.Closed,ct);
            Require(!await ObserveAsync(ca,a.Context,old,ct),"Новая closed publication обязана заменить ранее подходившую.");
            await PublishAsync(owner,dayA,3,Edition.Normal,ct);
            Require(await ObserveAsync(ca,a.Context,old,ct),"До stale должна действовать именно последняя открытая редакция.");
            await PublishAsync(owner,dayA,4,Edition.Stale,ct);
            Require(!await ObserveAsync(ca,a.Context,old,ct),"Latest stale не разрешает прежнюю ещё действующую открытую.");
            await PublishAsync(owner,dayA,5,Edition.Normal,ct);
            Require(await ObserveAsync(ca,a.Context,old,ct),"Новая открытая публикация должна восстановить только наблюдение.");
            await RequireAclDeniedAsync(ca,ct);
            Console.WriteLine("Enrolled observation D6C2: partial/mixed/offset, live/confirmed and read-write denied; both closed and stale latest each supersede a separately observed still-valid open edition, no fallback; separate grants cannot SET ROLE, read old rows, call private helper or write.");

            foreach(var tenantWait in new[]{true,false})
            {
                Mark(tenantWait?"tenant-wait":"resource-wait");
                var (shortSession,until)=await ShortSessionAsync(owner,a,ct);
                var shortContext=a.Context with {Session=a.Context.Session with {SessionId=shortSession}};
                Require(await ObserveAsync(ca,shortContext,old,ct),"Та же короткая сессия должна наблюдать пару до фактического ожидания.");
                await using var tx=await ca.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
                await BindAsync(ca,tx,shortContext,old.Venue,true,ct);
                var lease=await VirtualLeaseAsync(ca,tx,ct);
                // Блокирующий lease объявлен позже reader; даже при исключении он закрывается первым.
                await using var blocking=await owner.BeginTransactionAsync(ct);
                if(tenantWait)
                {
                    await using var gate=new NpgsqlCommand("SELECT pg_advisory_xact_lock(184161052,hashtext(@tenant))",owner,blocking);
                    gate.Parameters.AddWithValue("tenant",A.ToString("D"));
                    await gate.ExecuteNonQueryAsync(ct);
                }
                else
                {
                    // Синтетический legacy участник держит ровно canonical coach lock, не меняя книгу.
                    await PostgresLedgerInsert.LockAsync(owner,blocking,A,[Coach],ct);
                }
                using var pendingCancellation=CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pending=CallAsync(ca,tx,shortContext.Session.SessionId,old,pendingCancellation.Token);
                var released=false;
                try
                {
                    await NativeWaitAsync(observer,ca.ProcessID,owner.ProcessID,lease,until,tenantWait,pending,ct);
                    await WaitExpiryAsync(observer,until,ct);
                    await blocking.RollbackAsync(ct);
                    released=true;
                    Require(!await pending && await VirtualLeaseAsync(ca,tx,ct)==lease,
                        "После native lock wait просроченная D1 сессия должна получить отказ на той же virtual tx.");
                }
                finally
                {
                    await SettlePendingAsync(blocking,released,pendingCancellation,pending);
                }
                if(tenantWait)
                {
                    await using var noResource=new NpgsqlCommand("""
                        SELECT NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory' AND classid=184161053)
                        """,ca,tx);
                    Require(await noResource.ExecuteScalarAsync(ct)is true,
                        "После истечения в tenant wait не должно быть resource locks даже до rollback.");
                }
                await tx.RollbackAsync(ct);
            }
            Mark("cleanup");
            Require(await ObserveAsync(ca,a.Context,old,ct,expectLocks:true) && await ScopeCleanAsync(ca,ct) &&
                    await ScopeCleanAsync(cb,ct) && await ImageAsync(observer,ct)==baseline,
                "После отказа должен работать тот же чистый backend; выбранные book/receipt rows не меняются.");
            Console.WriteLine("Enrolled observation D6C2: own transaction locks match canonical integer keys; distinct native tenant/resource waits span session TTL; after tenant wait no resource locks, after both the same physical virtual lease denies, fresh session on clean backend observes; exact book/receipt image unchanged. No eligibility or action.");
            return 0;
        }
        catch(Exception e)
        {
            var safe=e is ProofFailure?e.Message:e is PostgresException pg?pg.SqlState:e.GetType().Name;
            Console.Error.WriteLine($"Enrolled observation D6C2 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task SeedPrincipalAsync(NpgsqlConnection owner,Principal principal,Guid[] venues,bool hold,CancellationToken ct)
    {
        var s=principal.Context.Session;
        await using var tx=await owner.BeginTransactionAsync(ct);
        await OwnerGateAsync(owner,tx,s.Scope.TenantId,ct);
        await using(var q=new NpgsqlCommand("""
            INSERT INTO migo_c1_read.membership(tenant_id,account_id,active) VALUES (@tenant,@subject,true);
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id)
                VALUES (@tenant,@subject,@admission);
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
                VALUES (@tenant,@subject,@admission,@session,clock_timestamp(),clock_timestamp()+interval '1 hour');
            """,owner,tx))
        {
            AddIds(q,s.Scope,principal.Admission,venues[0]);
            q.Parameters.AddWithValue("session",s.SessionId);
            Require(await q.ExecuteNonQueryAsync(ct)==3,"Не создана активная отдельная D1 сессия.");
        }
        foreach(var v in venues)
        {
            var action=hold
                ?"INSERT INTO migo_d6b2_fixture.permit(tenant_id,account_id,admission_id,venue_id) VALUES (@tenant,@subject,@admission,@venue)"
                :"INSERT INTO migo_d4_confirm.venue_permission(tenant_id,principal_id,admission_id,venue_id,permission_id) VALUES (@tenant,@subject,@admission,@venue,gen_random_uuid())";
            await using var q=new NpgsqlCommand("""
                INSERT INTO migo_c1_read.venue_calendar_projection(tenant_id,venue_id) VALUES (@tenant,@venue) ON CONFLICT DO NOTHING;
                INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active) VALUES (@tenant,@subject,@venue,true);
                INSERT INTO migo_d2_scope.venue_admission(tenant_id,account_id,admission_id,venue_id)
                    VALUES (@tenant,@subject,@admission,@venue);
                """+action,owner,tx);
            AddIds(q,s.Scope,principal.Admission,v);
            Require(await q.ExecuteNonQueryAsync(ct)>=3,"Не создан exact D2/fixture permit.");
        }
        await tx.CommitAsync(ct);
    }

    private static async Task<(Guid,DateTimeOffset)> ShortSessionAsync(NpgsqlConnection owner,Principal p,CancellationToken ct)
    {
        var session=Guid.NewGuid();
        await using var tx=await owner.BeginTransactionAsync(ct);
        await OwnerGateAsync(owner,tx,p.Context.Session.Scope.TenantId,ct);
        await using var q=new NpgsqlCommand("""
            WITH n AS MATERIALIZED(SELECT clock_timestamp() AS now)
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            SELECT @tenant,@subject,@admission,@session,n.now,n.now+interval '1.6 seconds' FROM n RETURNING expires_at
            """,owner,tx);
        AddIds(q,p.Context.Session.Scope,p.Admission,A1);
        q.Parameters.AddWithValue("session",session);
        var expiry=(DateTime)(await q.ExecuteScalarAsync(ct)??throw new ProofFailure("Нет короткой D1 сессии."));
        await tx.CommitAsync(ct);
        return (session,new(expiry));
    }

    private static async Task<bool> ObserveAsync(NpgsqlConnection c,VerifiedVenueCalendarContext context,Demand request,CancellationToken ct,
        bool expectLocks=false,bool readOnly=true)
    {
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await BindAsync(c,tx,context,request.Venue,readOnly,ct);
        var result=await CallAsync(c,tx,context.Session.SessionId,request,ct);
        if(expectLocks)
        {
            await using var q=new NpgsqlCommand("""
                SELECT count(*)=2+CASE WHEN hashtext(@tenant||':'||@court)=hashtext(@tenant||':'||@coach) THEN 0 ELSE 1 END
                FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory' AND granted AND mode='ExclusiveLock' AND objsubid=2
                  AND ((classid=184161052 AND objid::bigint=(hashtext(@tenant)::bigint & 4294967295))
                    OR (classid=184161053 AND objid::bigint IN ((hashtext(@tenant||':'||@court)::bigint & 4294967295),
                                                             (hashtext(@tenant||':'||@coach)::bigint & 4294967295))))
                """,c,tx);
            q.Parameters.AddWithValue("tenant",context.Session.Scope.TenantId.ToString("D"));
            q.Parameters.AddWithValue("court",request.Court!.Value.ToString("D"));
            q.Parameters.AddWithValue("coach",request.Coach!.Value.ToString("D"));
            Require(await q.ExecuteScalarAsync(ct)is true,"Нет точного набора canonical advisory keys.");
        }
        return result;
    }

    private static async Task BindAsync(NpgsqlConnection c,NpgsqlTransaction tx,VerifiedVenueCalendarContext context,Guid venue,
        bool readOnly,CancellationToken ct)
    {
        if(readOnly)
        {
            await using var mode=new NpgsqlCommand("SET TRANSACTION READ ONLY",c,tx);
            await mode.ExecuteNonQueryAsync(ct);
        }
        Require(await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,context.Session.Scope,VenueSessionAuthority.Durable,ct),
            "Нет local subject/tenant binding.");
        await using var scoped=new NpgsqlCommand("SELECT set_config('migo.d6c2_venue_id',@venue,true)",c,tx);
        scoped.Parameters.AddWithValue("venue",venue.ToString("D"));
        Require(await scoped.ExecuteScalarAsync(ct)is string,"Нет local venue binding.");
    }

    private static async Task<bool> CallAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid session,Demand q,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("""
            SELECT migo_d6c2_gate.observe(@venue,@court,@coach,tstzrange(@clo,@chi,'[)'),tstzrange(@hlo,@hhi,'[)'),@session)
            """,c,tx);
        cmd.Parameters.AddWithValue("venue",q.Venue);
        cmd.Parameters.AddWithValue("court",NpgsqlDbType.Uuid,(object?)q.Court??DBNull.Value);
        cmd.Parameters.AddWithValue("coach",NpgsqlDbType.Uuid,(object?)q.Coach??DBNull.Value);
        cmd.Parameters.AddWithValue("clo",q.CourtLo);cmd.Parameters.AddWithValue("chi",q.CourtHi);
        cmd.Parameters.AddWithValue("hlo",q.CoachLo);cmd.Parameters.AddWithValue("hhi",q.CoachHi);
        cmd.Parameters.AddWithValue("session",session);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    private static async Task RequireAclDeniedAsync(NpgsqlConnection c,CancellationToken ct)
    {
        foreach(var sql in new[]{
            "SET LOCAL ROLE migo_d6c2_guard",
            "SELECT count(id) FROM migo_booking.booking",
            "SELECT migo_d6c2_gate.live_hold(NULL,clock_timestamp())",
            "UPDATE migo_booking.booking SET state='held' WHERE false",
        })
        {
            await using var tx=await c.BeginTransactionAsync(ct);
            await using var q=new NpgsqlCommand(sql,c,tx);
            try { await q.ExecuteNonQueryAsync(ct);throw new ProofFailure("Fixture actor неожиданно получил лишнее право."); }
            catch(PostgresException e) when(e.SqlState==PostgresErrorCodes.InsufficientPrivilege) { }
        }
    }

    private static async Task ForeignResourceDoesNotWaitAsync(NpgsqlConnection blocker,NpgsqlConnection observer,
        NpgsqlConnection reader,VerifiedVenueCalendarContext context,Demand foreignCourt,CancellationToken ct)
    {
        await using(var placements=new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM migo_catalog.resource_venue WHERE tenant_id=@tenant AND venue_id=@a2
                                     AND resource_id=@foreign AND kind='court')
               AND NOT EXISTS(SELECT FROM migo_catalog.resource_venue WHERE tenant_id=@tenant AND venue_id=@a1
                                     AND resource_id=@foreign)
               AND (SELECT count(*) FROM migo_catalog.resource_venue WHERE tenant_id=@tenant AND resource_id=@coach
                    AND kind='coach' AND venue_id IN (@a1,@a2))=2
            """,observer))
        {
            placements.Parameters.AddWithValue("tenant",A);placements.Parameters.AddWithValue("a1",A1);
            placements.Parameters.AddWithValue("a2",A2);placements.Parameters.AddWithValue("foreign",A2Court);
            placements.Parameters.AddWithValue("coach",Coach);
            Require(await placements.ExecuteScalarAsync(ct)is true,"Нужны реальный A2-only court и canonical shared coach A1/A2.");
        }

        await using var held=await blocker.BeginTransactionAsync(ct);
        await PostgresLedgerInsert.LockAsync(blocker,held,A,[A2Court],ct);
        await using var rejected=await reader.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await BindAsync(reader,rejected,context,A1,true,ct);
        var vx=await VirtualLeaseAsync(reader,rejected,ct);
        Require(!await CallAsync(reader,rejected,context.Session.SessionId,foreignCourt,ct),
            "A1 не должна обрабатывать A2-only пару даже с известными ресурсами.");
        await using var verify=new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM pg_locks WHERE pid=@blocker AND locktype='advisory' AND classid=184161053
                    AND granted AND mode='ExclusiveLock' AND objsubid=2
                    AND objid::bigint=(hashtext(@resource)::bigint & 4294967295))
               AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=@observer AND locktype='advisory' AND classid IN (184161052,184161053))
            """,observer);
        verify.Parameters.AddWithValue("blocker",blocker.ProcessID);
        verify.Parameters.AddWithValue("observer",reader.ProcessID);
        verify.Parameters.AddWithValue("resource",A.ToString("D")+":"+A2Court.ToString("D"));
        Require(await verify.ExecuteScalarAsync(ct)is true && await VirtualLeaseAsync(reader,rejected,ct)==vx,
            "Нужен быстрый отказ при всё ещё занятом A2 lock, без tenant/resource locks у A1.");
        await rejected.RollbackAsync(ct);
        await held.RollbackAsync(ct);
    }

    private static async Task SettlePendingAsync(NpgsqlTransaction blocker,bool released,
        CancellationTokenSource cancellation,Task pending)
    {
        // Очередность важна, если witness не подтвердился: освобождаем blocker до отмены/вычитки
        // и до rollback/disposal reader. Teardown имеет отдельную границу, не продлевает окно witness.
        using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            if(!released)await blocker.RollbackAsync(cleanup.Token);
        }
        finally
        {
            try
            {
                if(!pending.IsCompleted) await cancellation.CancelAsync().WaitAsync(cleanup.Token);
            }
            finally
            {
                try { await pending.WaitAsync(cleanup.Token); }
                catch(Exception e) when(pending.IsCompleted && (e is NpgsqlException or OperationCanceledException or TimeoutException))
                {
                    // Повторно наблюдаем завершившуюся команду; первичный отказ из try не заменяем её исключением.
                }
            }
        }
    }

    private static async Task NativeWaitAsync(NpgsqlConnection observer,int waiting,int blocking,string virtualXid,DateTimeOffset until,
        bool tenantWait,Task pending,CancellationToken ct)
    {
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q=new NpgsqlCommand("""
            SELECT @block=ANY(pg_blocking_pids(@wait)) AND EXISTS(SELECT FROM pg_locks WHERE pid=@wait AND NOT granted
                AND virtualtransaction=@vx AND locktype='advisory' AND classid=@lock_class
                AND objsubid=2 AND objid::bigint=(hashtext(@resource)::bigint & 4294967295))
                AND (@lock_class<>184161052::oid OR NOT EXISTS(SELECT FROM pg_locks WHERE pid=@wait AND locktype='advisory'
                    AND classid=184161053))
                AND clock_timestamp()<@until
            """,observer);
        q.Parameters.AddWithValue("block",blocking);q.Parameters.AddWithValue("wait",waiting);
        q.Parameters.AddWithValue("vx",virtualXid);q.Parameters.AddWithValue("until",until);
        q.Parameters.AddWithValue("lock_class",NpgsqlDbType.Oid,tenantWait?184161052u:184161053u);
        q.Parameters.AddWithValue("resource",tenantWait?A.ToString("D"):A.ToString("D")+":"+Coach.ToString("D"));
        while(!pending.IsCompleted)
        {
            if(await q.ExecuteScalarAsync(timer.Token)is true)return;
            await Task.Delay(10,timer.Token);
        }
        throw new ProofFailure("Не обнаружено native ожидание запрошенного canonical tenant/coach lock до TTL.");
    }

    private static async Task<string> VirtualLeaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT virtualtransaction FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='virtualxid' AND granted
              AND current_setting('transaction_read_only')='on' AND pg_current_xact_id_if_assigned() IS NULL
            """,c,tx);
        return await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Нет PostgreSQL read-only virtual tx.");
    }

    private static async Task<bool> IsLiveAsync(NpgsqlConnection observer,HolderTarget h,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT state='held' AND clock_timestamp()<expires_at FROM migo_booking.booking
            WHERE (tenant_id,id,current_snapshot_id,holder_venue_id)=(@tenant,@book,@snapshot,@venue)
            """,observer);
        q.Parameters.AddWithValue("tenant",A);q.Parameters.AddWithValue("book",h.Booking);
        q.Parameters.AddWithValue("snapshot",h.Snapshot);q.Parameters.AddWithValue("venue",h.Venue);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static async Task PastAsync(NpgsqlConnection c,DateTimeOffset until,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT clock_timestamp()>=@until",c);
        q.Parameters.AddWithValue("until",until);
        while(await q.ExecuteScalarAsync(ct) is not true)await Task.Delay(10,ct);
    }

    private static async Task<bool> ScopeCleanAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT FROM unnest(ARRAY['migo.tenant_id','migo.session_subject_id','migo.d6c2_venue_id']) k
                 WHERE nullif(current_setting(k,true),'') IS NOT NULL)
              AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory' AND classid IN (184161052,184161053))
            """,c);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static void AddIds(NpgsqlCommand c,StandAccountScope scope,Guid admission,Guid venue)
    {
        c.Parameters.AddWithValue("tenant",scope.TenantId);c.Parameters.AddWithValue("subject",scope.AccountId);
        c.Parameters.AddWithValue("admission",admission);c.Parameters.AddWithValue("venue",venue);
    }

    private static Demand At(LocalDay day,Guid v,double hour,Guid? court=null)
    {
        var start=day.Start.AddHours(hour);
        var lo=start.AddSeconds(-Pad);
        var hi=start.AddMinutes(25).AddSeconds(Pad);
        return new(v,court??Court,Coach,lo,hi,lo,hi);
    }

    private static ConfirmBookingCommand AsConfirm(Demand r,string key)=>new(r.Venue,new(r.Court!.Value,Pad,Pad),
        new ConfirmResource(r.Coach!.Value,Pad,Pad),r.CourtLo.AddSeconds(Pad),r.CourtHi.AddSeconds(-Pad),key);
    private static HolderTarget Target(Guid v,int n)=>new(v,Id(8,n),Id(9,n));
    private static Guid Id(int family,int id)=>Guid.Parse($"{family}0000000-0000-0000-0000-{id:D12}");
    private static void Require(bool ok,string text){if(!ok)throw new ProofFailure(text);}
}

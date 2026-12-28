using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

internal static class EnrolledHoldPrepareProof
{
    private static readonly Guid A=Id(1,1),B=Id(1,2),Venue1=Id(2,1),Venue2=Id(2,2),Account=Id(3,6),
        Court=Id(3,1),Coach=Id(3,3),Admission=Id(7,6),ASession=Id(5,6),BSession=Id(5,16);

    internal static async Task<int> RunAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected) return 2;
        var passwords=new string[7];
        for(var i=0;i<passwords.Length;i++)
        {
            var value=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(value)) return 2;
            passwords[i]=value!;
        }
        var stage="isolation setup";
        try
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(22));
            var ct=deadline.Token;
            await using var resolver=PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",passwords[0]);
            await using var aSource=PersistentBookingMoveProof.Source(socket,"migo_d6b4_a",passwords[1],proveNoReset:true);
            await using var bSource=PersistentBookingMoveProof.Source(socket,"migo_d6b4_b",passwords[2],proveNoReset:true);
            await using var oldSource=PersistentBookingMoveProof.Source(socket,"migo_d6b3_a",passwords[3]);
            await using var d4Source=PersistentBookingMoveProof.Source(socket,"migo_d4_writer",passwords[4]);
            await using var revokeSource=PersistentBookingMoveProof.Source(socket,"migo_d2_revoker_a",passwords[5]);
            await using var bootstrap=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",passwords[6],maxPool:2);
            await using var observe=await bootstrap.OpenConnectionAsync(ct);
            await using var owner=await bootstrap.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observe,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            var aPid=await CleanAsync(aSource,socket.Run,"migo_d6b4_a",ct);
            var bPid=await CleanAsync(bSource,socket.Run,"migo_d6b4_b",ct);
            Require(new[]{aPid,bPid,owner.ProcessID,observe.ProcessID}.Distinct().Count()==4,"Несколько независимых PG backend обязательны.");
            var a=new VerifiedVenueCalendarContext("fixture-a",new(ASession,new(A,Account)));
            var b=new VerifiedVenueCalendarContext("fixture-b",new(BSession,new(B,Account)));
            var dayA=await DayAsync(observe,A,Venue1,ct);
            var dayB=await DayAsync(observe,B,Venue1,ct);
            var target=new HolderTarget(Venue1,Id(8,1),Id(9,1));
            var start=dayA.Start.AddHours(9);
            var end=start.AddHours(1);
            await SeedAsync(owner,A,target,Court,start,end,ct);
            await SeedAsync(owner,B,target,Court,start,end,ct);
            await GrantAsync(owner,dayA,ct);
            await GrantAsync(owner,await DayAsync(observe,A,Venue2,ct),ct);
            await GrantAsync(owner,dayB,ct);
            await PublishAsync(owner,dayA,1,Edition.Normal,ct);
            await PublishAsync(owner,dayB,1,Edition.Normal,ct);
            var baseline=await ImageAsync(observe,ct);
            var prepare=new StandEnrolledAvailability(resolver,aSource,prepare:true);
            var prepareB=new StandEnrolledAvailability(resolver,bSource,prepare:true);
            var old=new StandEnrolledAvailability(resolver,oldSource);
            var d4=new PostgresBookingConfirm(resolver,d4Source,ConfirmAvailabilityMode.D6CompanionOnly);

            stage="old READ ONLY, new row lock but no write";
            Require(await old.EvaluateAsync(a,target,ct) is {Phase:EnrolledAvailabilityPhase.Eligible,Revision:1},
                "Нужно нормальное старое D6B3 read-only чтение.");
            await RawBoundariesAsync(oldSource,aSource,a,target,ct);
            Require(await prepare.EvaluateAsync(b,target,ct) is {Phase:EnrolledAvailabilityPhase.NotQualified} &&
                    await prepare.EvaluateAsync(a,target with {Venue=Venue2},ct) is {Phase:EnrolledAvailabilityPhase.NotQualified} &&
                    await prepare.EvaluateAsync(a,target with {Snapshot=Id(9,9)},ct) is {Phase:EnrolledAvailabilityPhase.NotQualified} &&
                    await prepareB.EvaluateAsync(b,target,ct) is {Phase:EnrolledAvailabilityPhase.Prepared},
                "Несовпадающий tenant/venue/snapshot не должен выглядеть как exact B/A target.");
            Require(await d4.ConfirmObservedAsync(a,new(Venue1,new(Court,60,60),new ConfirmResource(Coach,60,60),
                        start,end,"fixture-d6b4-ordinary"),ct) is {Phase:ConfirmBookingPhase.AvailabilityRejected,
                        Availability:AvailabilityDecision.Occupied,Result.Receipt:null},
                "Обычный D4 по-прежнему не получает own-hold исключения.");
            Require(await ImageAsync(observe,ct)==baseline,"Прямые защиты не изменяют книгу или квитанции.");
            Console.WriteLine("Enrolled prepare D6B4A: separate unprivileged LOGIN; isolated A/B same IDs, wrong venue/snapshot denied; old D6B3 requires READ ONLY and D4 stays busy; direct DML and SET ROLE denied.");

            stage="native exact booking row lock after tenant and both resource keys";
            await using(var row=await HoldOnlyRowAsync(owner,A,target,ct))
            {
                var next=prepare.EvaluateAsync(a,target,ct);
                await WaitLockAsync(observe,aPid,owner.ProcessID,A,next,ct,rowWait:true);
                Require(await ImageAsync(observe,ct)==baseline,"Незавершённая prepare не меняет исходные строки.");
                await row.RollbackAsync(ct);
                Require(await next is {Phase:EnrolledAvailabilityPhase.Prepared,Revision:1},
                    "После row wait нужен доступ к той же текущей авторизации и D5.");
            }
            await using(var unlocked=await HoldOnlyRowAsync(owner,A,target,ct,nowait:true))
                await unlocked.RollbackAsync(ct);
            Require(await ImageAsync(observe,ct)==baseline && await CleanAsync(aSource,socket.Run,"migo_d6b4_a",ct)==aPid,
                "Наблюдение prepare должно освобождать lock и очищать тот же физический lease без записи.");
            Console.WriteLine("Enrolled prepare D6B4A: native booking row contention under observed tenant and both resource locks; fresh same-target preparation after release; row lock gone and exact snapshot unchanged.");

            stage="latest publication before read; PG TTL after real booking row wait";
            await using(var change=await owner.BeginTransactionAsync(ct))
            {
                await WriteEditionAsync(owner,change,dayA,2,Edition.Closed,ct);
                Require(await LatestAsync(observe,dayA,ct)==1,"Незавершённая публикация пока не видна.");
                var waiting=prepare.EvaluateAsync(a,target,ct);
                await WaitLockAsync(observe,aPid,owner.ProcessID,A,waiting,ct,rowWait:false);
                await change.CommitAsync(ct);
                Require(await waiting is {Phase:EnrolledAvailabilityPhase.PolicyDenied,Decision:AvailabilityDecision.ClosedException,
                    Revision:2},"После ожидания нельзя использовать прежнюю открытую книгу.");
            }
            await PublishAsync(owner,dayA,3,Edition.Normal,ct);
            var expiring=target with {Booking=Id(8,2),Snapshot=Id(9,2)};
            var until=await SeedAsync(owner,A,expiring,Court,start.AddHours(4),end.AddHours(3.5),ct,
                TimeSpan.FromMilliseconds(1600));
            var withShort=await ImageAsync(observe,ct);
            await using(var row=await HoldOnlyRowAsync(owner,A,expiring,ct))
            {
                var waiting=prepare.EvaluateAsync(a,expiring,ct);
                await WaitLockAsync(observe,aPid,owner.ProcessID,A,waiting,ct,rowWait:true);
                await WaitExpiryAsync(observe,until,ct);
                await row.RollbackAsync(ct);
                Require(await waiting is {Phase:EnrolledAvailabilityPhase.NotQualified},
                    "PG TTL, прошедший во время row wait, должен отказать после повторного authority чтения.");
            }
            var shortSession=Id(5,77);
            var sessionUntil=await IssueShortSessionAsync(owner,shortSession,ct);
            await using(var row=await HoldOnlyRowAsync(owner,A,target,ct))
            {
                var onlySessionExpires=a with {Session=new(shortSession,new(A,Account))};
                var waiting=prepare.EvaluateAsync(onlySessionExpires,target,ct);
                await WaitLockAsync(observe,aPid,owner.ProcessID,A,waiting,ct,rowWait:true);
                await WaitExpiryAsync(observe,sessionUntil,ct);
                await row.RollbackAsync(ct);
                Require(await waiting is {Phase:EnrolledAvailabilityPhase.NotQualified},
                    "Действующий hold не должен квалифицироваться с D1 session, истёкшей во время row wait.");
            }
            Require(await prepare.EvaluateAsync(a,target,ct) is {Phase:EnrolledAvailabilityPhase.Prepared,Revision:3}
                    && await ImageAsync(observe,ct)==withShort,
                "Expired qualification не меняет hold и receipt; исходная живая сессия всё ещё допускается.");
            Console.WriteLine("Enrolled prepare D6B4A: tenant wait picks newly sealed closed revision; hold TTL and separate D1 session TTL each expire during real row waits and deny; same hold still prepares with a live session.");

            stage="durable revoke first and no promotion capability";
            await using(var revoke=await revokeSource.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(revoke,socket.Run,"migo_d2_revoker_a",ct);
                await using var control=await revoke.BeginTransactionAsync(ct);
                Require(await PostgresVenueAuthority.BindTenantAsync(revoke,control,A,ct),"Нет scope revoke.");
                await using var q=new NpgsqlCommand("SELECT migo_d2_control.revoke_current('admission',@subject,@admission)",revoke,control);
                q.Parameters.AddWithValue("subject",Account);
                q.Parameters.AddWithValue("admission",Admission);
                Require(await q.ExecuteScalarAsync(ct)is true,"Нужен фактический отзыв D1 admission.");
                var waiting=prepare.EvaluateAsync(a,target,ct);
                await WaitLockAsync(observe,aPid,revoke.ProcessID,A,waiting,ct,rowWait:false);
                await control.CommitAsync(ct);
                Require(await waiting is {Phase:EnrolledAvailabilityPhase.NotQualified},"Committed revoke должен отнять preflight admission.");
            }
            Require(await prepareB.EvaluateAsync(b,target,ct) is {Phase:EnrolledAvailabilityPhase.Prepared}
                    && await ImageAsync(observe,ct)==withShort
                    && await CleanAsync(aSource,socket.Run,"migo_d6b4_a",ct)==aPid
                    && await CleanAsync(bSource,socket.Run,"migo_d6b4_b",ct)==bPid,
                "Подготовка не становится токеном, не меняет B/книгу и не сохраняет локальный контекст на том же PID.");
            Console.WriteLine("Enrolled prepare D6B4A: real revoke-first tenant wait denies old admission; B remains independent, both physical leases clean, no enrolled transition/replay or receipt.");
            return 0;
        }
        catch(Exception e)
        {
            var safe=e is ProofFailure ? e.Message : e is PostgresException pg ? pg.SqlState : e.GetType().Name;
            Console.Error.WriteLine($"Enrolled prepare D6B4A runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task RawBoundariesAsync(NpgsqlDataSource old,NpgsqlDataSource subject,
        VerifiedVenueCalendarContext context,HolderTarget target,CancellationToken ct)
    {
        await using(var c=await old.OpenConnectionAsync(ct))
        {
            await using(var tx=await c.BeginTransactionAsync(ct))
            {
                // Запрошен RW и установлен подлинный D6B3 binding, но D6B3 всё равно не допускает exact read.
                await using(var mode=new NpgsqlCommand("SET TRANSACTION READ WRITE",c,tx))
                    await mode.ExecuteNonQueryAsync(ct);
                await StandEnrolledAvailability.BindTargetAsync(c,tx,context,target,ct);
                Require(await StandEnrolledAvailability.LockTenantAsync(c,tx,A,ct),"У старого актёра есть его штатный tenant lock.");
                await PostgresLedgerInsert.LockAsync(c,tx,A,[Court,Coach],ct);
                await using var q=new NpgsqlCommand("SELECT count(*) FROM migo_d6b3_gate.held_windows()",c,tx);
                Require(await q.ExecuteScalarAsync(ct)is 0L,"D6B3 не выдаёт окно в read-write даже со всеми locks.");
            }
            await DeniedAsync(c,"SELECT migo_d6b4_gate.lock_original()",ct);
        }
        await using(var c=await subject.OpenConnectionAsync(ct))
        {
            await using(var tx=await c.BeginTransactionAsync(ct))
            {
                await StandEnrolledAvailability.ConfigureAsync(c,tx,context,target,ct,prepare:true);
                Require(await StandEnrolledAvailability.LockTenantAsync(c,tx,A,ct,prepare:true),"Нужен свой D6B4 tenant lock.");
                await PostgresLedgerInsert.LockAsync(c,tx,A,[Coach],ct);
                await using var q=new NpgsqlCommand("SELECT migo_d6b4_gate.lock_original()",c,tx);
                Require(await q.ExecuteScalarAsync(ct)is false,"Одного ресурса недостаточно для lock original.");
                // Не берём второй ключ позже первого: следующая попытка с полным набором — в отдельной транзакции.
            }
            await DeniedAsync(c,"SET ROLE migo_d6b4_row_guard",ct);
            await DeniedAsync(c,"UPDATE migo_booking.booking SET state='confirmed' WHERE false",ct);
            await DeniedAsync(c,"UPDATE migo_booking.allocation SET state='confirmed' WHERE false",ct);
            await DeniedAsync(c,"INSERT INTO migo_d4_confirm.receipt(tenant_id) SELECT NULL::uuid WHERE false",ct);
        }
    }

    private static async Task DeniedAsync(NpgsqlConnection c,string sql,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await using var q=new NpgsqlCommand(sql,c,tx);
        try { await q.ExecuteNonQueryAsync(ct); }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.InsufficientPrivilege) { return; }
        throw new ProofFailure("Прямое действие с лишними полномочиями не отклонено.");
    }

    private static async Task<DateTimeOffset> IssueShortSessionAsync(NpgsqlConnection c,Guid session,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,A,ct);
        await using var q=new NpgsqlCommand("""
            WITH n AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() now)
            INSERT INTO migo_session_store.verified_session (tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            SELECT @tenant,@account,@admission,@session,n.now,n.now+interval '1600 milliseconds' FROM n
            RETURNING expires_at
            """,c,tx);
        q.Parameters.AddWithValue("tenant",A);
        q.Parameters.AddWithValue("account",Account);
        q.Parameters.AddWithValue("admission",Admission);
        q.Parameters.AddWithValue("session",session);
        var result=await q.ExecuteScalarAsync(ct) is DateTime until?new DateTimeOffset(until)
            :throw new ProofFailure("Нет временной D1 сессии от часов PostgreSQL.");
        await tx.CommitAsync(ct);
        return result;
    }

    private static async Task<NpgsqlTransaction> HoldOnlyRowAsync(NpgsqlConnection c,Guid tenant,HolderTarget target,
        CancellationToken ct,bool nowait=false)
    {
        var tx=await c.BeginTransactionAsync(ct);
        try
        {
            // Independent fixture blocker не пишет и не берёт advisory locks: это управляемый свидетель row contention.
            await using(var activate=new NpgsqlCommand("SET LOCAL ROLE migo_owner",c,tx))
                await activate.ExecuteNonQueryAsync(ct);
            Require(await PostgresVenueAuthority.BindTenantAsync(c,tx,tenant,ct),"Не привязан owner scope для row witness.");
            await using var q=new NpgsqlCommand("""
                SELECT 1 FROM migo_booking.booking
                WHERE (tenant_id,id,current_snapshot_id)=(@tenant,@booking,@snapshot) AND state='held' FOR UPDATE
                """+(nowait?" NOWAIT":""),c,tx);
            q.Parameters.AddWithValue("tenant",tenant);
            q.Parameters.AddWithValue("booking",target.Booking);
            q.Parameters.AddWithValue("snapshot",target.Snapshot);
            Require(await q.ExecuteScalarAsync(ct)is 1,"Нет точного существующего held root для native row witness.");
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    internal static async Task WaitLockAsync(NpgsqlConnection observe,int waiter,int blocker,Guid tenant,Task pending,
        CancellationToken ct,bool rowWait)
    {
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q=new NpgsqlCommand("""
            WITH locks AS MATERIALIZED (SELECT * FROM pg_catalog.pg_locks WHERE pid=@waiter)
            SELECT @blocker=ANY(pg_catalog.pg_blocking_pids(@waiter)) AND CASE WHEN @row_wait THEN
                EXISTS(SELECT FROM locks WHERE NOT granted AND locktype IN ('transactionid','tuple')) AND
                EXISTS(SELECT FROM locks WHERE granted AND locktype='relation' AND mode='RowShareLock'
                    AND relation='migo_booking.booking'::regclass) AND
                EXISTS(SELECT FROM locks WHERE granted AND locktype='advisory' AND classid=184161052 AND objsubid=2
                    AND objid::bigint=(pg_catalog.hashtext(@tenant)::bigint & 4294967295)) AND
                NOT EXISTS(SELECT FROM unnest(@resources::uuid[]) x(id) WHERE NOT EXISTS (
                    SELECT FROM locks WHERE granted AND locktype='advisory' AND classid=184161053 AND objsubid=2
                     AND objid::bigint=(pg_catalog.hashtext(@tenant||':'||x.id::text)::bigint & 4294967295)))
              ELSE EXISTS(SELECT FROM locks WHERE NOT granted AND locktype='advisory' AND classid=184161052 AND objsubid=2)
               AND NOT EXISTS(SELECT FROM locks WHERE granted AND locktype='advisory' AND classid=184161053) END
            """,observe);
        q.Parameters.AddWithValue("waiter",waiter);
        q.Parameters.AddWithValue("blocker",blocker);
        q.Parameters.AddWithValue("row_wait",rowWait);
        q.Parameters.AddWithValue("tenant",tenant.ToString("D"));
        q.Parameters.AddWithValue("resources",new[]{Court,Coach});
        while(!pending.IsCompleted)
        {
            if(await q.ExecuteScalarAsync(timer.Token)is true) return;
            await Task.Delay(10,timer.Token); // Частота чтения реального PG lock graph, не доказательство ожидания.
        }
        throw new ProofFailure("Отсутствует native ожидание в заявленном порядке.");
    }

    private static async Task<int> CleanAsync(NpgsqlDataSource source,string run,string role,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c,run,role,ct);
        await using var q=new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT FROM unnest(ARRAY['migo.tenant_id','migo.session_subject_id','migo.d6b4_venue_id',
                'migo.d6b4_booking_id','migo.d6b4_snapshot_id','migo.d6b4_session_id']) k
                WHERE nullif(current_setting(k,true),'') IS NOT NULL)
              AND NOT EXISTS(SELECT FROM pg_catalog.pg_locks WHERE pid=pg_catalog.pg_backend_pid()
                AND granted AND locktype='advisory' AND classid IN(184161052,184161053))
              AND NOT EXISTS(SELECT FROM migo_d6b4_gate.held_windows())
            """,c);
        Require(await q.ExecuteScalarAsync(ct)is true,"У подготовительного backend остались LOCAL параметры или advisory locks.");
        return c.ProcessID;
    }

    private static Guid Id(int family,int id)=>Guid.Parse($"{family}0000000-0000-0000-0000-{id:D12}");
    private static void Require(bool ok,string message)
    {
        if(!ok) throw new ProofFailure(message);
    }
}

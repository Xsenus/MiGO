using System.Data;
using MiGO.Api.Modules.Access;
using MiGO.Stand;
using Npgsql;
using NpgsqlTypes;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

// Separate disposable profile: never call ordinary D5, C2 or a successful enrolled writer here.
internal static class ProvisionalExpiryAbortProof
{
    private const string Actor="migo_d6c3b1_a1";
    private const string Abort="d6c3b1_provisional_rollback";
    private const int Pad=60;
    private static readonly Guid A=Id(1,1),B=Id(1,2),A1=Id(2,1),A2=Id(2,2),Court=Id(3,1),A2Court=Id(3,2),Coach=Id(3,3);
    private readonly record struct Window(Guid Venue,Guid Court,Guid? Coach,DateTimeOffset Start,DateTimeOffset End);
    private readonly record struct DbError(string State,string? Constraint,string Message);

    internal static async Task<int> RunAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var passwords=new string[3];
        for(var i=0;i<passwords.Length;i++)
        {
            var password=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(password))return 2;
            passwords[i]=password!;
        }
        var stage="setup";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(14));
            var ct=budget.Token;
            await using var resolver=PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",passwords[0]);
            await using var writer=PersistentBookingMoveProof.Source(socket,Actor,passwords[1],proveNoReset:true);
            await using var admin=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",passwords[2],maxPool:2);
            await using var owner=await admin.OpenConnectionAsync(ct);
            await using var observer=await admin.OpenConnectionAsync(ct);
            await using var actor=await writer.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(actor,socket.Run,Actor,ct);
            Need(new[]{owner.ProcessID,observer.ProcessID,actor.ProcessID}.Distinct().Count()==3,
                "Не подтверждены три разных физических backend.");
            var contender=Context(A,91,91);
            var noPermit=Context(A,92,92);
            var otherClub=Context(B,91,91);
            foreach(var x in new[]{contender,noPermit,otherClub})
                Need(await PostgresVenueAuthority.MatchesRouteAsync(resolver,x,ct),"Нужен текущий registered route fixture.");
            await SeedCandidateAsync(owner,contender,Id(7,91),[A1,A2],hold:true,ct);
            await SeedCandidateAsync(owner,noPermit,Id(7,92),[A1],hold:false,ct);
            await SeedCandidateAsync(owner,otherClub,Id(7,91),[A1],hold:true,ct);

            var day=await DayAsync(observer,A,A1,ct);
            var start=day.Start.AddHours(9);
            var original=new Window(A1,Court,Coach,start,start.AddMinutes(25));
            var live=original with {Start=start.AddHours(1),End=start.AddHours(1).AddMinutes(25)};
            var sameTenantOther=original with {Venue=A2,Court=A2Court,Start=start.AddHours(2),End=start.AddHours(2).AddMinutes(25)};
            var target=Target(A1,1);
            var liveTarget=Target(A1,2);
            var a2Target=Target(A2,3);
            var expiry=await SeedAsync(owner,A,target,Court,original.Start,original.End,ct,TimeSpan.FromMilliseconds(900));
            var bExpiry=await SeedAsync(owner,B,target,Court,original.Start,original.End,ct,TimeSpan.FromMilliseconds(900));
            var a2Expiry=await SeedAsync(owner,A,a2Target,A2Court,sameTenantOther.Start,sameTenantOther.End,ct,TimeSpan.FromMilliseconds(900));
            await SeedAsync(owner,A,liveTarget,Court,live.Start,live.End,ct);
            await PastAsync(observer,new[]{expiry,bExpiry,a2Expiry}.Max(),ct);
            var originalImage=await ImageAsync(observer,ct);

            stage="denial";
            await RejectedAsync(contender,sameTenantOther);
            await RejectedAsync(otherClub,original);
            await RejectedAsync(noPermit,original);
            await RejectedAsync(contender with {Session=contender.Session with {SessionId=Id(5,999)}},original);
            await RejectedAsync(contender,original with {Coach=null});
            await RejectedAsync(contender,original with {End=original.End.AddTicks(10)});
            await RejectedAsync(contender,live);
            await RejectedAsync(contender,original,readOnly:true);
            Need(await ImageAsync(observer,ct)==originalImage,"Предварительные отказы поменяли ledger или receipts.");

            // Подлинный fixture LOGIN не получает raw UPDATE, expiry, INSERT, чтение или частные операторы.
            foreach(var sql in new[]{
                "UPDATE migo_booking.booking SET state='expired' WHERE (tenant_id,id)=(@tenant,@id)",
                "UPDATE migo_booking.booking SET expired_at=clock_timestamp() WHERE (tenant_id,id)=(@tenant,@id)",
                "UPDATE migo_booking.allocation SET state='released' WHERE (tenant_id,booking_id)=(@tenant,@id)",
                "INSERT INTO migo_booking.booking(tenant_id,id) VALUES (@tenant,@id)",
                "SELECT count(id) FROM migo_booking.booking",
                "SELECT count(booking_id) FROM migo_d4_confirm.receipt",
                "SELECT migo_d6c3b1_fixture.live_hold(@session,clock_timestamp())",
                "SET LOCAL ROLE migo_d6c3b1_guard"})
            {
                await using var rawTx=await actor.BeginTransactionAsync(ct);
                Need(await PostgresVenueAuthority.BindAccessScopeAsync(actor,rawTx,contender.Session.Scope,
                    VenueSessionAuthority.Durable,ct),"Нет exact scope для raw отрицания.");
                await using var raw=new NpgsqlCommand(sql,actor,rawTx);
                raw.Parameters.AddWithValue("tenant",A);
                raw.Parameters.AddWithValue("id",target.Booking);
                raw.Parameters.AddWithValue("session",contender.Session.SessionId);
                Need((await ErrorAsync(raw,ct)).State==PostgresErrorCodes.InsufficientPrivilege,"Raw fixture права неожиданно расширены.");
                await rawTx.RollbackAsync(ct);
            }
            Console.WriteLine("Enrolled abort-only D6C3B1: exact A1 actor denied A2 and B with actual equivalent permits, missing Hold, invalid session, malformed/live/READ ONLY targets; raw UPDATE, expired_at, INSERT, read, private helper and SET ROLE denied.");

            stage="native-row-wait";
            await using var tx=await actor.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            Need(await PostgresVenueAuthority.BindAccessScopeAsync(actor,tx,contender.Session.Scope,
                VenueSessionAuthority.Durable,ct),"Нет exact contender scope.");
            // Только отдельный privileged fixture blocker: row lock без какого-либо изменения данных.
            await using var blocker=await owner.BeginTransactionAsync(ct);
            await using(var lockRow=new NpgsqlCommand("""
                SELECT b.id FROM migo_booking.booking b
                WHERE (b.tenant_id,b.id,b.current_snapshot_id,b.holder_venue_id)=(@tenant,@id,@snapshot,@venue)
                FOR UPDATE OF b
                """,owner,blocker))
            {
                lockRow.Parameters.AddWithValue("tenant",A);
                lockRow.Parameters.AddWithValue("id",target.Booking);
                lockRow.Parameters.AddWithValue("snapshot",target.Snapshot);
                lockRow.Parameters.AddWithValue("venue",target.Venue);
                Need(await lockRow.ExecuteScalarAsync(ct)is Guid found&&found==target.Booking,"Fixture не удерживает exact старую row.");
            }
            using var pendingCt=CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using var call=Call(actor,tx,contender.Session.SessionId,original);
            var pending=ErrorAsync(call,pendingCt.Token);
            var released=false;
            try
            {
                await NativeRowWaitAsync(observer,actor.ProcessID,owner.ProcessID,pending,ct);
                Need(await ImageAsync(observer,ct)==originalImage,"До release блокировки наблюдались мутации.");
                await blocker.RollbackAsync(ct);
                released=true;
                stage="named-abort";
                var abort=await pending;
                Need(abort.State==PostgresErrorCodes.CheckViolation&&abort.Constraint==Abort,
                    "Нет фиксированного после-write abort, проверяющего один root и две allocations в одном XID.");
            }
            finally
            {
                try
                {
                    if(!released)
                    {
                        using var releaseBudget=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await blocker.RollbackAsync(releaseBudget.Token);
                    }
                }
                finally
                {
                    if(!pending.IsCompleted)
                        await pendingCt.CancelAsync();
                    try { await pending; } catch(NpgsqlException) { } catch(OperationCanceledException) { }
                }
            }

            stage="aborted-commit/cleanup";
            await using(var q=new NpgsqlCommand("SELECT 1",actor,tx))
                Need((await ErrorAsync(q,ct)).State==PostgresErrorCodes.InFailedSqlTransaction,
                    "Ожидается реальное состояние aborted SQL transaction (25P02).");
            // PostgreSQL отвечает ROLLBACK на COMMIT в aborted tx. Npgsql не выдаёт этот command tag наружу.
            // Проверяем не сообщение драйвера, а завершённое состояние этого PID и независимый образ после отправки COMMIT.
            await tx.CommitAsync(ct);
            await using(var clean=new NpgsqlCommand("""
                SELECT pg_current_xact_id_if_assigned() IS NULL
                   AND nullif(current_setting('migo.tenant_id',true),'') IS NULL
                   AND nullif(current_setting('migo.session_subject_id',true),'') IS NULL
                   AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
                """,actor))
                Need(await clean.ExecuteScalarAsync(ct)is true&&await ImageAsync(observer,ct)==originalImage,
                    "После отправленного COMMIT остались scope/locks либо изменились ledger/receipts.");
            await PersistentBookingMoveProof.IdentityAsync(actor,socket.Run,Actor,ct);
            Console.WriteLine("Enrolled abort-only D6C3B1: exact native row blocker behind tenant and canonical resource locks; named abort proves one expired root plus two released allocations in one XID. Actual 25P02, subsequent COMMIT rolled back; same backend clean, independent book and receipts identical. No successful release or new enrollment.");
            return 0;

            async Task RejectedAsync(VerifiedVenueCalendarContext context,Window demand,bool readOnly=false)
            {
                await using var t=await actor.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
                if(readOnly)
                {
                    await using var mode=new NpgsqlCommand("SET TRANSACTION READ ONLY",actor,t);
                    await mode.ExecuteNonQueryAsync(ct);
                }
                Need(await PostgresVenueAuthority.BindAccessScopeAsync(actor,t,context.Session.Scope,
                    VenueSessionAuthority.Durable,ct),"Нет fixture binding для отрицания.");
                await using var q=Call(actor,t,context.Session.SessionId,demand);
                var got=await ErrorAsync(q,ct);
                Need(got.State==PostgresErrorCodes.InsufficientPrivilege&&got.Message=="D6C3B1 fixture request denied",
                    "Предварительный отказ не должен доходить до названного после-write abort.");
                await t.RollbackAsync(ct);
            }
        }
        catch(Exception ex) when(ex is NpgsqlException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            var safe=ex switch {ProofFailure f=>f.Message,PostgresException p=>$"SQLSTATE {p.SqlState}",_=>ex.GetType().Name};
            Console.Error.WriteLine($"Enrolled abort-only D6C3B1 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static NpgsqlCommand Call(NpgsqlConnection c,NpgsqlTransaction tx,Guid session,Window d)
    {
        var q=new NpgsqlCommand("""
            SELECT migo_d6c3b1_fixture.abort_expired_pair(@venue,@court,@coach,
                tstzrange(@lo,@hi,'[)'),tstzrange(@lo,@hi,'[)'),@session)
            """,c,tx);
        q.Parameters.AddWithValue("venue",d.Venue);
        q.Parameters.AddWithValue("court",d.Court);
        q.Parameters.AddWithValue("coach",NpgsqlDbType.Uuid,(object?)d.Coach??DBNull.Value);
        q.Parameters.AddWithValue("session",session);
        q.Parameters.AddWithValue("lo",d.Start.AddSeconds(-Pad));
        q.Parameters.AddWithValue("hi",d.End.AddSeconds(Pad));
        return q;
    }

    private static async Task<DbError> ErrorAsync(NpgsqlCommand q,CancellationToken ct)
    {
        try
        {
            await q.ExecuteNonQueryAsync(ct);
            throw new ProofFailure("Abort-only ручка или ожидаемый отрицательный SQL неожиданно завершились успешно.");
        }
        catch(PostgresException p) { return new(p.SqlState,p.ConstraintName,p.MessageText); }
    }

    private static async Task NativeRowWaitAsync(NpgsqlConnection observer,int waiting,int blocking,Task pending,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT @owner=ANY(pg_blocking_pids(@actor)) AND EXISTS (
                SELECT FROM pg_locks waiter JOIN pg_locks blocker USING(transactionid)
                WHERE waiter.pid=@actor AND blocker.pid=@owner AND waiter.locktype='transactionid'
                   AND blocker.locktype='transactionid' AND NOT waiter.granted AND blocker.granted)
              AND (SELECT count(*) FROM pg_locks
                   WHERE pid=@actor AND locktype='advisory' AND objsubid=2 AND mode='ExclusiveLock' AND granted
                     AND ((classid=184161052 AND objid::bigint=(hashtext(@tenant)::bigint & 4294967295))
                          OR (classid=184161053 AND objid::bigint IN
                              ((hashtext(@tenant||':'||@court)::bigint & 4294967295),
                               (hashtext(@tenant||':'||@coach)::bigint & 4294967295)))))
                  =2+CASE WHEN hashtext(@tenant||':'||@court)=hashtext(@tenant||':'||@coach) THEN 0 ELSE 1 END
            """,observer);
        q.Parameters.AddWithValue("actor",waiting);
        q.Parameters.AddWithValue("owner",blocking);
        q.Parameters.AddWithValue("tenant",A.ToString("D"));
        q.Parameters.AddWithValue("court",Court.ToString("D"));
        q.Parameters.AddWithValue("coach",Coach.ToString("D"));
        using var witness=CancellationTokenSource.CreateLinkedTokenSource(ct);
        witness.CancelAfter(TimeSpan.FromMilliseconds(1400));
        while(await q.ExecuteScalarAsync(witness.Token)is not true)
        {
            Need(!pending.IsCompleted,"Probe завершился до фактического PG booking-row wait.");
            await Task.Delay(10,witness.Token);
        }
    }

    private static async Task SeedCandidateAsync(NpgsqlConnection owner,VerifiedVenueCalendarContext context,
        Guid admission,Guid[] venues,bool hold,CancellationToken ct)
    {
        var s=context.Session;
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
            Bind(q);
            q.Parameters.AddWithValue("session",s.SessionId);
            Need(await q.ExecuteNonQueryAsync(ct)==3,"Не создана живая независимая D1 сессия.");
        }
        foreach(var v in venues)
        {
            const string permit="""
                INSERT INTO migo_d6b2_fixture.permit(tenant_id,account_id,admission_id,venue_id)
                    VALUES (@tenant,@subject,@admission,@venue);
                """;
            await using var q=new NpgsqlCommand("""
                INSERT INTO migo_c1_read.venue_calendar_projection(tenant_id,venue_id) VALUES (@tenant,@venue) ON CONFLICT DO NOTHING;
                INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active) VALUES (@tenant,@subject,@venue,true);
                INSERT INTO migo_d2_scope.venue_admission(tenant_id,account_id,admission_id,venue_id)
                    VALUES (@tenant,@subject,@admission,@venue);
                """+(hold?permit:string.Empty),owner,tx);
            Bind(q);
            q.Parameters.AddWithValue("venue",v);
            Need(await q.ExecuteNonQueryAsync(ct)>=(hold?3:2),"Не созданы exact D2/fixture facts.");
        }
        await tx.CommitAsync(ct);

        void Bind(NpgsqlCommand q)
        {
            q.Parameters.AddWithValue("tenant",s.Scope.TenantId);
            q.Parameters.AddWithValue("subject",s.Scope.AccountId);
            q.Parameters.AddWithValue("admission",admission);
        }
    }

    private static async Task PastAsync(NpgsqlConnection c,DateTimeOffset until,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT clock_timestamp()>=@until",c);
        q.Parameters.AddWithValue("until",until);
        while(await q.ExecuteScalarAsync(ct)is not true)await Task.Delay(10,ct);
    }

    private static HolderTarget Target(Guid v,int n)=>new(v,Id(8,n),Id(9,n));
    private static VerifiedVenueCalendarContext Context(Guid tenant,int subject,int session)=>
        new(tenant==A?"fixture-a":"fixture-b",new(Id(5,session),new(tenant,Id(3,subject))));
    private static Guid Id(int family,int n)=>Guid.Parse($"{family}0000000-0000-0000-0000-{n:D12}");
    private static void Need(bool ok,string why){if(!ok)throw new ProofFailure(why);}
}

using System.Data;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    private readonly record struct PrewriteFacts(bool D1,bool D2,bool Hold)
    {
        internal bool Live=>D1&&D2&&Hold;
    }

    private readonly record struct PrewriteIdentity(Guid Subject,Guid Admission,Guid Session);
    private enum FencePhase { ReadBoundary,D2InactiveBeforeTenant,HoldAbsentBeforeTenant,
        D1ExpiredAfterTenant,D1ExpiredAfterResource,D1ExpiredAfterRow }
    private readonly record struct FenceObservation(FencePhase Phase,string Xid,int Pid,
        int TenantStarted,int PairsStarted,int ResourcesStarted,int RowsStarted);

    internal static async Task<int> RunManagedPrewriteRowAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var password=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(password))return 2;
        var stage="fixture";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(19));
            var ct=budget.Token;
            await using var source=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,proveNoReset:true,maxPool:1);
            await using var monitors=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,maxPool:2);
            await using var observer=await monitors.OpenConnectionAsync(ct);
            await using var blocker=await monitors.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(blocker,socket.Run,"migo_bootstrap",ct);
            var oldTtl=await OldExpiryAsync(observer,ct);

            stage="exact-row-blocker";
            await using var blockerTx=await blocker.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await BindTrustedOwnerAsync(blocker,blockerTx,ct);
            // Только независимый row-only blocker синтетической пробы, без tenant gate или изменения строки.
            Need(await LockHeldRootAsync(blocker,blockerTx,oldTtl,ct),"Независимый backend не заблокировал exact old row.");
            DateTimeOffset shortTtl;
            await using(var seed=await source.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(seed,socket.Run,"migo_bootstrap",ct);
                shortTtl=await MintAsync(seed,ShortOriginal,TimeSpan.FromMilliseconds(2600),ct);
            }
            var baseline=await ReadPolicyImageAsync(observer,ct);
            await AssertNoManagedCandidateAsync(observer,ct);
            await AssertGateAsync(observer,held:false,ct);
            Need(await D1FactsAsync(observer,ShortOriginal,Session,originalLive:true,ct),
                 "Нужны две действующие сессии одной exact D1 admission.");

            FenceObservation late;
            await using(var c=await source.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(c,socket.Run,"migo_bootstrap",ct);
                Need(new[]{observer.ProcessID,blocker.ProcessID,c.ProcessID}.Distinct().Count()==3,
                     "Нужны отдельные physical backend для пробы, blocker и observer.");
                using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
                var work=ObservePrewriteAsync(c,ShortOriginal,oldTtl,stop.Token);
                var blockerReleased=false;
                try
                {
                    stage="live-native-row-wait";
                    using(var ticks=new PeriodicTimer(TimeSpan.FromMilliseconds(12)))
                    {
                        while(!await NativePrewriteRowWaitAsync(observer,c.ProcessID,blocker.ProcessID,shortTtl,live:true,ct))
                        {
                            Need(!work.IsCompleted&&await ClockAsync(observer,null,ct)<shortTtl,
                                 "Нет native row wait при ещё живой оригинальной сессии.");
                            await ticks.WaitForNextTickAsync(ct);
                        }
                    }
                    await AssertGateAsync(observer,held:true,ct);
                    await UnchangedPolicyAsync(observer,baseline,ct);
                    stage="expired-still-native-row-wait";
                    await EnrolledHoldAvailabilityProof.WaitExpiryAsync(observer,shortTtl,ct);
                    Need(!work.IsCompleted
                         &&await NativePrewriteRowWaitAsync(observer,c.ProcessID,blocker.ProcessID,shortTtl,live:false,ct)
                         &&await D1FactsAsync(observer,ShortOriginal,Session,originalLive:false,ct),
                         "PG clock должен перевести только короткую сессию через TTL во время того же native wait.");
                    await UnchangedPolicyAsync(observer,baseline,ct);
                    await blockerTx.RollbackAsync(ct);
                    blockerReleased=true;
                    stage="post-row-fence";
                    late=await work;
                    Need(late.Phase==FencePhase.D1ExpiredAfterRow&&late.RowsStarted==1,
                         "После native row wait нужен именно отказ D1 на предзаписной границе.");
                }
                finally
                {
                    try
                    {
                        if(!blockerReleased)
                        {
                            using var releaseBudget=new CancellationTokenSource(TimeSpan.FromSeconds(4));
                            await blockerTx.RollbackAsync(releaseBudget.Token);
                        }
                    }
                    finally
                    {
                        if(!work.IsCompleted)await stop.CancelAsync();
                        try { await work; } catch(NpgsqlException) { } catch(OperationCanceledException) { }
                    }
                }
            }
            await AssertGateAsync(observer,held:false,ct);
            await UnchangedPolicyAsync(observer,baseline,ct);

            stage="fresh-separate-lease";
            await using(var fresh=await source.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(fresh,socket.Run,"migo_bootstrap",ct);
                var positive=await ObservePrewriteAsync(fresh,Session,oldTtl,ct);
                Need(positive.Phase==FencePhase.ReadBoundary&&positive.RowsStarted==1
                     &&positive.Xid!=late.Xid&&positive.Pid==late.Pid,
                     "Новый lease на том же чистом PID должен повторно наблюдать факты с действующей сессией в новом XID.");
            }
            await AssertGateAsync(observer,held:false,ct);
            await UnchangedPolicyAsync(observer,baseline,ct);
            await AssertNoManagedCandidateAsync(observer,ct);
            Console.WriteLine("C3B2D1C1 read fence: exact tenant gate, ordered real resource keys and native original booking-row wait. Original D1 live before and expired while blocked by PG clock, D2/Hold still true at post-row refusal in the same PID/xid8. Separate fresh lease on that PID with a long session of the same admission reaches only the read fence in a new XID.");
            Console.WriteLine("C3B2D1C1 rollback: trusted scoped bootstrap observations, no book/receipt/authority/witness/pin DML in either measured transaction. Explicit rollback, independently unchanged selected snapshots and clean original backend/gate. No writer ACL, COMMIT or earlier-lock expiry claim.");
            return 0;
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg?pg.SqlState:error.GetType().Name;
            Console.Error.WriteLine($"C3B2D1C1 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static Task<FenceObservation> ObservePrewriteAsync(NpgsqlConnection c,Guid session,
        DateTimeOffset oldTtl,CancellationToken ct)=>ObservePrewriteAsync(c,new PrewriteIdentity(Subject,Admission,session),oldTtl,ct);

    private static async Task<FenceObservation> ObservePrewriteAsync(NpgsqlConnection c,PrewriteIdentity identity,
        DateTimeOffset oldTtl,CancellationToken ct)
    {
        Need(System.Transactions.Transaction.Current is null,"Ambient transaction не входит в fixture.");
        var pid=c.ProcessID;
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        try
        {
            await BindTrustedOwnerAsync(c,tx,ct);
            // Назначение top-level XID и SELECT FOR UPDATE не означают DML над предметными таблицами.
            await using var ownXid=new NpgsqlCommand("SELECT pg_current_xact_id()::text",c,tx);
            var xid=await ownXid.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Нет исходного native xid8.");
            var tenantStarts=0;
            var pairStarts=0;
            var resourceStarts=0;
            var rowStarts=0;
            var initial=await ReadPrewriteFactsAsync(c,tx,identity,ct);
            Need(c.ProcessID==pid&&await SameLeaseAsync(c,tx,xid,ct),"До tenant gate нужен исходный lease.");
            if(initial.D1&&(initial.D2!=initial.Hold))
            {
                Need(await NoManagedAdmissionDispatchAsync(c,tx,ct),
                     "Ранний отказ не должен удерживать или ожидать tenant/resource/book lock.");
                return new(initial.D2?FencePhase.HoldAbsentBeforeTenant:FencePhase.D2InactiveBeforeTenant,
                    xid,pid,tenantStarts,pairStarts,resourceStarts,rowStarts);
            }
            Need(initial.Live,"До tenant gate требуются exact действующие D1/D2/Hold.");
            // Тот же арбитраж, который вызывает OwnerGateAsync после установки trusted LOCAL scope.
            tenantStarts++;
            Need(await ScalarBoolAsync(c,tx,"SELECT migo_c2_gate.lock_current_tenant()",ct),"Нет canonical tenant gate.");
            var afterTenant=await ReadPrewriteFactsAsync(c,tx,identity,ct);
            Need(afterTenant.D2&&afterTenant.Hold&&c.ProcessID==pid&&await SameLeaseAsync(c,tx,xid,ct),
                 "После tenant gate нужны отдельно действующие D2/Hold и исходный lease.");
            if(!afterTenant.D1)
            {
                Need(await TenantHeldBeforePairAsync(c,tx,ct),
                     "D1 после tenant wait должен видеть выданный exact gate до любого чтения книги или resource lock.");
                return new(FencePhase.D1ExpiredAfterTenant,xid,pid,tenantStarts,pairStarts,resourceStarts,rowStarts);
            }
            Need(await ObservePairAsync(),"До resource locks не подтверждена исходная exact пара.");
            var ordered=await PrewriteResourceKeysAsync(c,tx,ct);
            foreach(var key in ordered)
            {
                resourceStarts++;
                await LockPrewriteResourceAsync(c,tx,key,ct);
                var afterKey=await ReadPrewriteFactsAsync(c,tx,identity,ct);
                Need(afterKey.D2&&afterKey.Hold&&c.ProcessID==pid&&await SameLeaseAsync(c,tx,xid,ct),
                     "После resource wait нужны отдельно действующие D2/Hold и исходный lease.");
                if(!afterKey.D1)
                    return new(FencePhase.D1ExpiredAfterResource,xid,pid,tenantStarts,pairStarts,resourceStarts,rowStarts);
            }
            Need(await ObservePairAsync(),"До row wait не подтверждена исходная exact пара.");
            await NeedLiveAsync();
            rowStarts++;
            Need(await LockHeldRootAsync(c,tx,oldTtl,ct),"Native row lock не вернул ту же held row после ожидания.");
            Need(await SameLeaseAsync(c,tx,xid,ct)&&c.ProcessID==pid&&await ObservePairAsync(),
                 "После row wait нужны тот же lease и та же exact pair.");
            var facts=await ReadPrewriteFactsAsync(c,tx,identity,ct);
            Need(facts.D2&&facts.Hold,"После row wait нужны отдельно действующие D2/Hold.");
            // Это предзаписная граница: выхода в DML, candidate или receipt у пробы нет.
            return new(facts.Live?FencePhase.ReadBoundary:FencePhase.D1ExpiredAfterRow,xid,pid,tenantStarts,pairStarts,resourceStarts,rowStarts);

            Task<bool> ObservePairAsync()
            {
                pairStarts++;
                return ExactPrewritePairAsync(c,tx,oldTtl,ct);
            }

            async Task NeedLiveAsync()=>Need((await ReadPrewriteFactsAsync(c,tx,identity,ct)).Live
                 &&c.ProcessID==pid&&await SameLeaseAsync(c,tx,xid,ct),"До очередного lock требуются fresh exact D1/D2/Hold на том же lease.");
        }
        finally
        {
            await RollbackAndCheckManagedLeaseAsync(c,tx,pid);
        }
    }

    private static async Task<int[]> PrewriteResourceKeysAsync(NpgsqlConnection c,NpgsqlTransaction? tx,CancellationToken ct)
    {
        await using var map=new NpgsqlCommand("""
            SELECT array_agg(pg_catalog.hashtext(@tenant||':'||r.id::text))
            FROM unnest(@resources::uuid[]) AS r(id)
            """,c,tx);
        map.Parameters.AddWithValue("tenant",Tenant.ToString("D"));
        map.Parameters.AddWithValue("resources",Resources);
        return await map.ExecuteScalarAsync(ct)is int[] {Length:2} raw?PostgresLedgerInsert.OrderedKeys(raw):
            throw new ProofFailure("Нет двух resource keys исходной пары.");
    }

    private static async Task LockPrewriteResourceAsync(NpgsqlConnection c,NpgsqlTransaction tx,int key,CancellationToken ct)
    {
        await using var gate=new NpgsqlCommand("SELECT pg_catalog.pg_advisory_xact_lock(184161053,@key)",c,tx);
        gate.Parameters.AddWithValue("key",key);
        await gate.ExecuteNonQueryAsync(ct);
    }

    private static async Task BindTrustedOwnerAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await ControlAsync(c,tx,"SET LOCAL ROLE migo_owner",ct);
        Need(await PostgresVenueAuthority.BindTenantAsync(c,tx,Tenant,ct)
             &&await ScalarBoolAsync(c,tx,"""
                 SELECT session_user='migo_bootstrap' AND current_user='migo_owner'
                    AND current_setting('transaction_isolation')='read committed'
                    AND current_setting('transaction_read_only')='off'
                    AND row_security_active('migo_booking.booking'::regclass)
                    AND row_security_active('migo_session_store.verified_session'::regclass)
                 """,ct),"Нужен существующий trusted fixture owner, не новая роль/API.");
    }

    private static async Task<PrewriteFacts> ReadPrewriteFactsAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        PrewriteIdentity identity,CancellationToken ct)
    {
        // Диагностический comparator по D1/D2/Hold из d6c3b2c2a-authority-v1.sql.
        // Здесь pin неизменяем в приватном fixture-коде, не персистится и не даёт новых прав.
        await using var q=new NpgsqlCommand("""
            WITH seen AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS t)
            SELECT
              EXISTS(SELECT FROM migo_session_store.verified_session j
                JOIN migo_session_store.membership_admission m
                  ON (m.tenant_id,m.account_id,m.admission_id)=(j.tenant_id,j.account_id,j.admission_id)
                CROSS JOIN seen
                WHERE (j.tenant_id,j.account_id,j.admission_id,j.session_id)=(@t,@subject,@admission,@session)
                  AND m.revoked_at IS NULL AND j.revoked_at IS NULL AND m.admitted_at<=j.starts_at
                  AND j.starts_at<=seen.t AND seen.t<j.expires_at),
              EXISTS(SELECT FROM migo_d2_scope.venue_admission a
                JOIN migo_c1_read.tenant_state org ON org.tenant_id=a.tenant_id AND org.enabled
                JOIN migo_c1_read.venue_grant g
                  ON (g.tenant_id,g.account_id,g.venue_id)=(a.tenant_id,a.account_id,a.venue_id) AND g.active
                JOIN migo_c1_read.venue_calendar_projection v ON (v.tenant_id,v.venue_id)=(a.tenant_id,a.venue_id)
                WHERE (a.tenant_id,a.account_id,a.admission_id,a.venue_id)=(@t,@subject,@admission,@v)),
              EXISTS(SELECT FROM migo_d6b2_fixture.permit p
                WHERE (p.tenant_id,p.account_id,p.admission_id,p.venue_id)=(@t,@subject,@admission,@v))
            """,c,tx);
        q.Parameters.AddWithValue("t",Tenant);
        q.Parameters.AddWithValue("v",Venue);
        q.Parameters.AddWithValue("subject",identity.Subject);
        q.Parameters.AddWithValue("admission",identity.Admission);
        q.Parameters.AddWithValue("session",identity.Session);
        await using var r=await q.ExecuteReaderAsync(ct);
        Need(await r.ReadAsync(ct),"Нет трёх explicit authority facts в trusted fixture.");
        return new(r.GetBoolean(0),r.GetBoolean(1),r.GetBoolean(2));
    }

    private const string PrewriteRoot="""
        (b.tenant_id,b.id,b.current_snapshot_id,b.holder_venue_id,b.holder_account_id,b.holder_admission_id)
             =(@t,@old,@snapshot,@v,@previous,@previous_admission)
        AND b.state='held' AND b.expires_at=@until AND b.expires_at<=pg_catalog.clock_timestamp()
        """;

    private static async Task<bool> LockHeldRootAsync(NpgsqlConnection c,NpgsqlTransaction tx,DateTimeOffset ttl,
        CancellationToken ct,bool nowait=false)
    {
        await using var q=new NpgsqlCommand("SELECT b.id FROM migo_booking.booking b WHERE "+PrewriteRoot+
            " FOR UPDATE OF b"+(nowait?" NOWAIT":""),c,tx);
        BindPrewriteRoot(q,ttl);
        return await q.ExecuteScalarAsync(ct)is Guid locked&&locked==Old.Booking;
    }

    private static async Task<bool> ExactPrewritePairAsync(NpgsqlConnection c,NpgsqlTransaction tx,DateTimeOffset ttl,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            WITH expected AS (
                SELECT * FROM (VALUES
                    (@court,'court',@court_req,@court_alloc,@pads[1],@pads[2]),
                    (@coach,'coach',@coach_req,@coach_alloc,@pads[3],@pads[4])
                ) e(resource_id,kind,requirement_id,allocation_id,before_s,after_s)
            )
            SELECT EXISTS (SELECT FROM migo_booking.booking b
                JOIN migo_booking.booking_snapshot s
                  ON (s.tenant_id,s.booking_id,s.id,s.venue_id)=(b.tenant_id,b.id,b.current_snapshot_id,b.holder_venue_id)
                WHERE
            """+PrewriteRoot+"""
                  AND s.coach_required AND s.version=1 AND s.game=tstzrange(@start,@end,'[)')
                  AND 2=(SELECT count(*) FROM migo_booking.allocation a
                        WHERE (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=(s.tenant_id,s.booking_id,s.id,s.venue_id))
                  AND 2=(SELECT count(*) FROM migo_booking.allocation a JOIN expected e
                           ON (a.resource_id,a.kind,a.requirement_id,a.id)=(e.resource_id,e.kind,e.requirement_id,e.allocation_id)
                         WHERE (a.tenant_id,a.booking_id,a.snapshot_id,a.venue_id)=(s.tenant_id,s.booking_id,s.id,s.venue_id)
                           AND a.state='held' AND a.during=tstzrange(
                               lower(s.game)-make_interval(secs=>e.before_s),upper(s.game)+make_interval(secs=>e.after_s),'[)'))
            )
            """,c,tx);
        BindPrewriteRoot(q,ttl);
        q.Parameters.AddWithValue("court",Court);
        q.Parameters.AddWithValue("coach",Coach);
        q.Parameters.AddWithValue("court_req",Old.Reqs[0]);
        q.Parameters.AddWithValue("coach_req",Old.Reqs[1]);
        q.Parameters.AddWithValue("court_alloc",Old.Alloc[0]);
        q.Parameters.AddWithValue("coach_alloc",Old.Alloc[1]);
        q.Parameters.AddWithValue("pads",Pads);
        q.Parameters.AddWithValue("start",Intent.Start);
        q.Parameters.AddWithValue("end",Intent.End);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static void BindPrewriteRoot(NpgsqlCommand q,DateTimeOffset ttl)
    {
        q.Parameters.AddWithValue("t",Tenant);
        q.Parameters.AddWithValue("v",Venue);
        q.Parameters.AddWithValue("old",Old.Booking);
        q.Parameters.AddWithValue("snapshot",Old.Snapshot);
        q.Parameters.AddWithValue("previous",Previous);
        q.Parameters.AddWithValue("previous_admission",PreviousAdmission);
        q.Parameters.AddWithValue("until",ttl);
    }

    private static async Task<bool> NativePrewriteRowWaitAsync(NpgsqlConnection observer,int waiter,int blocker,
        DateTimeOffset expiry,bool live,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT (clock_timestamp()<@expiry)=@live AND @blocker=ANY(pg_blocking_pids(@waiter))
               AND EXISTS(SELECT FROM pg_locks w JOIN pg_locks h USING(transactionid)
                          WHERE w.pid=@waiter AND h.pid=@blocker AND w.locktype='transactionid'
                            AND h.locktype='transactionid' AND NOT w.granted AND h.granted)
               AND EXISTS(SELECT FROM pg_locks WHERE pid=@waiter AND relation='migo_booking.booking'::regclass
                            AND locktype='relation' AND mode='RowShareLock' AND granted)
               AND (SELECT count(*) FROM pg_locks WHERE pid=@waiter AND locktype='advisory' AND objsubid=2
                       AND mode='ExclusiveLock' AND granted
                       AND ((classid=184161052 AND objid::bigint=(hashtext(@tenant)::bigint & 4294967295))
                            OR (classid=184161053 AND objid::bigint IN
                              ((hashtext(@tenant||':'||@court)::bigint & 4294967295),
                               (hashtext(@tenant||':'||@coach)::bigint & 4294967295)))))
                    =2+CASE WHEN hashtext(@tenant||':'||@court)=hashtext(@tenant||':'||@coach) THEN 0 ELSE 1 END
            """,observer);
        q.Parameters.AddWithValue("waiter",waiter);
        q.Parameters.AddWithValue("blocker",blocker);
        q.Parameters.AddWithValue("expiry",expiry);
        q.Parameters.AddWithValue("live",live);
        q.Parameters.AddWithValue("tenant",Tenant.ToString("D"));
        q.Parameters.AddWithValue("court",Court.ToString("D"));
        q.Parameters.AddWithValue("coach",Coach.ToString("D"));
        return await q.ExecuteScalarAsync(ct)is true;
    }
}

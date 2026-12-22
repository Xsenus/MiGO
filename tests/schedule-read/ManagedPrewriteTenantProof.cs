using System.Data;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    private const string NoPairOrResourceLocks="""
        NOT EXISTS(SELECT FROM pg_locks WHERE pid=@waiter AND (
              (locktype='advisory' AND classid=184161053 AND objsubid=2)
              OR (locktype='relation' AND relation IN ('migo_booking.booking'::regclass,
                   'migo_booking.booking_snapshot'::regclass,'migo_booking.snapshot_requirement'::regclass,
                   'migo_booking.allocation'::regclass))))
        """;

    internal static async Task<int> RunManagedPrewriteTenantAsync(string path)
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
            await using var monitors=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,maxPool:3);
            await using var observer=await monitors.OpenConnectionAsync(ct);
            await using var tenantOwner=await monitors.OpenConnectionAsync(ct);
            await using var resourceOwner=await monitors.OpenConnectionAsync(ct);
            foreach(var c in new[]{observer,tenantOwner,resourceOwner})
                await PersistentBookingMoveProof.IdentityAsync(c,socket.Run,"migo_bootstrap",ct);
            var oldTtl=await OldExpiryAsync(observer,ct);
            var keys=await PrewriteResourceKeysAsync(observer,null,ct);
            Need(keys.Length==2&&keys[0]<keys[1],"Для пробы нужны два distinct sorted native ключа.");
            await using var resourceTx=await resourceOwner.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await LockPrewriteResourceAsync(resourceOwner,resourceTx,keys[0],ct);
            DateTimeOffset shortTtl;
            await using(var seed=await source.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(seed,socket.Run,"migo_bootstrap",ct);
                // Mint использует тот же gate, поэтому setup строго до запуска tenant blocker.
                shortTtl=await MintAsync(seed,ShortOriginal,TimeSpan.FromMilliseconds(2600),ct);
            }
            var baseline=await ReadPolicyImageAsync(observer,ct);
            await AssertNoManagedCandidateAsync(observer,ct);
            Need(await D1FactsAsync(observer,ShortOriginal,Session,originalLive:true,ct),
                 "Нужны две действующие сессии одной exact admission.");
            stage="exact-tenant-blocker";
            await using var tenantTx=await tenantOwner.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await OwnerGateAsync(tenantOwner,tenantTx,Tenant,ct);
            var tenantReleased=false;
            var resourceReleased=false;
            try
            {
                FenceObservation late;
                await using(var c=await source.OpenConnectionAsync(ct))
                {
                    await PersistentBookingMoveProof.IdentityAsync(c,socket.Run,"migo_bootstrap",ct);
                    Need(new[]{observer.ProcessID,tenantOwner.ProcessID,resourceOwner.ProcessID,c.ProcessID}.Distinct().Count()==4,
                         "Нужны четыре отдельные физические сессии.");
                    using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var work=ObservePrewriteAsync(c,ShortOriginal,oldTtl,stop.Token);
                    try
                    {
                        stage="live-native-tenant-wait";
                        await WaitForTenantFixtureAsync(observer,c.ProcessID,tenantOwner.ProcessID,resourceOwner.ProcessID,
                            keys[0],shortTtl,tenantWait:true,work,ct);
                        await UnchangedPolicyAsync(observer,baseline,ct);
                        stage="expired-still-native-tenant";
                        await EnrolledHoldAvailabilityProof.WaitExpiryAsync(observer,shortTtl,ct);
                        Need(!work.IsCompleted&&await NativeTenantFixtureWaitAsync(observer,c.ProcessID,tenantOwner.ProcessID,
                                 resourceOwner.ProcessID,keys[0],shortTtl,tenantWait:true,live:false,ct)
                             &&await D1FactsAsync(observer,ShortOriginal,Session,originalLive:false,ct),
                             "PG clock должен истечь только для short D1 во время ожидания того же tenant blocker.");

                        await tenantTx.RollbackAsync(ct);
                        tenantReleased=true;
                        stage="short-post-tenant-refusal";
                        late=await work.WaitAsync(TimeSpan.FromMilliseconds(1200),ct);
                        Need(late.Phase==FencePhase.D1ExpiredAfterTenant&&late.PairsStarted==0
                             &&late.ResourcesStarted==0&&late.RowsStarted==0,
                             "Требуется D1 отказ в acquired tenant gate до pair/resource/row dispatch.");
                        await AssertPrewriteResourceHeldAsync(observer,resourceOwner.ProcessID,keys[0],ct);
                        await AssertGateAsync(observer,held:false,ct);
                        await UnchangedPolicyAsync(observer,baseline,ct);
                    }
                    finally
                    {
                        try { if(!work.IsCompleted)await ReleaseBlockersAsync(); }
                        finally { await DrainPrewriteWorkAsync(work,stop); }
                    }
                }

                await using(var fresh=await source.OpenConnectionAsync(ct))
                {
                    await PersistentBookingMoveProof.IdentityAsync(fresh,socket.Run,"migo_bootstrap",ct);
                    using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var work=ObservePrewriteAsync(fresh,Session,oldTtl,stop.Token);
                    try
                    {
                        stage="long-first-native-resource";
                        await WaitForTenantFixtureAsync(observer,fresh.ProcessID,resourceOwner.ProcessID,resourceOwner.ProcessID,
                            keys[0],shortTtl,tenantWait:false,work,ct);
                        Need(await D1FactsAsync(observer,ShortOriginal,Session,originalLive:false,ct),
                             "Long same-admission сессия должна оставаться живой в native ожидании первого ресурса.");
                        await UnchangedPolicyAsync(observer,baseline,ct);
                        await resourceTx.RollbackAsync(ct);
                        resourceReleased=true;

                        stage="long-read-boundary";
                        var reached=await work;
                        Need(reached.Phase==FencePhase.ReadBoundary&&reached.PairsStarted==3
                             &&reached.ResourcesStarted==2&&reached.RowsStarted==1
                             &&reached.Xid!=late.Xid&&reached.Pid==late.Pid,
                             "Новый XID того же чистого physical lease должен дойти только до read fence.");
                    }
                    finally
                    {
                        try { if(!work.IsCompleted)await ReleaseBlockersAsync(); }
                        finally { await DrainPrewriteWorkAsync(work,stop); }
                    }
                }

                stage="independent-after-rollback";
                await UnchangedPolicyAsync(observer,baseline,ct);
                await AssertGateAsync(observer,held:false,ct);
                await AssertNoManagedCandidateAsync(observer,ct);
            }
            finally
            {
                await ReleaseBlockersAsync();
            }

            Console.WriteLine("C3B2D1C3 read fence: original short D1 live then expired by PG clock during the same exact native tenant wait. After release, the same PID/xid8 actually held the granted tenant gate and refused D1 with D2/Hold still true, zero pair/resource/row dispatch and no native book/resource locks.");
            Console.WriteLine("C3B2D1C3 rollback: independently held first resource genuinely blocked the live same-admission control on a new XID of the clean original backend; after release only the read fence was reached. Explicit rollback, independent selected snapshots and clean gate; no business/private DML, COMMIT or writer ACL.");
            return 0;

            async Task ReleaseBlockersAsync()
            {
                try
                {
                    if(!tenantReleased)
                    {
                        using var release=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await tenantTx.RollbackAsync(release.Token);
                        tenantReleased=true;
                    }
                }
                finally
                {
                    if(!resourceReleased)
                    {
                        using var release=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await resourceTx.RollbackAsync(release.Token);
                        resourceReleased=true;
                    }
                }
            }
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg?pg.SqlState:error.GetType().Name;
            Console.Error.WriteLine($"C3B2D1C3 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task<bool> TenantHeldBeforePairAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM pg_locks WHERE pid=@waiter AND locktype='advisory' AND classid=184161052
               AND objsubid=2 AND granted AND mode='ExclusiveLock' AND objid::bigint=(hashtext(@tenant)::bigint & 4294967295))
               AND
            """+" "+NoPairOrResourceLocks,c,tx);
        q.Parameters.AddWithValue("waiter",c.ProcessID);
        q.Parameters.AddWithValue("tenant",Tenant.ToString("D"));
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static async Task WaitForTenantFixtureAsync(NpgsqlConnection observer,int waiter,int blocker,int resourceOwner,
        int firstKey,DateTimeOffset expiry,bool tenantWait,Task pending,CancellationToken ct)
    {
        using var witness=CancellationTokenSource.CreateLinkedTokenSource(ct);
        witness.CancelAfter(TimeSpan.FromSeconds(2));
        using var ticks=new PeriodicTimer(TimeSpan.FromMilliseconds(12));
        while(!await NativeTenantFixtureWaitAsync(observer,waiter,blocker,resourceOwner,firstKey,expiry,tenantWait,
              live:true,witness.Token))
        {
            if(pending.IsCompleted)await pending;
            Need(!pending.IsCompleted,"Отсутствует различающий native tenant/first-resource wait.");
            await ticks.WaitForNextTickAsync(witness.Token);
        }
    }

    private static async Task<bool> NativeTenantFixtureWaitAsync(NpgsqlConnection observer,int waiter,int blocker,
        int resourceOwner,int firstKey,DateTimeOffset expiry,bool tenantWait,bool live,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            WITH keys AS MATERIALIZED (
                SELECT (hashtext(@tenant)::bigint & 4294967295) AS kt,(@first::bigint & 4294967295) AS kr
            )
            SELECT @blocker=ANY(pg_blocking_pids(@waiter))
              AND EXISTS(SELECT FROM pg_locks w JOIN pg_locks h
                    ON (w.locktype,w.classid,w.objid,w.objsubid)=(h.locktype,h.classid,h.objid,h.objsubid)
                    WHERE w.pid=@waiter AND h.pid=@blocker AND NOT w.granted AND h.granted
                      AND w.locktype='advisory' AND w.classid=(CASE WHEN @tenant_wait THEN 184161052 ELSE 184161053 END)::oid
                      AND w.objsubid=2 AND w.mode='ExclusiveLock' AND h.mode='ExclusiveLock'
                      AND w.objid::bigint=CASE WHEN @tenant_wait THEN k.kt ELSE k.kr END)
              AND EXISTS(SELECT FROM pg_locks h WHERE h.pid=@resource_owner AND h.granted
                    AND h.locktype='advisory' AND h.classid=184161053 AND h.objsubid=2 AND h.mode='ExclusiveLock'
                    AND h.objid::bigint=k.kr)
              AND CASE WHEN @tenant_wait THEN (clock_timestamp()<@expiry)=@live AND
            """+" "+NoPairOrResourceLocks+" "+"""
                  ELSE EXISTS(SELECT FROM pg_locks h WHERE h.pid=@waiter AND h.granted
                    AND h.locktype='advisory' AND h.classid=184161052 AND h.objsubid=2 AND h.mode='ExclusiveLock'
                    AND h.objid::bigint=k.kt)
                  AND EXISTS(SELECT FROM pg_locks WHERE pid=@waiter AND relation='migo_booking.booking'::regclass
                             AND locktype='relation' AND mode='AccessShareLock' AND granted)
                  AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=@waiter AND relation='migo_booking.booking'::regclass
                                 AND locktype='relation' AND mode='RowShareLock') END
            FROM keys k
            """,observer);
        q.Parameters.AddWithValue("waiter",waiter);
        q.Parameters.AddWithValue("blocker",blocker);
        q.Parameters.AddWithValue("resource_owner",resourceOwner);
        q.Parameters.AddWithValue("first",firstKey);
        q.Parameters.AddWithValue("tenant",Tenant.ToString("D"));
        q.Parameters.AddWithValue("tenant_wait",tenantWait);
        q.Parameters.AddWithValue("expiry",expiry);
        q.Parameters.AddWithValue("live",live);
        return await q.ExecuteScalarAsync(ct)is true;
    }
}

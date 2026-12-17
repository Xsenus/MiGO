using System.Data;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    internal static async Task<int> RunManagedPrewriteResourceAsync(string path)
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
            await using var first=await monitors.OpenConnectionAsync(ct);
            await using var next=await monitors.OpenConnectionAsync(ct);
            foreach(var c in new[]{observer,first,next})
                await PersistentBookingMoveProof.IdentityAsync(c,socket.Run,"migo_bootstrap",ct);
            var oldTtl=await OldExpiryAsync(observer,ct);
            var keys=await PrewriteResourceKeysAsync(observer,null,ct);
            Need(keys.Length==2&&keys[0]<keys[1],"Для различающего lock graph нужны два разных sorted native ключа.");

            stage="exact-blockers";
            await using var firstTx=await first.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await using var nextTx=await next.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            // Выделенные fixture blockers не занимают tenant gate и не меняют предметные rows.
            await LockPrewriteResourceAsync(first,firstTx,keys[0],ct);
            await BindTrustedOwnerAsync(next,nextTx,ct);
            await LockPrewriteResourceAsync(next,nextTx,keys[1],ct);
            Need(await LockHeldRootAsync(next,nextTx,oldTtl,ct),"Второй backend не удерживает exact old root.");
            var firstReleased=false;
            var nextReleased=false;
            try
            {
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
                     "Нужны две действующие сессии одной exact admission.");

                FenceObservation late;
                await using(var c=await source.OpenConnectionAsync(ct))
                {
                    await PersistentBookingMoveProof.IdentityAsync(c,socket.Run,"migo_bootstrap",ct);
                    Need(new[]{observer.ProcessID,first.ProcessID,next.ProcessID,c.ProcessID}.Distinct().Count()==4,
                         "Нужны четыре разные физические сессии.");
                    using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var work=ObservePrewriteAsync(c,ShortOriginal,oldTtl,stop.Token);
                    try
                    {
                        stage="live-first-key-wait";
                        await WaitForPrewriteKeyAsync(observer,c.ProcessID,first.ProcessID,next.ProcessID,keys,shortTtl,
                            onSecond:false,clockCheck:1,work,ct);
                        await UnchangedPolicyAsync(observer,baseline,ct);
                        stage="expired-still-first-key";
                        await EnrolledHoldAvailabilityProof.WaitExpiryAsync(observer,shortTtl,ct);
                        Need(!work.IsCompleted
                             &&await NativePrewriteKeyWaitAsync(observer,c.ProcessID,first.ProcessID,next.ProcessID,keys,shortTtl,
                                 onSecond:false,clockCheck:-1,ct)
                             &&await D1FactsAsync(observer,ShortOriginal,Session,originalLive:false,ct),
                             "PG clock должен истечь для short D1 при том же native первом resource wait.");
                        await firstTx.RollbackAsync(ct);
                        firstReleased=true;

                        stage="short-post-first-refusal";
                        late=await work.WaitAsync(TimeSpan.FromMilliseconds(1200),ct);
                        Need(late.Phase==FencePhase.D1ExpiredAfterResource&&late.ResourcesStarted==1&&late.RowsStarted==0,
                             "Нужен typed post-first D1 refusal: ровно одна начатая блокировка ресурса, ни одного row lock.");
                        await AssertNextKeyAndRowStillHeldAsync(observer,next.ProcessID,keys[1],oldTtl,ct);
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
                        stage="long-native-second-key";
                        await WaitForPrewriteKeyAsync(observer,fresh.ProcessID,next.ProcessID,next.ProcessID,keys,shortTtl,
                            onSecond:true,clockCheck:0,work,ct);
                        Need(await D1FactsAsync(observer,ShortOriginal,Session,originalLive:false,ct),
                             "Отдельная длинная сессия той же admission должна оставаться живой при втором wait.");
                        await AssertNextKeyAndRowStillHeldAsync(observer,next.ProcessID,keys[1],oldTtl,ct);
                        await UnchangedPolicyAsync(observer,baseline,ct);
                        await nextTx.RollbackAsync(ct);
                        nextReleased=true;

                        stage="long-read-boundary";
                        var reached=await work;
                        Need(reached.Phase==FencePhase.ReadBoundary&&reached.ResourcesStarted==2&&reached.RowsStarted==1
                             &&reached.Xid!=late.Xid&&reached.Pid==late.Pid,
                             "Нужна та же чистая физическая сессия с новым XID и только read boundary.");
                    }
                    finally
                    {
                        try { if(!work.IsCompleted)await ReleaseBlockersAsync(); }
                        finally { await DrainPrewriteWorkAsync(work,stop); }
                    }
                }

                stage="independent-after-rollback";
                await AssertGateAsync(observer,held:false,ct);
                await UnchangedPolicyAsync(observer,baseline,ct);
                await AssertNoManagedCandidateAsync(observer,ct);
            }
            finally
            {
                await ReleaseBlockersAsync();
            }
            Console.WriteLine("C3B2D1C2 read fence: short original D1 was live waiting on the first ordered native resource key, then expired by PG clock under that exact blocker. After release the same PID/xid8 refused with D2/Hold still true, one resource lock started and no row attempt. The next key and exact old row remained blocked.");
            Console.WriteLine("C3B2D1C2 rollback: independently live same-admission session on a fresh XID actually waited on that second key and reached only the read fence after release. Trusted bootstrap, explicit rollback and unchanged selected snapshots/clean reuse, no business or private DML, no COMMIT or writer ACL.");
            return 0;

            async Task ReleaseBlockersAsync()
            {
                try
                {
                    if(!firstReleased)
                    {
                        using var release=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await firstTx.RollbackAsync(release.Token);
                        firstReleased=true;
                    }
                }
                finally
                {
                    if(!nextReleased)
                    {
                        using var release=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await nextTx.RollbackAsync(release.Token);
                        nextReleased=true;
                    }
                }
            }
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg?pg.SqlState:error.GetType().Name;
            Console.Error.WriteLine($"C3B2D1C2 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task DrainPrewriteWorkAsync(Task<FenceObservation> task,CancellationTokenSource stop)
    {
        if(!task.IsCompleted)await stop.CancelAsync();
        try { await task; } catch(NpgsqlException) { } catch(OperationCanceledException) { }
    }

    private static async Task WaitForPrewriteKeyAsync(NpgsqlConnection observer,int waiter,int blocker,int nextOwner,int[] keys,
        DateTimeOffset expiry,bool onSecond,int clockCheck,Task pending,CancellationToken ct)
    {
        using var witness=CancellationTokenSource.CreateLinkedTokenSource(ct);
        witness.CancelAfter(TimeSpan.FromSeconds(2));
        using var ticks=new PeriodicTimer(TimeSpan.FromMilliseconds(12));
        while(!await NativePrewriteKeyWaitAsync(observer,waiter,blocker,nextOwner,keys,expiry,onSecond,clockCheck,witness.Token))
        {
            if(pending.IsCompleted)await pending;
            Need(!pending.IsCompleted,"Отсутствует различающий native resource wait.");
            await ticks.WaitForNextTickAsync(witness.Token);
        }
    }

    private static async Task<bool> NativePrewriteKeyWaitAsync(NpgsqlConnection observer,int waiter,int blocker,int nextOwner,
        int[] keys,DateTimeOffset expiry,bool onSecond,int clockCheck,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            WITH keys AS MATERIALIZED (
                SELECT (@first::bigint & 4294967295) AS k1,(@next::bigint & 4294967295) AS k2,
                       (hashtext(@tenant)::bigint & 4294967295) AS tenant
            )
            SELECT (@clock_check=0 OR (clock_timestamp()<@expiry)=(@clock_check>0))
              AND @blocker=ANY(pg_blocking_pids(@waiter))
              AND EXISTS(SELECT FROM pg_locks w JOIN pg_locks h
                    ON (w.locktype,w.classid,w.objid,w.objsubid)=(h.locktype,h.classid,h.objid,h.objsubid)
                    WHERE w.pid=@waiter AND h.pid=@blocker AND NOT w.granted AND h.granted
                      AND w.locktype='advisory' AND w.classid=184161053 AND w.objsubid=2
                      AND w.mode='ExclusiveLock' AND h.mode='ExclusiveLock'
                      AND w.objid::bigint=CASE WHEN @on_second THEN k.k2 ELSE k.k1 END)
              AND EXISTS(SELECT FROM pg_locks h WHERE h.pid=@next_owner AND h.granted
                    AND h.locktype='advisory' AND h.classid=184161053 AND h.objsubid=2 AND h.mode='ExclusiveLock'
                    AND h.objid::bigint=k.k2)
              AND EXISTS(SELECT FROM pg_locks h WHERE h.pid=@waiter AND h.granted
                    AND h.locktype='advisory' AND h.classid=184161052 AND h.objsubid=2 AND h.mode='ExclusiveLock'
                    AND h.objid::bigint=k.tenant)
              AND CASE WHEN @on_second THEN EXISTS (SELECT FROM pg_locks h WHERE h.pid=@waiter AND h.granted
                    AND h.locktype='advisory' AND h.classid=184161053 AND h.objsubid=2 AND h.mode='ExclusiveLock'
                    AND h.objid::bigint=k.k1)
                  ELSE NOT EXISTS (SELECT FROM pg_locks h WHERE h.pid=@waiter
                    AND h.locktype='advisory' AND h.classid=184161053 AND h.objsubid=2 AND h.objid::bigint=k.k2) END
              AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=@waiter AND relation='migo_booking.booking'::regclass
                             AND locktype='relation' AND mode='RowShareLock')
            FROM keys k
            """,observer);
        q.Parameters.AddWithValue("waiter",waiter);
        q.Parameters.AddWithValue("blocker",blocker);
        q.Parameters.AddWithValue("next_owner",nextOwner);
        q.Parameters.AddWithValue("first",keys[0]);
        q.Parameters.AddWithValue("next",keys[1]);
        q.Parameters.AddWithValue("tenant",Tenant.ToString("D"));
        q.Parameters.AddWithValue("on_second",onSecond);
        q.Parameters.AddWithValue("clock_check",clockCheck);
        q.Parameters.AddWithValue("expiry",expiry);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static async Task AssertPrewriteResourceHeldAsync(NpgsqlConnection observer,int owner,int key,CancellationToken ct)
    {
        await using(var held=new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM pg_locks WHERE pid=@blocker AND locktype='advisory'
               AND classid=184161053 AND objsubid=2 AND granted AND mode='ExclusiveLock'
               AND objid::bigint=(@key::bigint & 4294967295))
            """,observer))
        {
            held.Parameters.AddWithValue("blocker",owner);
            held.Parameters.AddWithValue("key",key);
            Need(await held.ExecuteScalarAsync(ct)is true,"Exact resource key уже свободен.");
        }
    }

    private static async Task AssertNextKeyAndRowStillHeldAsync(NpgsqlConnection observer,int nextOwner,int key,
        DateTimeOffset ttl,CancellationToken ct)
    {
        await AssertPrewriteResourceHeldAsync(observer,nextOwner,key,ct);
        await using var tx=await observer.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        try
        {
            await BindTrustedOwnerAsync(observer,tx,ct);
            try
            {
                await LockHeldRootAsync(observer,tx,ttl,ct,nowait:true);
                throw new ProofFailure("Exact old row не подтвердилась заблокированной через NOWAIT.");
            }
            catch(PostgresException error) when(error.SqlState==PostgresErrorCodes.LockNotAvailable) { }
        }
        finally
        {
            await RollbackAndCheckManagedLeaseAsync(observer,tx,observer.ProcessID);
        }
    }
}

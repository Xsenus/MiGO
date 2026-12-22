using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    internal static async Task<int> RunManagedLateEditionAsync(string path)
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
            await using var observations=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,maxPool:1);
            await using var observer=await observations.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            var oldTtl=await OldExpiryAsync(observer,ct);
            var notionalDeadline=(await ClockAsync(observer,null,ct)).AddMinutes(2);
            var site=await PolicyDayAsync(observer,Tenant,Venue,ct);
            await using(var seed=await source.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(seed,socket.Run,"migo_bootstrap",ct);
                await MintAsync(seed,Alternate,TimeSpan.FromMinutes(10),ct);
                await PublishAsync(seed,site,1,Edition.ShortLease,ct);
            }
            var baseline=await ReadPolicyImageAsync(observer,ct);
            using var caller=CancellationTokenSource.CreateLinkedTokenSource(ct);
            var probe=new ManagedExpiryAdapter(source,socket.Run,observer.ProcessID);
            var work=probe.RunAsync(oldTtl,notionalDeadline,caller.Token);
            try
            {
                stage="await-late-phase";
                var first=await Task.WhenAny(probe.LateEditionObserved,work).WaitAsync(ct);
                if(first==work)
                    await work;
                Need(probe.LateEditionObserved.IsCompletedSuccessfully&&!work.IsCompleted&&!caller.IsCancellationRequested,
                     "Адаптер должен ждать caller отмену только после физического release и поздней D5 проверки.");

                stage="independent-before-cancel";
                Need(await D1FactsAsync(observer,Session,Alternate,originalLive:true,ct)
                     &&await ClockAsync(observer,null,ct)<notionalDeadline,
                     "В момент позднего запрета живы original D1 и только условный candidate deadline в witness.");
                Need(await CanonicalCutoffExpiredAsync(observer,ct),"Независимый PG clock не подтвердил позднее истечение edition.");
                await AssertGateAsync(observer,held:true,ct);
                await UnchangedPolicyAsync(observer,baseline,ct);

                stage="caller-cancel";
                caller.Cancel();
                await work;
            }
            finally
            {
                // И при отказе независимой проверки не оставляем pending lease/задачу.
                caller.Cancel();
                if(!work.IsCompletedSuccessfully)
                    await work;
            }
            stage="independent-after-rollback";
            await AssertGateAsync(observer,held:false,ct);
            await UnchangedPolicyAsync(observer,baseline,ct);
            Console.WriteLine("C3B2D1A managed: actual provisional old 1+2 and native stamps; exact restricted SQL and independent native-row AvailabilityGate both Eligible in original PID/xid8 before sealed cutoff. PG clock then expires only edition, StillCurrent false in same lease; original D1/notional candidate cutoff live. No later occupancy, candidate or receipt.");
            Console.WriteLine("C3B2D1A rollback: actual caller token cancelled at private post-read boundary (not in-flight SQL or network). Adapter verifies explicit bounded rollback with independent token and same clean physical lease; separate book/policy/auth/receipt baseline and gate unchanged. No COMMIT or forced deferred event.");
            return 0;
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg?pg.SqlState:error.GetType().Name;
            Console.Error.WriteLine($"C3B2D1A runtime: {stage}: {safe}");
            return 1;
        }
    }

    // Закрытый одноразовый test adapter. Владеет lease/tx, не принимает их от caller.
    // Сигнал только о фазе: никакого доступа к соединению/данным, обратного callback или разрешения продолжить запись.
    private sealed class ManagedExpiryAdapter(NpgsqlDataSource bootstrap,string run,int observerPid)
    {
        private readonly TaskCompletionSource late=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task LateEditionObserved=>late.Task;

        internal async Task RunAsync(DateTimeOffset oldTtl,DateTimeOffset notionalDeadline,CancellationToken caller)
        {
            Need(System.Transactions.Transaction.Current is null,"Ambient transaction не входит в managed fixture.");
            await using var c=await bootstrap.OpenConnectionAsync(caller);
            await PersistentBookingMoveProof.IdentityAsync(c,run,"migo_bootstrap",caller);
            var pid=c.ProcessID;
            Need(pid!=observerPid,"Observer и managed adapter должны использовать разные physical backend.");
            await using var tx=await BorrowAsync(c,caller);
            var reachedLate=false;
            var callerCancelled=false;
            try
            {
                Need(await ScalarBoolAsync(c,tx,"SELECT current_setting('transaction_read_only')='off'",caller),
                     "Managed fixture обязан владеть собственной RC/RW транзакцией для provisional release.");
                var xid=await StartPolicyAsync(c,tx,oldTtl,notionalDeadline,caller);
                var pin=await PinPolicyAsync(c,tx,1,caller);
                var pair=await OriginalDemandAsync(c,tx,caller);

                await ReleaseAsync(c,tx,caller);
                await PendingAsync(c,tx,xid,3,false,notionalDeadline,caller);
                await AssertReleasedRowsAsync(c,tx,xid,caller);
                // PendingAsync сверяет actual native stamps под bootstrap; scoped readers возвращаем отдельно.
                var availability=await CompareScopedAvailabilityAsync(c,tx,xid,pin.Revision,pair,OriginalRead,caller);
                Need(availability==new ReadObservation(AvailabilityDecision.Eligible,2,2),
                     "Обе ветви должны увидеть Eligible только после actual release 1+2.");
                var edition=new PostgresEffectiveAvailability(c,tx);
                Need(await edition.StillCurrentAsync(Tenant,Venue,pin.Revision,caller)
                     &&await ClockAsync(c,tx,caller)<pin.Until,
                     "Pinned edition должна ещё быть current после фактического Eligible.");
                using(var ticks=new PeriodicTimer(TimeSpan.FromMilliseconds(20)))
                {
                    while(await ClockAsync(c,tx,caller)<pin.Until)
                        await ticks.WaitForNextTickAsync(caller);
                }
                // После достижения cutoff только сверка edition lease, не повторяя occupancy.
                Need(!await edition.StillCurrentAsync(Tenant,Venue,pin.Revision,caller)
                     &&await ClockAsync(c,tx,caller)<notionalDeadline&&await SameLeaseAsync(c,tx,xid,caller),
                     "После реального cutoff тот же native XID должен отклонить только edition lease.");
                caller.ThrowIfCancellationRequested();
                reachedLate=true;
                late.SetResult();
                // На этой границе нет запроса в полёте. Таймер не доказывает истечение: оно уже снято PG clock.
                await Task.Delay(Timeout.InfiniteTimeSpan,caller);
                throw new ProofFailure("Ожидалась подтверждённая отмена вызывающего.");
            }
            catch(OperationCanceledException ex) when(reachedLate&&caller.IsCancellationRequested&&ex.CancellationToken==caller)
            {
                callerCancelled=true;
            }
            finally
            {
                await RollbackAndCheckManagedLeaseAsync(c,tx,pid);
            }
            Need(callerCancelled,"Откат не подтверждает именно caller отмену после late observation.");
        }
    }

    private static async Task RollbackAndCheckManagedLeaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,int pid)
    {
        // Не наследуем caller token. Если clean lease не доказан, fixture pool не переиспользуем.
        using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            await tx.RollbackAsync(cleanup.Token);
            Need(c.ProcessID==pid&&await ScalarBoolAsync(c,null,$"""
                SELECT session_user=current_user AND pg_current_xact_id_if_assigned() IS NULL
                   AND nullif(current_setting('migo.tenant_id',true),'') IS NULL
                   AND nullif(current_setting('{StampName}',true),'') IS NULL
                   AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.witness)
                   AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.stamp)
                   AND NOT EXISTS(SELECT FROM migo_c3b2c2b_late.policy_pin)
                   AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
                """,cleanup.Token),"Не подтверждён тот же clean physical lease после bounded rollback.");
        }
        catch
        {
            NpgsqlConnection.ClearPool(c);
            throw;
        }
    }

    private static async Task<bool> CanonicalCutoffExpiredAsync(NpgsqlConnection observer,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            WITH latest AS MATERIALIZED (
                SELECT revision FROM migo_d5_availability.publication WHERE (tenant_id,venue_id)=(@t,@v)
                ORDER BY revision DESC LIMIT 1
            )
            SELECT EXISTS(SELECT FROM latest l JOIN migo_d5_availability.edition e
                ON (e.tenant_id,e.venue_id,e.revision)=(@t,@v,l.revision)
                WHERE e.revision=1 AND clock_timestamp()>=e.valid_until)
            """,observer);
        Common(q);
        return await q.ExecuteScalarAsync(ct)is true;
    }
}

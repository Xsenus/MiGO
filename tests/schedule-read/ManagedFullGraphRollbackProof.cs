using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    internal static async Task<int> RunManagedFullGraphAsync(string path)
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
            await using(var seed=await source.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(seed,socket.Run,"migo_bootstrap",ct);
                await PublishAsync(seed,await PolicyDayAsync(observer,Tenant,Venue,ct),1,Edition.Normal,ct);
            }
            var oldTtl=await OldExpiryAsync(observer,ct);
            var candidate=(await ClockAsync(observer,null,ct)).AddMinutes(2);
            // Exact baseline уже содержит unrelated prior receipt; Key проверяем отдельно до входа в lease.
            var baseline=await ReadPolicyImageAsync(observer,ct);
            await AssertNoManagedCandidateAsync(observer,ct);
            await AssertGateAsync(observer,held:false,ct);

            using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
            var probe=new ManagedGraphAdapter(source,socket.Run,observer.ProcessID);
            var work=probe.RunAsync(oldTtl,candidate,stop.Token);
            var observed=false;
            var faultConfirmed=false;
            try
            {
                stage="await-full-graph";
                var first=await Task.WhenAny(probe.FullGraphObserved,work).WaitAsync(ct);
                if(first==work)
                    await work;
                Need(probe.FullGraphObserved.IsCompletedSuccessfully&&!work.IsCompleted,
                     "Нужна достигнутая закрытая фаза полного графа до искусственного отказа.");
                stage="independent-while-pending";
                await AssertGateAsync(observer,held:true,ct);
                await UnchangedPolicyAsync(observer,baseline,ct);
                await AssertNoManagedCandidateAsync(observer,ct);
                ct.ThrowIfCancellationRequested();
                observed=true;
                probe.AcknowledgeObservation();

                stage="named-fixture-fault-and-clean-lease";
                try { await work; }
                catch(ManagedPostGraphFault) when(observed)
                {
                    faultConfirmed=true;
                }
                Need(faultConfirmed,"Нужен именно фиксированный test fault после полной pending формы и clean rollback.");
            }
            finally
            {
                // Не оставляем выполняющуюся задачу/lease и на ошибочном пути внешней проверки.
                stop.Cancel();
                try { await work; }
                catch(ManagedPostGraphFault) when(observed) { }
                catch(OperationCanceledException ex) when(!observed&&ex.CancellationToken==stop.Token) { }
            }
            stage="independent-after-rollback";
            await AssertGateAsync(observer,held:false,ct);
            await UnchangedPolicyAsync(observer,baseline,ct);
            await AssertNoManagedCandidateAsync(observer,ct);
            Console.WriteLine("C3B2D1B managed: actual original 1+2 released; exact restricted SQL and native-row AvailabilityGate both Eligible before candidate DML on one PID/xid8. Actual exact new root, snapshot, two requirements, two allocations and typed receipt complete ten native stamps under live edition.");
            Console.WriteLine("C3B2D1B rollback: independent backend saw unchanged book/auth/policy/history with pending gate held, then the same baseline and released gate after a named fixture fault and explicit bounded rollback on the clean original lease. No candidate or receipt persisted, no COMMIT or forced deferred event.");
            return 0;
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg?pg.SqlState:error.GetType().Name;
            Console.Error.WriteLine($"C3B2D1B runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task AssertNoManagedCandidateAsync(NpgsqlConnection observer,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT FROM migo_booking.booking WHERE (tenant_id,id)=(@t,@new))
               AND NOT EXISTS(SELECT FROM migo_hold_history.receipt
                              WHERE (tenant_id,subject_id,operation,key_digest)=(@t,@subject,'hold_replace',@key))
            """,observer);
        Common(q);
        Need(await q.ExecuteScalarAsync(ct)is true,"Independent backend увидел candidate или новую typed receipt.");
    }

    private sealed class ManagedPostGraphFault : Exception;

    // Одноразовый test adapter сам владеет lease/tx. Rendezvous сообщает только фазу;
    // ответ независимого наблюдателя ведёт исключительно к фиксированному test fault, не к SQL.
    private sealed class ManagedGraphAdapter(NpgsqlDataSource bootstrap,string run,int observerPid)
    {
        private readonly TaskCompletionSource graph=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource observed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task FullGraphObserved=>graph.Task;
        internal void AcknowledgeObservation()=>observed.SetResult();

        internal async Task RunAsync(DateTimeOffset oldTtl,DateTimeOffset candidate,CancellationToken caller)
        {
            Need(System.Transactions.Transaction.Current is null,"Ambient transaction не входит в managed fixture.");
            await using var c=await bootstrap.OpenConnectionAsync(caller);
            await PersistentBookingMoveProof.IdentityAsync(c,run,"migo_bootstrap",caller);
            var pid=c.ProcessID;
            Need(pid!=observerPid,"Observer и managed adapter должны использовать разные physical backend.");
            await using var tx=await BorrowAsync(c,caller);
            try
            {
                Need(await ScalarBoolAsync(c,tx,"""
                    SELECT current_setting('transaction_isolation')='read committed'
                       AND current_setting('transaction_read_only')='off'
                    """,caller),"Managed fixture обязан владеть собственной RC/RW транзакцией.");
                var xid=await StartPolicyAsync(c,tx,oldTtl,candidate,caller);
                var pin=await PinPolicyAsync(c,tx,1,caller);
                var pair=await OriginalDemandAsync(c,tx,caller);

                await ReleaseAsync(c,tx,caller);
                await PendingAsync(c,tx,xid,3,false,candidate,caller);
                await AssertReleasedRowsAsync(c,tx,xid,caller);
                var availability=await CompareScopedAvailabilityAsync(c,tx,xid,pin.Revision,pair,OriginalRead,caller);
                var edition=new PostgresEffectiveAvailability(c,tx);
                Need(availability==new ReadObservation(AvailabilityDecision.Eligible,2,2)
                     &&await edition.StillCurrentAsync(Tenant,Venue,pin.Revision,caller)
                     &&await SameLeaseAsync(c,tx,xid,caller),
                     "До candidate DML обе ветви должны увидеть Eligible в исходной current edition и на том же lease.");

                // Trusted disposable bootstrap, не новый допуск D1/D2/Hold. New и Key фиксированы для fresh fixture.
                await CreateAsync(c,tx,Tenant,New,new(Subject,Admission),candidate,caller);
                await ReceiptAsync(c,tx,New,Key,IntentDigest,caller);
                await PendingAsync(c,tx,xid,10,true,candidate,caller);
                Need(await PinnedPolicyAsync(c,tx,pin,caller)
                     &&await edition.StillCurrentAsync(Tenant,Venue,pin.Revision,caller)
                     &&await SameLeaseAsync(c,tx,xid,caller),
                     "Полный граф должен наблюдаться в той же current edition и на том же lease.");

                caller.ThrowIfCancellationRequested();
                graph.SetResult();
                await observed.Task.WaitAsync(caller);
                throw new ManagedPostGraphFault();
            }
            finally
            {
                await RollbackAndCheckManagedLeaseAsync(c,tx,pid);
            }
        }
    }
}

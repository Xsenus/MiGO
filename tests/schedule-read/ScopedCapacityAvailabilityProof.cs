using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    private readonly record struct CapacityReadCase(DateTimeOffset Start,DateTimeOffset End,int CoachBefore,int CoachAfter,
        int CourtRows,int CoachRows,ReadObservation Expected);

    internal static async Task<int> RunScopedCapacityAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var password=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(password))return 2;
        var stage="seed";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(19));
            var ct=budget.Token;
            await using var src=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,proveNoReset:true,maxPool:2);
            await using var owner=await src.OpenConnectionAsync(ct);
            await using var observer=await src.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            Need(owner.ProcessID!=observer.ProcessID,"Нужен отдельный backend для native physical counts.");
            var n=ScheduleReadLimits.LedgerEntries;
            Need(n==256,"Границы этой проверенной матрицы — 256/257/258.");
            var day=await PolicyDayAsync(observer,Tenant,Venue,ct);
            var start=day.Start.AddHours(15);
            await using(var seed=await owner.BeginTransactionAsync(ct))
            {
                await SharedTenantGateAsync(owner,seed,Tenant,ct);
                await PostgresLedgerInsert.LockAsync(owner,seed,Tenant,Resources,ct);
                // То же семя, что в #68; здесь одна дополнительная непересекающаяся confirmed пара
                // различает чтение LIMIT 257 и неограниченный COUNT. D5 вне перерывов A1.
                await D5DecisionParityProof.SeedCapacityRowsAsync(owner,seed,day,start,n+2,ct);
                await WriteLockedEditionAsync(owner,seed,day,1,Edition.SplitOpening,ct);
                await seed.CommitAsync(ct);
            }
            var baseline=await SharedImageAsync(observer,ct);
            var free=start.AddMinutes(n+1).AddSeconds(30);
            var end=start.AddMinutes(n+2);
            CapacityReadCase[] cases=[
                new(start,start.AddMinutes(n),0,0,n,n,new(AvailabilityDecision.Occupied,1,1)),
                new(start,start.AddMinutes(n+1),0,0,n+1,n+1,new(AvailabilityDecision.Unavailable,1,1)),
                new(start,start.AddMinutes(n),0,60,n,n+1,new(AvailabilityDecision.Occupied,1,1)),
                new(free,end,(n-1)*60+30,0,0,n,new(AvailabilityDecision.Occupied,2,2)),
                new(free,end,n*60+30,0,0,n+1,new(AvailabilityDecision.Unavailable,2,2)),
                new(free,end,(n+1)*60+30,0,0,n+2,new(AvailabilityDecision.Unavailable,2,2))
            ];
            var seenXids=new HashSet<string>(StringComparer.Ordinal);
            for(var i=0;i<cases.Length;i++)
            {
                stage=$"case-{i+1}";
                var test=cases[i];
                await using(var tx=await owner.BeginTransactionAsync(ct))
                {
                    await SharedTenantGateAsync(owner,tx,Tenant,ct);
                    await PostgresLedgerInsert.LockAsync(owner,tx,Tenant,Resources,ct);
                    var xid=await PinScopedDemandAsync(owner,tx,test.Start,test.End,0,0,test.CoachBefore,test.CoachAfter,ct);
                    Need(seenXids.Add(xid),"У каждого immutable demand должен быть отдельный native xid8.");
                    var (revision,pair)=await ReadSharedDemandAsync(owner,tx,ct);
                    Need(pair[0]==new ReleaseResource(Court,new(test.Start,test.End)) &&
                         pair[1]==new ReleaseResource(Coach,new(test.Start.AddSeconds(-test.CoachBefore),
                             test.End.AddSeconds(test.CoachAfter))),"Pin не соответствует единственному exact padded диапазону.");
                    Need(await PhysicalCountAsync(observer,pair[0],ct)==test.CourtRows &&
                         await PhysicalCountAsync(observer,pair[1],ct)==test.CoachRows,
                         "Независимый PostgreSQL count не подтверждает физическую occupancy матрицу.");
                    await AssertGateAsync(observer,held:true,ct);

                    // Обе ветви обходят resource строго в исходном порядке. Policy calls и occupancy
                    // calls измеряются отдельно, до дополнительной контрольной выборки sentinel.
                    var actual=await CompareScopedAvailabilityAsync(owner,tx,xid,revision,pair,SharedRead,ct);
                    Need(actual==test.Expected,"Не совпало решение, количество policy или occupancy checks.");
                    if(test.CoachRows==n+2)
                    {
                        await ControlAsync(owner,tx,$"SET LOCAL ROLE {SharedRead.OccupancyRole}",ct);
                        Need(await ReadScopedCountAsync(owner,tx,Tenant,pair[1],SharedRead,ct)==n+1 &&
                             await ScalarBoolAsync(owner,tx,"SELECT row_security_active('migo_booking.allocation'::regclass)",ct),
                             "Для physical 258 exact restricted SQL должен вернуть sentinel 257, не полный count.");
                        await ControlAsync(owner,tx,"SET LOCAL ROLE migo_owner",ct);
                    }
                    var (sameRevision,same)=await ReadSharedDemandAsync(owner,tx,ct);
                    Need(revision==sameRevision&&pair.AsSpan().SequenceEqual(same)&&await SameLeaseAsync(owner,tx,xid,ct),
                         "Demand или native lease изменились во время сравнения.");
                    Need(await SharedImageAsync(observer,ct)==baseline,"До rollback книга, policy и receipts уже изменились.");
                    await tx.RollbackAsync(ct);
                }
                await AssertGateAsync(observer,held:false,ct);
                Need(await SharedImageAsync(observer,ct)==baseline && await ScalarBoolAsync(owner,null,"""
                    SELECT session_user=current_user AND pg_current_xact_id_if_assigned() IS NULL
                      AND nullif(current_setting('migo.tenant_id',true),'') IS NULL
                      AND NOT EXISTS(SELECT FROM migo_c2c2_read_scope.demand)
                      AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
                    """,ct),"После каждого rollback нужны неизменный baseline и чистый lease.");
            }
            Console.WriteLine("C3B2C2C3 capacity: same narrow C2C2 scopes and six immutable native xid8 demands; independent physical court 256 Busy and 257 Unavailable, free court reaches coach 256 Busy/257 Unavailable/258 Unavailable. Restricted SQL reports sentinel 257 for independently observed 258; native-row AvailabilityGate agrees.");
            Console.WriteLine("C3B2C2C3 short-circuit: physical court 256 and coach 257; both observers evaluated only one policy and read only one resource (court Busy). Each private pin rolled back; independent book/policy/receipt and original lease unchanged. No release, app actor or successful Attempt.");
            return 0;
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg?pg.SqlState:error.GetType().Name;
            Console.Error.WriteLine($"C3B2C2C3 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task<long> PhysicalCountAsync(NpgsqlConnection observer,ReleaseResource demand,CancellationToken ct)
    {
        // Нет LIMIT: этот независимый backend подтверждает истинный объём в exact padded диапазоне.
        await using var q=new NpgsqlCommand("""
            SELECT count(*) FROM migo_booking.allocation
            WHERE (tenant_id,resource_id)=(@tenant,@resource) AND during && tstzrange(@lo,@hi,'[)')
              AND state IN ('held','confirmed')
            """,observer);
        BindReleaseWindow(q,Tenant,demand,0);
        return await q.ExecuteScalarAsync(ct) is long count?count:throw new ProofFailure("Нет независимого physical count.");
    }
}

using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    // Один exact original demand. Окно не поступает от вызывающего и не меняется после release.
    private readonly record struct ReleaseResource(Guid Id,ScheduleWindow Window);
    private const string ExactOriginalScope = """
        SELECT FROM migo_c3b2c1_guard.witness w CROSS JOIN generate_series(1,2) i(n)
        WHERE w.command_xid=pg_current_xact_id_if_assigned()
          AND (w.tenant,w.resources[i.n])=(@tenant,@resource)
          AND tstzrange(lower(w.game)-make_interval(secs=>w.pads[2*i.n-1]),
                        upper(w.game)+make_interval(secs=>w.pads[2*i.n]),'[)')=tstzrange(@lo,@hi,'[)')
        """;
    // Оба профиля закрыты в Stand runner; выбор SQL не зависит от внешнего ввода.
    private sealed record AvailabilityReaderScope(string PolicyRole,string OccupancyRole,string ExactScope);
    private readonly record struct ReadObservation(AvailabilityDecision Decision,int Policies,int OccupancyReads);
    private static readonly AvailabilityReaderScope OriginalRead=new("migo_c2c_policy_read","migo_c2c_occupancy_read",ExactOriginalScope);

    internal static async Task<int> RunReleaseAvailabilityAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var password=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(password))return 2;
        var stage="setup";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(19));
            var ct=budget.Token;
            await using var src=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,proveNoReset:true,maxPool:2);
            await using var owner=await src.OpenConnectionAsync(ct);
            await using var observer=await src.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            Need(owner.ProcessID!=observer.ProcessID,"Нужен независимый backend до и после rollback.");
            await PublishAsync(owner,await PolicyDayAsync(observer,Tenant,Venue,ct),1,Edition.Normal,ct);
            var oldTtl=await OldExpiryAsync(observer,ct);
            var candidate=(await ClockAsync(observer,null,ct)).AddMinutes(2);
            var baseline=await ReadPolicyImageAsync(observer,ct);
            await using(var tx=await BorrowAsync(owner,ct))
            {
                stage="read-before";
                var xid=await StartPolicyAsync(owner,tx,oldTtl,candidate,ct);
                var pin=await PinPolicyAsync(owner,tx,1,ct);
                var exact=await OriginalDemandAsync(owner,tx,ct);
                Need(await DistinctTenantPairAsync(observer,exact,ct),
                     "В B нужны реальные held строки с теми же локальными IDs и padded диапазонами.");
                var before=await CompareScopedAvailabilityAsync(owner,tx,xid,pin.Revision,exact,OriginalRead,ct);
                Need(before==new ReadObservation(AvailabilityDecision.Occupied,1,1),"До release тот же старый court должен быть Busy; coach не читаем.");
                await ControlAsync(owner,tx,"SET LOCAL ROLE migo_c2c_occupancy_read",ct);
                var shifted=exact[0] with {Window=exact[0].Window with {End=exact[0].Window.End.AddTicks(10)}};
                Need(await ReadScopedCountAsync(owner,tx,Tenant,shifted,OriginalRead,ct) is null &&
                     await ReadScopedCountAsync(owner,tx,OtherTenant,exact[0],OriginalRead,ct) is null &&
                     await ScalarBoolAsync(owner,tx,"""
                        SELECT row_security_active('migo_booking.allocation'::regclass)
                          AND (SELECT count(*)=2 FROM migo_booking.allocation)
                        """,ct),"Wrong window/tenant must be unknown, and real occupancy RLS sees only the exact A pair.");
                await ControlAsync(owner,tx,"SET LOCAL ROLE migo_owner",ct);
                await AssertGateAsync(observer,held:true,ct);
                await UnchangedPolicyAsync(observer,baseline,ct);

                stage="release-observed";
                await ReleaseAsync(owner,tx,ct);
                await PendingAsync(owner,tx,xid,3,false,candidate,ct);
                await AssertReleasedRowsAsync(owner,tx,xid,ct);
                var afterRelease=await OriginalDemandAsync(owner,tx,ct);
                Need(exact.AsSpan().SequenceEqual(afterRelease),"Native immutable read demand changed after release.");
                await UnchangedPolicyAsync(observer,baseline,ct);
                var after=await CompareScopedAvailabilityAsync(owner,tx,xid,pin.Revision,exact,OriginalRead,ct);
                Need(after==new ReadObservation(AvailabilityDecision.Eligible,2,2),"После release оба точных ресурса должны пройти policy и native occupancy.");
                Need(await SameLeaseAsync(owner,tx,xid,ct),"Сравнение ушло с того же backend/full XID.");
                await AssertGateAsync(observer,held:true,ct);

                stage="bare-incomplete-commit";
                // Нет candidate insert/receipt; SQL observation не делает частичный release коммитопригодным.
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c1_incomplete");
            }
            await UnchangedPolicyAsync(observer,baseline,ct);
            await AssertGateAsync(observer,held:false,ct);
            Need(await ScalarBoolAsync(owner,null,$"""
                SELECT session_user=current_user AND pg_current_xact_id_if_assigned() IS NULL
                  AND nullif(current_setting('migo.tenant_id',true),'') IS NULL
                  AND nullif(current_setting('{StampName}',true),'') IS NULL
                  AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
                """,ct),"После обязательного rollback тот же lease должен остаться чистым.");
            Console.WriteLine("C3B2C2C release: exact immutable original pair, same PID/full XID. Native 1 root + 2 allocations/stamps: Busy court before, then both Eligible after actual release. Sealed D5 SQL and ordinary AvailabilityGate with independent native rows agree. Foreign B active rows do not leak; wrong range/tenant unknown, not zero.");
            Console.WriteLine("C3B2C2C rollback: no candidate or receipt; bare COMMIT fails named C1 incomplete after earlier C2A/B checks. Independent PG backend sees unchanged book/history/policy and clean original lease/gate. No A2-in-this-lease, 256/257-in-this-lease or successful Attempt.");
            return 0;
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg
                ?pg.SqlState+(pg.ConstraintName is { } n&&n.StartsWith("c3b2c",StringComparison.Ordinal)?"/"+n:"")
                :error.GetType().Name;
            Console.Error.WriteLine($"C3B2C2C runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task<ReleaseResource[]> OriginalDemandAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT w.resources[i.n],lower(w.game)-make_interval(secs=>w.pads[2*i.n-1]),
                   upper(w.game)+make_interval(secs=>w.pads[2*i.n])
            FROM migo_c3b2c1_guard.witness w CROSS JOIN generate_series(1,2) i(n)
            WHERE (w.command_xid,w.tenant,w.venue)=(pg_current_xact_id_if_assigned(),@t,@v) ORDER BY i.n
            """,c,tx);
        Common(q);
        await using var rows=await q.ExecuteReaderAsync(ct);
        var result=new List<ReleaseResource>(2);
        while(await rows.ReadAsync(ct))
            result.Add(new(rows.GetGuid(0),new(rows.GetFieldValue<DateTimeOffset>(1),rows.GetFieldValue<DateTimeOffset>(2))));
        Need(result.Count==2&&result[0].Id==Court&&result[1].Id==Coach&&result.All(x=>x.Window.Valid),
             "Native witness must yield exactly the typed, ordered original pair.");
        return [..result];
    }

    private static async Task<ReadObservation> CompareScopedAvailabilityAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        string xid,long revision,ReleaseResource[] original,AvailabilityReaderScope scope,CancellationToken ct)
    {
        Need(await SameLeaseAsync(c,tx,xid,ct),"Нужен тот же физический lease перед обоими чтениями.");
        var sql=await ReadSqlAsync();
        await ControlAsync(c,tx,"SET LOCAL ROLE migo_owner",ct);
        var oracle=await ReadOracleAsync();
        Need(sql==oracle&&await SameLeaseAsync(c,tx,xid,ct),"SQL и canonical AvailabilityGate не совпали на exact lease.");
        return sql;

        async Task<ReadObservation> ReadSqlAsync()
        {
            var reached=0;
            var policies=0;
            foreach(var resource in original)
            {
                await ControlAsync(c,tx,$"SET LOCAL ROLE {scope.PolicyRole}",ct);
                policies++;
                var policy=await D5DecisionParityProof.PolicyAsync(c,tx,Tenant,Venue,resource.Id,
                    resource.Window.Start,resource.Window.End,revision,ct);
                if(policy.Decision!=AvailabilityDecision.Eligible)
                    return new(policy.Decision,policies,reached);
                await ControlAsync(c,tx,$"SET LOCAL ROLE {scope.OccupancyRole}",ct);
                var count=await ReadScopedCountAsync(c,tx,Tenant,resource,scope,ct);
                reached++;
                var decision=count is long n?D5DecisionParityProof.DecisionFromCount(n):AvailabilityDecision.Unavailable;
                if(decision!=AvailabilityDecision.Eligible)
                    return new(decision,policies,reached);
            }
            return new(AvailabilityDecision.Eligible,policies,reached);
        }

        async Task<ReadObservation> ReadOracleAsync()
        {
            var reader=new ActualScopedLedger(c,tx,scope);
            var gate=new AvailabilityGate(reader);
            var policies=0;
            foreach(var demand in original)
            {
                policies++;
                var found=await new PostgresEffectiveAvailability(c,tx).LoadAsync(Tenant,Venue,demand.Id,ct);
                if(found is not { } f||f.Revision!=revision)
                    return new(AvailabilityDecision.Unavailable,policies,reader.Calls);
                var decision=await gate.EvaluateAsync(f.Policy,new(Tenant,demand.Id),demand.Window,ct);
                if(decision!=AvailabilityDecision.Eligible)
                    return new(decision,policies,reader.Calls);
            }
            return new(AvailabilityDecision.Eligible,policies,reader.Calls);
        }
    }

    private static async Task<long?> ReadScopedCountAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,
        ReleaseResource demand,AvailabilityReaderScope scope,CancellationToken ct)
    {
        // Ограничение до COUNT. Неподтверждённая область есть SQL NULL, а не актуальный пустой ledger.
        await using var q=new NpgsqlCommand($"""
            SELECT CASE WHEN EXISTS({scope.ExactScope}) THEN (
                SELECT count(*) FROM (
                    SELECT FROM migo_booking.allocation a WHERE (a.tenant_id,a.resource_id)=(@tenant,@resource)
                        AND a.during && tstzrange(@lo,@hi,'[)') AND a.state IN ('held','confirmed') LIMIT @take
                ) AS bounded) END
            """,c,tx);
        BindReleaseWindow(q,tenant,demand,ScheduleReadLimits.LedgerEntries+1);
        return await q.ExecuteScalarAsync(ct) is long result?result:null;
    }

    // Отдельный fixture oracle под старым trusted owner. Читает реальные строки, не число SQL-кандидата.
    private sealed class ActualScopedLedger(NpgsqlConnection c,NpgsqlTransaction tx,AvailabilityReaderScope scope):ICanonicalLedgerReader
    {
        internal int Calls {get;private set;}
        public async ValueTask<ResourceLedgerSnapshot?> ReadAsync(CanonicalResource resource,ScheduleWindow window,int take,
            CancellationToken ct)
        {
            Calls++;
            await using(var checkedScope=new NpgsqlCommand($"SELECT EXISTS({scope.ExactScope})",c,tx))
            {
                BindReleaseWindow(checkedScope,resource.TenantId,new(resource.ResourceId,window),take);
                if(await checkedScope.ExecuteScalarAsync(ct)is not true)
                    return null;
            }
            await using var q=new NpgsqlCommand("""
                SELECT venue_id,lower(during),upper(during),state FROM migo_booking.allocation
                WHERE (tenant_id,resource_id)=(@tenant,@resource) AND during && tstzrange(@lo,@hi,'[)')
                    AND state IN ('held','confirmed') LIMIT @take
                """,c,tx);
            BindReleaseWindow(q,resource.TenantId,new(resource.ResourceId,window),take);
            await using var rows=await q.ExecuteReaderAsync(ct);
            var entries=new List<LedgerEntry>();
            while(await rows.ReadAsync(ct))
                entries.Add(new(resource,rows.GetGuid(0),new(rows.GetFieldValue<DateTimeOffset>(1),
                    rows.GetFieldValue<DateTimeOffset>(2)),LedgerSource.Booking,rows.GetString(3) switch
                    {
                        "held"=>LedgerState.Held,
                        "confirmed"=>LedgerState.Confirmed,
                        _=>throw new ProofFailure("Native ledger вернул неизвестное состояние.")
                    }));
            // AvailabilityGate сам отвергает >256 фактов. Каждая строка несёт её настоящий venue и неизменённый диапазон.
            return new(resource,window,LedgerFreshness.Current,entries);
        }
    }

    private static async Task<bool> DistinctTenantPairAsync(NpgsqlConnection observer,ReleaseResource[] demand,CancellationToken ct)
    {
        foreach(var r in demand)
        {
            await using var q=new NpgsqlCommand("""
                SELECT count(*)=1 FROM migo_booking.allocation
                WHERE (tenant_id,resource_id,state)=(@tenant,@resource,'held') AND during=tstzrange(@lo,@hi,'[)')
                """,observer);
            BindReleaseWindow(q,OtherTenant,r,1);
            if(await q.ExecuteScalarAsync(ct)is not true)
                return false;
        }
        return true;
    }

    private static async Task AssertReleasedRowsAsync(NpgsqlConnection c,NpgsqlTransaction tx,string xid,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT pg_current_xact_id_if_assigned()::text=@xid
              AND EXISTS(SELECT FROM migo_booking.booking WHERE (tenant_id,id,state)=(@t,@old,'expired')
                         AND expired_at>=expires_at AND xmin=pg_current_xact_id_if_assigned()::xid)
              AND (SELECT count(*)=2 AND bool_and(state='released' AND xmin=pg_current_xact_id_if_assigned()::xid)
                   FROM migo_booking.allocation WHERE (tenant_id,booking_id,snapshot_id)=(@t,@old,@old_snapshot) AND id=ANY(@ids))
              AND NOT EXISTS(SELECT FROM migo_booking.booking WHERE (tenant_id,id)=(@t,@new))
              AND NOT EXISTS(SELECT FROM migo_hold_history.receipt WHERE (tenant_id,key_digest)=(@t,@key))
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("old",Old.Booking);
        q.Parameters.AddWithValue("old_snapshot",Old.Snapshot);
        q.Parameters.AddWithValue("xid",xid);
        q.Parameters.AddWithValue("ids",Old.Alloc);
        Need(await q.ExecuteScalarAsync(ct)is true,"Нет фактических root +2 в исходном XID или появилась новая запись.");
    }

    private static async Task<bool> SameLeaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,string xid,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT pg_backend_pid()=@pid AND pg_current_xact_id_if_assigned()::text=@xid
                   AND current_setting('transaction_isolation')='read committed'
            """,c,tx);
        q.Parameters.AddWithValue("xid",xid);
        q.Parameters.AddWithValue("pid",c.ProcessID);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static void BindReleaseWindow(NpgsqlCommand q,Guid tenant,ReleaseResource demand,int take)
    {
        q.Parameters.AddWithValue("tenant",tenant);
        q.Parameters.AddWithValue("resource",demand.Id);
        q.Parameters.AddWithValue("lo",demand.Window.Start);
        q.Parameters.AddWithValue("hi",demand.Window.End);
        q.Parameters.AddWithValue("take",take);
    }
}

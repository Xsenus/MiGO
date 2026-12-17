using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    private static readonly AvailabilityReaderScope SharedRead=new("migo_c2c2_policy_read","migo_c2c2_occupancy_read","""
        SELECT FROM migo_c2c2_read_scope.demand d
        WHERE d.command_xid=pg_current_xact_id_if_assigned() AND d.tenant=@tenant
          AND ((d.court=@resource AND d.court_window=tstzrange(@lo,@hi,'[)'))
            OR (d.coach=@resource AND d.coach_window=tstzrange(@lo,@hi,'[)')))
        """);
    private static readonly DateTimeOffset SharedGame=Game.AddMinutes(30);
    private static readonly Guid CourtA2=Id(3,2);

    internal static async Task<int> RunSharedCoachAvailabilityAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var pass=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(pass))return 2;
        var stage="seed";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(19));
            var ct=budget.Token;
            await using var src=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",pass!,proveNoReset:true,maxPool:2);
            await using var owner=await src.OpenConnectionAsync(ct);
            await using var observer=await src.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            Need(owner.ProcessID!=observer.ProcessID,"Нужен независимый physical backend.");
            await SeedConfirmedAsync(owner,Tenant,OtherVenue,CourtA2,ct);
            await SeedConfirmedAsync(owner,OtherTenant,Venue,Court,ct);
            var a1=await PolicyDayAsync(observer,Tenant,Venue,ct);
            await using(var tx=await owner.BeginTransactionAsync(ct))
            {
                await SharedTenantGateAsync(owner,tx,Tenant,ct);
                await WriteLockedEditionAsync(owner,tx,a1,1,Edition.Normal,ct);
                await tx.CommitAsync(ct); // Только начальная публикация/fixture, до probe baseline.
            }
            var baseline=await SharedImageAsync(observer,ct);

            stage="pin-and-read";
            await using(var tx=await owner.BeginTransactionAsync(ct))
            {
                await SharedTenantGateAsync(owner,tx,Tenant,ct);
                await PostgresLedgerInsert.LockAsync(owner,tx,Tenant,Resources,ct);
                var xid=await PinSharedDemandAsync(owner,tx,ct);
                var (revision,pair)=await ReadSharedDemandAsync(owner,tx,ct);
                await AssertConcreteCollisionAsync(observer,pair,ct);
                await AssertGateAsync(observer,held:true,ct);
                Need(await SharedImageAsync(observer,ct)==baseline,"Независимый снимок меняется уже во время чтения.");

                await using(var mutate=new NpgsqlCommand("""
                    UPDATE migo_c2c2_read_scope.demand SET court_window=coach_window
                    WHERE command_xid=pg_current_xact_id_if_assigned()
                    """,owner,tx))
                    Need(await mutate.ExecuteNonQueryAsync(ct)==0,"FORCE RLS разрешил менять typed demand на том же XID.");

                var result=await CompareScopedAvailabilityAsync(owner,tx,xid,revision,pair,SharedRead,ct);
                Need(result==new ReadObservation(AvailabilityDecision.Occupied,2,2),
                    "На одном A1 demand обе реализации должны пройти свободный court и увидеть занятый shared coach.");
                await ControlAsync(owner,tx,$"SET LOCAL ROLE {SharedRead.OccupancyRole}",ct);
                var shifted=pair[0] with {Window=pair[0].Window with {End=pair[0].Window.End.AddTicks(10)}};
                Need(await ReadScopedCountAsync(owner,tx,Tenant,pair[0],SharedRead,ct)==0 &&
                     await ReadScopedCountAsync(owner,tx,Tenant,pair[1],SharedRead,ct)==1 &&
                     await ReadScopedCountAsync(owner,tx,OtherTenant,pair[0],SharedRead,ct) is null &&
                     await ReadScopedCountAsync(owner,tx,Tenant,shifted,SharedRead,ct) is null &&
                     await ScalarBoolAsync(owner,tx,"""
                         SELECT row_security_active('migo_booking.allocation'::regclass)
                           AND row_security_active('migo_c2c2_read_scope.demand'::regclass)
                           AND (SELECT count(*)=1 FROM migo_booking.allocation)
                         """,ct),
                     "Один реальный A2 blocker, никакого B, чужой/изменённый demand неизвестен, не ноль.");
                await ControlAsync(owner,tx,"SET LOCAL ROLE migo_owner",ct);
                var (sameRevision,samePair)=await ReadSharedDemandAsync(owner,tx,ct);
                Need(revision==sameRevision&&pair.AsSpan().SequenceEqual(samePair)&&await SameLeaseAsync(owner,tx,xid,ct),
                     "Demand должен остаться прежним на том же full XID/PID.");
                await AssertGateAsync(observer,held:true,ct);
                Need(await SharedImageAsync(observer,ct)==baseline,"Probe не должен писать книгу или policy.");
                stage="explicit-rollback";
                await tx.RollbackAsync(ct);
            }
            await AssertGateAsync(observer,held:false,ct);
            Need(await SharedImageAsync(observer,ct)==baseline && await ScalarBoolAsync(owner,null,"""
                SELECT session_user=current_user AND pg_current_xact_id_if_assigned() IS NULL
                  AND nullif(current_setting('migo.tenant_id',true),'') IS NULL
                  AND NOT EXISTS(SELECT FROM migo_c2c2_read_scope.demand)
                  AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
                """,ct),"После rollback database/role/gate/demand должны остаться чистыми.");
            Console.WriteLine("C3B2C2C2 shared: independent actual A2 confirmed shared coach and foreign B same local court. On one immutable A1 demand/PID/full XID, exact C2C2 SELECT roles and native-row AvailabilityGate agree: court free then shared coach Occupied. Wrong tenant/window unknown; no venue filter or IgnoreId.");
            Console.WriteLine("C3B2C2C2 rollback: private demand only; explicit rollback, separate fixed book/policy/receipt baseline and original lease/gate clean. No release, C1 witness, actor or successful Attempt.");
            return 0;
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg?pg.SqlState:error.GetType().Name;
            Console.Error.WriteLine($"C3B2C2C2 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task SharedTenantGateAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,CancellationToken ct)
    {
        await ControlAsync(c,tx,"SET LOCAL ROLE migo_owner",ct);
        Need(await PostgresVenueAuthority.BindTenantAsync(c,tx,tenant,ct),"Нет trusted tenant scope.");
        // Тот же canonical class/key, что у migo_c2_gate; здесь не устанавливаем D2 writer/control.
        await using var q=new NpgsqlCommand("SELECT pg_advisory_xact_lock(184161052,hashtext(@t))",c,tx);
        q.Parameters.AddWithValue("t",tenant.ToString("D"));
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task SeedConfirmedAsync(NpgsqlConnection c,Guid tenant,Guid venue,Guid court,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await SharedTenantGateAsync(c,tx,tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,tenant,[court,Coach],ct);
        // Совпадающие booking/resource IDs допустимы только между двумя synthetic tenant.
        var h=new LedgerInsertHeader(tenant,venue,Id(8,81),Id(9,81),SharedGame,SharedGame.AddMinutes(20),true);
        await PostgresLedgerInsert.InsertHeaderAsync(c,tx,h,ct);
        await PostgresLedgerInsert.InsertAllocationAsync(c,tx,h,new(court,Id(4,81),Id(3,81),Pads[0],Pads[1]),false,ct);
        await PostgresLedgerInsert.InsertAllocationAsync(c,tx,h,new(Coach,Id(4,82),Id(3,82),Pads[2],Pads[3]),true,ct);
        await tx.CommitAsync(ct);
    }

    private static Task<string> PinSharedDemandAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)=>
        PinScopedDemandAsync(c,tx,SharedGame,SharedGame.AddMinutes(20),Pads[0],Pads[1],Pads[2],Pads[3],ct);

    // Единственная private запись current XID. Оба диапазона строятся PostgreSQL из фиксированного fixture case.
    private static async Task<string> PinScopedDemandAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        DateTimeOffset start,DateTimeOffset end,int courtBefore,int courtAfter,int coachBefore,int coachAfter,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            WITH latest AS MATERIALIZED (
              SELECT revision FROM migo_d5_availability.publication WHERE (tenant_id,venue_id)=(@t,@v)
              ORDER BY revision DESC LIMIT 1
            ), observed AS MATERIALIZED (SELECT clock_timestamp() AS t)
            INSERT INTO migo_c2c2_read_scope.demand
                (command_xid,tenant,venue,court,coach,court_window,coach_window,revision)
            SELECT pg_current_xact_id(),e.tenant_id,e.venue_id,@court,@coach,
                   tstzrange(@start-make_interval(secs=>@cb),@end+make_interval(secs=>@ca),'[)'),
                   tstzrange(@start-make_interval(secs=>@hb),@end+make_interval(secs=>@ha),'[)'),e.revision
            FROM latest l JOIN migo_d5_availability.edition e ON (e.tenant_id,e.venue_id,e.revision)=(@t,@v,l.revision)
            JOIN migo_catalog.venue v ON (v.tenant_id,v.id,v.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
            CROSS JOIN observed n WHERE e.valid_from<=n.t AND n.t<e.valid_until
            RETURNING command_xid::text
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("court",Court);
        q.Parameters.AddWithValue("coach",Coach);
        q.Parameters.AddWithValue("start",start);
        q.Parameters.AddWithValue("end",end);
        q.Parameters.AddWithValue("cb",courtBefore); q.Parameters.AddWithValue("ca",courtAfter);
        q.Parameters.AddWithValue("hb",coachBefore); q.Parameters.AddWithValue("ha",coachAfter);
        return await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Не закреплён exact typed demand по current D5.");
    }

    private static async Task<(long,ReleaseResource[])> ReadSharedDemandAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT revision,court,lower(court_window),upper(court_window),coach,lower(coach_window),upper(coach_window)
            FROM migo_c2c2_read_scope.demand WHERE (command_xid,tenant,venue)=(pg_current_xact_id_if_assigned(),@t,@v)
            """,c,tx);
        Common(q);
        await using var row=await q.ExecuteReaderAsync(ct);
        Need(await row.ReadAsync(ct)&&row.GetInt64(0)==1&&row.GetGuid(1)==Court&&row.GetGuid(4)==Coach,
             "Нужен один неизменяемый exact A1 pin под исходной редакцией.");
        return (row.GetInt64(0),[
            new(row.GetGuid(1),new(row.GetFieldValue<DateTimeOffset>(2),row.GetFieldValue<DateTimeOffset>(3))),
            new(row.GetGuid(4),new(row.GetFieldValue<DateTimeOffset>(5),row.GetFieldValue<DateTimeOffset>(6)))]);
    }

    private static async Task AssertConcreteCollisionAsync(NpgsqlConnection observer,ReleaseResource[] demand,CancellationToken ct)
    {
        const string evidence="""
            SELECT count(*)=@expected AND coalesce(bool_and(venue_id=@venue AND state='confirmed'),true)
            FROM migo_booking.allocation
            WHERE (tenant_id,resource_id)=(@tenant,@resource) AND during && tstzrange(@lo,@hi,'[)')
              AND state IN ('held','confirmed')
            """;
        foreach(var (tenant,venue,resource,count) in new[]{
                    (Tenant,Venue,demand[0],0),(Tenant,OtherVenue,demand[1],1),(OtherTenant,Venue,demand[0],1)})
        {
            await using var q=new NpgsqlCommand(evidence,observer);
            BindReleaseWindow(q,tenant,resource,1);
            q.Parameters.AddWithValue("venue",venue);
            q.Parameters.AddWithValue("expected",count);
            Need(await q.ExecuteScalarAsync(ct)is true,"Нужен физически свободный A1 court, соседний A2 coach и отдельный B court blocker.");
        }
    }

    private static async Task<(string Book,string Policy)> SharedImageAsync(NpgsqlConnection observer,CancellationToken ct)
    {
        var book=await EnrolledHoldAvailabilityProof.ImageAsync(observer,ct);
        await using var q=new NpgsqlCommand("""
            SELECT jsonb_build_array(
               (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,venue_id,revision) FROM migo_d5_availability.edition r),
               (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,venue_id,revision) FROM migo_d5_availability.publication r),
               (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,venue_id,revision,resource_id) FROM migo_d5_availability.resource_scope r),
               (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,venue_id,revision,resource_id,kind,ordinal) FROM migo_d5_availability.effective_window r)
            )::text WHERE NOT EXISTS(SELECT FROM migo_c2c2_read_scope.demand)
            """,observer);
        return (book,await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Pin виден на независимом backend."));
    }
}

using System.Data;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

// Второе вычисление только как evidence/оракул паритета на том же D5 read-only lease.
// Ни SQL routine, ни новой власти записи/чтения, ни переноса результата в Attempt.
internal static class D5DecisionParityProof
{
    private static readonly Guid Court=Id(1),Court2=Id(2),Coach=Id(3);

    internal static async Task RunAsync(string run,NpgsqlDataSource resolver,NpgsqlDataSource writer,
        NpgsqlConnection publisher,NpgsqlConnection observer,VerifiedVenueCalendarContext a,VerifiedVenueCalendarContext b,
        LocalDay a1,LocalDay a2,LocalDay b1,CancellationToken ct)
    {
        await PublishAsync(publisher,a1,5,Edition.Normal,ct);
        await PublishAsync(publisher,a2,5,Edition.SplitOpening,ct);
        await SeedCapacityAsync(publisher,b1,ct);
        var baseline=await ImageAsync(observer,ct);
        await using var c=await writer.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c,run,"migo_d4_writer",ct);
        Check(c.ProcessID!=observer.ProcessID,"Нужен независимый backend наблюдения книги.");
        Check(!await PostgresVenueAuthority.MatchesRouteAsync(resolver,a with{RegisteredPublicId=b.RegisteredPublicId},ct),
            "Неподходящий registered public route не должен доходить до comparator.");

        var split=Demand(a2,Court2,a2.Start.AddHours(9.25),a2.Start.AddHours(9.75));
        // Только фиксированные входы существующих fixture случаев, не общий catalog/placement gate.
        Check(!FixedCase(a2,split with{Court=split.Court with{Id=Id(4)}}),
            "Чужой fixture UUID не является входом тестового comparator.");
        await Match(a,a2,split,AvailabilityDecision.Eligible,"adjacent union");
        var a1Busy=Demand(a2,Court2,a1.Start.AddHours(9),a1.Start.AddHours(10),paired:true);
        await Match(a,a2,a1Busy,AvailabilityDecision.Occupied,"shared A1 coach visible from A2");
        await Match(a,a2,a1Busy with{Coach=null},AvailabilityDecision.Eligible,"A2 own court is not occupied");

        var edge=Demand(a1,Court,a1.Start.AddHours(10),a1.Start.AddHours(10.5));
        await Match(a,a1,edge,AvailabilityDecision.Occupied,"existing court busy at exact break edge");
        await Match(a,a1,edge with{Court=edge.Court with{After=1}},AvailabilityDecision.Break,"one buffered second overlaps break");
        await Match(a,a1,Demand(a1,Court,a1.Start.AddHours(12).AddMinutes(5),a1.Start.AddHours(12).AddMinutes(10)),
            AvailabilityDecision.ClosedException,"exception outranks same-time break");
        await Match(a,a1,Demand(a1,Court,a1.End.AddMinutes(-10),a1.End.AddMinutes(1)),
            AvailabilityDecision.OutsideHorizon,"outside zone horizon");
        var coachEdge=Demand(a1,Court,a1.Start.AddHours(13),a1.Start.AddHours(14),paired:true);
        await Match(a,a1,coachEdge,AvailabilityDecision.Eligible,"half-open coach edge with no buffer");
        await Match(a,a1,coachEdge with{Coach=new ConfirmResource(Coach,0,1)},
            AvailabilityDecision.Break,"second resource buffer denies full pair");
        await PublishAsync(publisher,a1,6,Edition.IncompleteCoach,ct);
        await Match(a,a1,Demand(a1,Court,a1.Start.AddHours(9),a1.Start.AddHours(10),paired:true),
            AvailabilityDecision.Occupied,"ordinary D5 returns first blocking court before incomplete coach");
        await Match(a,a1,coachEdge,AvailabilityDecision.Unavailable,"incomplete coach when court is still eligible");

        await PublishAsync(publisher,a2,6,Edition.GapOpening,ct);
        await Match(a,a2,split,AvailabilityDecision.OutsideHours,"one-second gap");
        await PublishAsync(publisher,a2 with{Zone="UTC"},7,Edition.SplitOpening,ct);
        await Match(a,a2,split,AvailabilityDecision.Unavailable,"latest mismatching IANA zone");
        await PublishAsync(publisher,a2,8,Edition.Normal,ct);
        await Match(a,a2,split,AvailabilityDecision.Eligible,"latest complete before supersession");
        await PublishAsync(publisher,a2,9,Edition.Stale,ct);
        await Match(a,a2,split,AvailabilityDecision.Unavailable,"latest stale must not fall back");

        var pair=split with{Coach=new ConfirmResource(Coach,0,0)};
        await PublishAsync(publisher,a2,10,Edition.Normal,ct);
        await Match(a,a2,pair,AvailabilityDecision.Eligible,"complete pair before incomplete latest");
        await PublishAsync(publisher,a2,11,Edition.IncompleteCoach,ct);
        await Match(a,a2,pair,AvailabilityDecision.Unavailable,"incomplete latest second resource");
        await PublishAsync(publisher,a2,12,Edition.OverPolicyCap,ct);
        await using(var rows=new NpgsqlCommand("""
            SELECT count(*) FROM migo_d5_availability.effective_window
            WHERE (tenant_id,venue_id,revision,resource_id)=(@tenant,@venue,12,@court)
            """,observer))
        {
            rows.Parameters.AddWithValue("tenant",a2.Tenant);rows.Parameters.AddWithValue("venue",a2.Venue);
            rows.Parameters.AddWithValue("court",Court2);
            Check(await rows.ExecuteScalarAsync(ct)is 257L,"Нужны 257 фактически опубликованных effective windows.");
        }
        await Match(a,a2,split,AvailabilityDecision.Unavailable,"policy window cap");

        // Один широкий запрос пересекает точно 256 или 257 коротких, взаимно непересекающихся активных размещений.
        var narrow=Demand(b1,Court,b1.Start,b1.Start.AddMinutes(256));
        var overflow=narrow with{End=b1.Start.AddMinutes(257)};
        Check(await CountActiveAsync(observer,b1.Tenant,narrow,ct)==256 &&
              await CountActiveAsync(observer,b1.Tenant,overflow,ct)==257 &&
              await CountActiveAsync(observer,a1.Tenant,overflow,ct)==0,
            "Различающая база должна иметь ровно 256/257 активных пересечений только B.");
        await Match(b,b1,narrow,AvailabilityDecision.Occupied,"exactly 256 active rows");
        await Match(b,b1,overflow,AvailabilityDecision.Unavailable,"257 active rows must not be Busy");
        var busyFirst=narrow with{Coach=new ConfirmResource(Coach,0,60)};
        Check(await CountActiveAsync(observer,b1.Tenant,busyFirst,ct,busyFirst.Coach)==257,
            "Для приоритета court нужен реально переполненный padded coach.");
        await Match(b,b1,busyFirst,AvailabilityDecision.Occupied,"Busy court short-circuits overflowing coach");
        var beyond=overflow with{Start=b1.Start.AddMinutes(256).AddSeconds(30)};
        await Match(b,b1,beyond,AvailabilityDecision.Eligible,"after last half-open allocation");
        var reached=beyond with{Coach=new ConfirmResource(Coach,256*60+30,0)};
        var reached256=reached with{Coach=reached.Coach!.Value with{Before=255*60+30}};
        Check(await CountActiveAsync(observer,b1.Tenant,reached,ct,reached.Coach)==257 &&
              await CountActiveAsync(observer,b1.Tenant,reached256,ct,reached256.Coach)==256 &&
              await CountActiveAsync(observer,b1.Tenant,reached,ct)==0,
            "Для проверки второго ресурса court должен быть свободен, а его coach иметь точные 256/257.");
        await Match(b,b1,reached256,AvailabilityDecision.Occupied,"eligible court then 256 busy coach rows");
        await Match(b,b1,reached,AvailabilityDecision.Unavailable,"eligible court then 257 coach rows fail closed");
        Check(await ImageAsync(observer,ct)==baseline,"Сравнение в read-only lease изменило книгу или квитанции.");
        Console.WriteLine("D5 parity C3B2A: same actual READ ONLY D4 lease / current verified D1-D2-Confirm scope; SQL and ordinary AvailabilityGate agree on adjacent union, gaps, buffer breaks/closure/horizon, newest sealed zone/stale/incomplete, 257 policy rows, ordinary Busy-court short-circuit over an overflowing coach, shared-coach occupancy and reached B-tenant court/coach 256 Busy versus 257 Unavailable. No booking IDs, no IgnoreId, book and receipts unchanged.");

        async Task Match(VerifiedVenueCalendarContext context,LocalDay site,ConfirmBookingCommand request,
            AvailabilityDecision expected,string name)
        {
            Check(FixedCase(site,request)&&context.Session.Scope.TenantId==site.Tenant&&
                await PostgresVenueAuthority.MatchesRouteAsync(resolver,context,ct),
                "Comparator requires a matched registered route and a fixed typed fixture case.");
            await using var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await using(var mode=new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms';",c,tx))
                await mode.ExecuteNonQueryAsync(ct);
            var subject=context.Session.Scope;
            var selection=new BookingSelection(new(subject.TenantId,RoleScopeKind.Venue,request.Venue),subject.AccountId);
            Check(await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,subject,VenueSessionAuthority.Durable,ct),
                "Нет текущего durable subject.");
            await using(var bind=new NpgsqlCommand("""
                SELECT set_config('migo.d4_venue_id',@venue,true) IS NOT NULL AND migo_c2_gate.lock_current_tenant()
                """,c,tx))
            {
                bind.Parameters.AddWithValue("venue",request.Venue.ToString("D"));
                Check(await bind.ExecuteScalarAsync(ct)is true,"Нет canonical tenant gate.");
            }
            var current=await PostgresVenueAuthority.ObserveConfirmAsync(c,tx,selection,context.Session.SessionId,ct)
                ??throw new ProofFailure("Read-only comparator не получил текущий exact D4/Confirm допуск.");
            var resources=request.Coach is { } coach?[request.Court.Id,coach.Id]:new[]{request.Court.Id};
            await PostgresLedgerInsert.LockAsync(c,tx,site.Tenant,resources,ct);
            var locked=await PostgresVenueAuthority.ObserveConfirmAsync(c,tx,selection,context.Session.SessionId,ct);
            Check(locked==current,"После lock нужен тот же current authoritative scope.");
            var lease=await ReadOnlyLeaseAsync(c,tx,ct);
            var canonical=await new PostgresEffectiveAvailability(c,tx).EvaluateAsync(site.Tenant,request,current,context.Session.SessionId,ct);
            var candidate=await CandidateAsync(c,tx,site.Tenant,request,current,context.Session.SessionId,ct);
            Check(canonical.Decision==expected&&candidate==canonical&&lease==await ReadOnlyLeaseAsync(c,tx,ct),
                $"D5 same-lease parity mismatch ({name}): expected {expected}, ordinary {canonical.Decision}, SQL {candidate.Decision}.");
            await tx.RollbackAsync(ct);
        }

        bool FixedCase(LocalDay site,ConfirmBookingCommand request)=>
            (site==a1||site==a2||site==b1)&&request.Valid&&request.Venue==site.Venue&&
                request.Court.Id==(site==a2?Court2:Court)&&(request.Coach is not { } coach||coach.Id==Coach);
    }

    private static async Task<EffectiveAvailability> CandidateAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,
        ConfirmBookingCommand request,PostgresVenueAuthority.ConfirmStamp stamp,Guid session,CancellationToken ct)
    {
        long? edition=null;
        foreach(var resource in request.Coach is{} coach?new[]{request.Court,coach}:[request.Court])
        {
            var start=request.Start.ToUniversalTime();
            var end=request.End.ToUniversalTime();
            if(start.Ticks<resource.Before*TimeSpan.TicksPerSecond||
               end.Ticks>DateTime.MaxValue.Ticks-resource.After*TimeSpan.TicksPerSecond)
                return new(AvailabilityDecision.Unavailable);
            var lo=start.AddSeconds(-resource.Before);
            var hi=end.AddSeconds(resource.After);
            var policy=await PolicyAsync(c,tx,tenant,request.Venue,resource.Id,lo,hi,edition,ct);
            if(policy.Decision!=AvailabilityDecision.Eligible)
                return new(policy.Decision);
            edition=policy.Revision;
            // Не считываем из защищённого bridge идентификаторы/окна: только aggregate count с sentinel.
            // Штатный bridge читает active allocations по tenant/resource без venue filter и без IgnoreId.
            await using var count=new NpgsqlCommand("""
                SELECT count(*) FROM migo_d5_bridge.read_occupancy(
                    @resource,tstzrange(@lo,@hi,'[)'),@take,@revision,@admission,@permission,@session)
                """,c,tx);
            BindWindow(count,resource.Id,lo,hi);
            count.Parameters.AddWithValue("take",ScheduleReadLimits.LedgerEntries+1);
            count.Parameters.AddWithValue("revision",edition.Value);
            count.Parameters.AddWithValue("admission",stamp.Admission);
            count.Parameters.AddWithValue("permission",stamp.Permission);
            count.Parameters.AddWithValue("session",session);
            var n=(long)(await count.ExecuteScalarAsync(ct)??throw new ProofFailure("Нет bounded occupancy count."));
            var occupancy=DecisionFromCount(n);
            if(occupancy!=AvailabilityDecision.Eligible)
                return new(occupancy);
        }
        return edition is long passed?new(AvailabilityDecision.Eligible,passed):new(AvailabilityDecision.Unavailable);
    }

    // Тот же проверенный SQL policy fragment в обоих Stand сценариях;
    // источник occupancy и полномочия read lease остаются разными.
    internal static async Task<EffectiveAvailability> PolicyAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        Guid tenant,Guid venue,Guid resource,DateTimeOffset lo,DateTimeOffset hi,long? edition,CancellationToken ct)
    {
        await using var policy=new NpgsqlCommand("""
            WITH latest AS MATERIALIZED (
                SELECT revision FROM migo_d5_availability.publication
                WHERE (tenant_id,venue_id)=(@tenant,@venue) ORDER BY revision DESC LIMIT 1
            ), requested AS MATERIALIZED (
                SELECT tstzrange(@lo,@hi,'[)') span,pg_catalog.clock_timestamp() observed
            )
            SELECT e.revision,CASE
              WHEN w.total>@capacity OR (w.opens,w.breaks,w.closed)<>(r.open_count,r.break_count,r.closed_count)
               OR (w.omax,w.bmax,w.cmax)<>(r.open_count,r.break_count,r.closed_count) OR NOT w.inside THEN 'Unavailable'
              WHEN NOT (e.horizon @> asked.span) THEN 'OutsideHorizon'
              WHEN w.exception THEN 'ClosedException'
              WHEN NOT COALESCE(w.open_union @> asked.span,false) THEN 'OutsideHours'
              WHEN w.pause THEN 'Break'
              ELSE 'Eligible' END
            FROM requested asked CROSS JOIN latest p
            JOIN migo_d5_availability.edition e ON (e.tenant_id,e.venue_id,e.revision)=(@tenant,@venue,p.revision)
            JOIN migo_catalog.venue v ON (v.tenant_id,v.id,v.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
            JOIN migo_d5_availability.resource_scope r ON (r.tenant_id,r.venue_id,r.revision,r.resource_id)=
                (e.tenant_id,e.venue_id,e.revision,@resource)
            CROSS JOIN LATERAL (
                SELECT count(*) total,count(*) FILTER(WHERE kind=1) opens,count(*) FILTER(WHERE kind=2) breaks,
                   count(*) FILTER(WHERE kind=3) closed,COALESCE(max(ordinal) FILTER(WHERE kind=1),0) omax,
                   COALESCE(max(ordinal) FILTER(WHERE kind=2),0) bmax,COALESCE(max(ordinal) FILTER(WHERE kind=3),0) cmax,
                   COALESCE(bool_and(e.horizon @> w.span),true) inside,
                   range_agg(w.span) FILTER(WHERE kind=1) open_union,
                   COALESCE(bool_or(w.span && asked.span) FILTER(WHERE kind=2),false) pause,
                   COALESCE(bool_or(w.span && asked.span) FILTER(WHERE kind=3),false) exception
                FROM (SELECT kind,ordinal,span FROM migo_d5_availability.effective_window
                      WHERE (tenant_id,venue_id,revision,resource_id)=(e.tenant_id,e.venue_id,e.revision,@resource)
                      ORDER BY kind,ordinal LIMIT @sentinel) w
            ) w
            WHERE e.valid_from<=asked.observed AND asked.observed<e.valid_until
            """,c,tx);
        policy.Parameters.AddWithValue("tenant",tenant);
        policy.Parameters.AddWithValue("venue",venue);
        policy.Parameters.AddWithValue("capacity",ScheduleReadLimits.PolicyWindows);
        policy.Parameters.AddWithValue("sentinel",ScheduleReadLimits.PolicyWindows+1);
        BindWindow(policy,resource,lo,hi);
        await using var row=await policy.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct)||edition is long expected&&expected!=row.GetInt64(0))
            return new(AvailabilityDecision.Unavailable);
        var revision=row.GetInt64(0);
        var decision=Enum.Parse<AvailabilityDecision>(row.GetString(1));
        if(await row.ReadAsync(ct)||decision==AvailabilityDecision.Unavailable)
            return new(AvailabilityDecision.Unavailable);
        return new(decision,revision);
    }

    internal static AvailabilityDecision DecisionFromCount(long n)=>
        n>ScheduleReadLimits.LedgerEntries?AvailabilityDecision.Unavailable:
        n>0?AvailabilityDecision.Occupied:AvailabilityDecision.Eligible;

    private static async Task SeedCapacityAsync(NpgsqlConnection c,LocalDay day,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,day.Tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,day.Tenant,[Court,Coach],ct);
        await SeedCapacityRowsAsync(c,tx,day,day.Start,ScheduleReadLimits.LedgerEntries+1,ct);
        await tx.CommitAsync(ct);
    }

    // Closed Stand fixtures only; original #68 still uses the same start and 257 rows.
    internal static async Task SeedCapacityRowsAsync(NpgsqlConnection c,NpgsqlTransaction tx,LocalDay day,
        DateTimeOffset start,int size,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            WITH inputs AS MATERIALIZED (
                SELECT gen_random_uuid() booking,gen_random_uuid() snapshot,
                       gen_random_uuid() court_req,gen_random_uuid() coach_req,
                       gen_random_uuid() court_alloc,gen_random_uuid() coach_alloc,
                       tstzrange(@lo+row*interval '1 minute',
                            @lo+row*interval '1 minute'+interval '30 seconds','[)') span
                FROM generate_series(0,@size-1) series(row)
            ), roots AS (
                INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state)
                SELECT @tenant,booking,snapshot,'confirmed' FROM inputs RETURNING id
            ), snapshots AS (
                INSERT INTO migo_booking.booking_snapshot(tenant_id,booking_id,id,version,venue_id,game,coach_required)
                SELECT @tenant,i.booking,i.snapshot,1,@venue,i.span,true FROM inputs i JOIN roots r ON r.id=i.booking
                RETURNING booking_id
            ), requirements AS (
                INSERT INTO migo_booking.snapshot_requirement(
                    tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds)
                SELECT @tenant,i.booking,i.snapshot,k.req,@venue,k.kind,i.span,0,0
                FROM inputs i JOIN snapshots s ON s.booking_id=i.booking
                CROSS JOIN LATERAL (VALUES (i.court_req,'court'),(i.coach_req,'coach')) k(req,kind)
                RETURNING id,booking_id,kind,during
            )
            INSERT INTO migo_booking.allocation(tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id)
            SELECT @tenant,CASE WHEN r.kind='court' THEN i.court_alloc ELSE i.coach_alloc END,
                @venue,CASE WHEN r.kind='court' THEN @court ELSE @coach END,r.kind,
                r.during,'confirmed',i.booking,i.snapshot,r.id
            FROM inputs i JOIN requirements r ON r.booking_id=i.booking
            """,c,tx);
        q.Parameters.AddWithValue("tenant",day.Tenant);
        q.Parameters.AddWithValue("venue",day.Venue);
        q.Parameters.AddWithValue("court",Court);
        q.Parameters.AddWithValue("coach",Coach);
        q.Parameters.AddWithValue("lo",start);
        q.Parameters.AddWithValue("size",size);
        Check(await q.ExecuteNonQueryAsync(ct)==2*size,
            "Не создан полный отдельный синтетический capacity ledger.");
    }

    private static async Task<long> CountActiveAsync(NpgsqlConnection c,Guid tenant,ConfirmBookingCommand request,
        CancellationToken ct,ConfirmResource? selected=null)
    {
        var resource=selected??request.Court;
        await using var q=new NpgsqlCommand("""
            SELECT count(*) FROM migo_booking.allocation WHERE (tenant_id,resource_id)=(@tenant,@resource)
                AND state IN ('held','confirmed') AND during && tstzrange(@lo,@hi,'[)')
            """,c);
        q.Parameters.AddWithValue("tenant",tenant);
        BindWindow(q,resource.Id,request.Start.AddSeconds(-resource.Before),request.End.AddSeconds(resource.After));
        return (long)(await q.ExecuteScalarAsync(ct)??throw new ProofFailure("Не получен независимый physical occupancy count."));
    }

    private static async Task<string> ReadOnlyLeaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT virtualtransaction FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='virtualxid' AND granted
                AND current_setting('transaction_read_only')='on' AND pg_current_xact_id_if_assigned() IS NULL
            """,c,tx);
        return await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Нет READ ONLY virtual transaction для сравнения.");
    }

    private static void BindWindow(NpgsqlCommand c,Guid resource,DateTimeOffset lo,DateTimeOffset hi)
    {
        c.Parameters.AddWithValue("resource",resource);
        c.Parameters.AddWithValue("lo",lo);
        c.Parameters.AddWithValue("hi",hi);
    }

    private static ConfirmBookingCommand Demand(LocalDay day,Guid court,DateTimeOffset lo,DateTimeOffset hi,bool paired=false)=>
        new(day.Venue,new(court,0,0),paired?new ConfirmResource(Coach,0,0):null,lo,hi,"fixture-d5-parity-unwritten");
    private static Guid Id(int i)=>Guid.Parse($"30000000-0000-0000-0000-{i:D12}");
    private static void Check(bool ok,string safe){if(!ok)throw new ProofFailure(safe);}
}

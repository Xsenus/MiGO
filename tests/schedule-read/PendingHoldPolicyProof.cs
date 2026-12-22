using MiGO.Api.Modules.Schedule;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    private const string PolicyImmediate = """
        SET CONSTRAINTS migo_c3b2c1_guard.c3b2c0a_authority,migo_c3b2c1_guard.c3b2c0b_policy,
                        migo_c3b2c1_guard.c3b2c1_witness_commit IMMEDIATE
        """;
    private sealed record PolicyImage(State Original,string Editions);
    private readonly record struct PolicyPin(long Revision,DateTimeOffset Until);

    internal static async Task<int> RunPolicyAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var password=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(password))return 2;
        var stage="setup";
        void Mark(string name)
        {
            stage=name;
            Console.Error.WriteLine($"C3B2C2B stage: {name}");
        }
        try
        {
            Mark(stage);
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(21));
            var ct=budget.Token;
            await using var src=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,proveNoReset:true,maxPool:2);
            await using var owner=await src.OpenConnectionAsync(ct);
            await using var observer=await src.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            Need(owner.ProcessID!=observer.ProcessID,"Нужен отдельный physical backend наблюдения.");
            await MintAsync(owner,Alternate,TimeSpan.FromMinutes(10),ct);
            var site=await PolicyDayAsync(observer,Tenant,Venue,ct);
            await PublishAsync(owner,site,1,Edition.Normal,ct);
            await PublishAsync(owner,await PolicyDayAsync(observer,Tenant,OtherVenue,ct),50,Edition.Normal,ct);
            await PublishAsync(owner,await PolicyDayAsync(observer,OtherTenant,Venue,ct),60,Edition.Normal,ct);
            await using(var tx=await owner.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(owner,tx,Tenant,ct);
                // Higher unsealed A1 — подлинная edition, не publication и не источник разрешения.
                await using var draft=new NpgsqlCommand("""
                    INSERT INTO migo_d5_availability.edition
                    SELECT tenant_id,venue_id,99,zone_name,horizon,valid_from,valid_until
                    FROM migo_d5_availability.edition WHERE (tenant_id,venue_id,revision)=(@t,@v,1)
                    """,owner,tx);
                Common(draft);
                Need(await draft.ExecuteNonQueryAsync(ct)==1,"Не создан отдельный unsealed A1 draft.");
                await tx.CommitAsync(ct);
            }
            Need(await ScalarBoolAsync(observer,null,"""
                SELECT (SELECT array_agg(revision ORDER BY revision) FROM migo_d5_availability.publication)=ARRAY[1,50,60]::bigint[]
                   AND (SELECT count(*) FROM migo_d5_availability.edition WHERE revision=99)=1
                   AND NOT EXISTS(SELECT FROM migo_d5_availability.publication WHERE revision=99)
                """,ct),"Для RLS/latest нужны реальные A1/A2/B publications и higher unsealed draft.");
            var oldTtl=await OldExpiryAsync(observer,ct);
            var candidate=(await ClockAsync(observer,null,ct)).AddMinutes(2);
            var baseline=await ReadPolicyImageAsync(observer,ct);

            Mark("complete-control");
            await using(var tx=await BorrowAsync(owner,ct))
            {
                var xid=await StartPolicyAsync(owner,tx,oldTtl,candidate,ct);
                var pin=await PinPolicyAsync(owner,tx,1,ct);
                await using(var edit=new NpgsqlCommand("""
                    UPDATE migo_c3b2c2b_late.policy_pin SET revision=revision+1
                    WHERE command_xid=pg_current_xact_id_if_assigned()
                    """,owner,tx))
                    Need(await edit.ExecuteNonQueryAsync(ct)==0,"FORCE RLS разрешил обычному fixture owner переписать pin.");
                Need(await PinnedPolicyAsync(owner,tx,pin,ct) &&
                     await new PostgresEffectiveAvailability(owner,tx).StillCurrentAsync(Tenant,Venue,pin.Revision,ct),
                     "Исходный pin должен оставаться неизменным и удовлетворять канонической late проверке.");
                await using(var beforeEffects=new NpgsqlCommand("""
                    SELECT EXISTS(SELECT FROM migo_booking.booking WHERE (tenant_id,id,state)=(@t,@old,'held'))
                       AND NOT EXISTS(SELECT FROM migo_booking.booking WHERE (tenant_id,id)=(@t,@new))
                       AND NOT EXISTS(SELECT FROM migo_hold_history.receipt WHERE (tenant_id,key_digest)=(@t,@key))
                    """,owner,tx))
                {
                    Common(beforeEffects);
                    beforeEffects.Parameters.AddWithValue("old",Old.Booking);
                    Need(await beforeEffects.ExecuteScalarAsync(ct)is true,"Pin записывается до предметных UPDATE/INSERT.");
                }
                await FinishGraphAsync(owner,tx,xid,candidate,ct);
                await ControlAsync(owner,tx,"SET LOCAL ROLE migo_c3b2c2b_policy",ct);
                await using(var acl=new NpgsqlCommand("""
                    SELECT row_security_active('migo_d5_availability.publication'::regclass)
                       AND row_security_active('migo_d5_availability.edition'::regclass)
                       AND row_security_active('migo_catalog.venue'::regclass)
                       AND row_security_active('migo_c3b2c2b_late.policy_pin'::regclass)
                       AND (SELECT array_agg(revision ORDER BY revision) FROM migo_d5_availability.publication)=ARRAY[1]::bigint[]
                       AND (SELECT array_agg(revision ORDER BY revision) FROM migo_d5_availability.edition)=ARRAY[1,99]::bigint[]
                       AND (SELECT count(*)=1 AND bool_and((tenant_id,id)=(@t,@v)) FROM migo_catalog.venue)
                       AND EXISTS(SELECT FROM migo_c3b2c2b_late.policy_pin
                                  WHERE command_xid=pg_current_xact_id_if_assigned() AND (tenant,venue)=(@t,@v))
                    """,owner,tx))
                {
                    Common(acl);
                    Need(await acl.ExecuteScalarAsync(ct)is true,"Native policy role должен скрывать обе чужие sealed scope и видеть свой pin.");
                }
                await ControlAsync(owner,tx,"SET LOCAL ROLE migo_owner",ct);
                await UnchangedPolicyAsync(observer,baseline,ct);
                await AssertGateAsync(observer,held:true,ct);
                // Это только контроль порядка: после оговорённой ранней проверки всегда откатываем.
                await ControlAsync(owner,tx,PolicyImmediate,ct);
                await ControlAsync(owner,tx,"RESET ROLE",ct);
                Need(await ScalarBoolAsync(owner,tx,"""
                    SELECT session_user=current_user AND NOT row_security_active('migo_c3b2c2b_late.policy_pin'::regclass)
                       AND NOT EXISTS(SELECT FROM migo_c3b2c2b_late.policy_pin)
                       AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.witness)
                       AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.stamp)
                       AND (SELECT count(*) FROM migo_hold_history.receipt)=2
                    """,ct),"Native cascade должен физически удалить pin, не скрыть его по RLS; новая квитанция ещё pending.");
                await tx.RollbackAsync(ct);
            }
            await UnchangedPolicyAsync(observer,baseline,ct);
            Console.WriteLine("C3B2C2B policy: exact latest sealed A1 pinned before book effects; live RLS hides sealed A2/B, ignores higher unsealed A1 on lookup. Three named native gates then physical FK cascade, explicit rollback; no committed replacement.");

            Mark("missing-mismatch");
            foreach(var omitted in new[]{true,false})
            {
                await using var tx=await BorrowAsync(owner,ct);
                var xid=await StartPolicyAsync(owner,tx,oldTtl,candidate,ct);
                if(!omitted)
                    await PinPolicyAsync(owner,tx,1,ct,wrongCutoff:true);
                await FinishGraphAsync(owner,tx,xid,candidate,ct);
                await UnchangedPolicyAsync(observer,baseline,ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514",omitted?"c3b2c2b_policy_missing":"c3b2c2b_policy_denied");
                await UnchangedPolicyAsync(observer,baseline,ct);
            }
            Console.WriteLine("C3B2C2B policy: real complete same-XID graph cannot commit without companion or with wrong pinned cutoff; original book and history unchanged.");

            Mark("future-latest");
            await using(var tx=await BorrowAsync(owner,ct))
            {
                var xid=await StartPolicyAsync(owner,tx,oldTtl,candidate,ct);
                var pin=await PinPolicyAsync(owner,tx,1,ct);
                await FinishGraphAsync(owner,tx,xid,candidate,ct);
                // Доверенный same-tx fault, не конкурентный publisher, обходящий canonical gate.
                await WriteEditionAsync(owner,tx,site,2,Edition.Future,ct);
                Need(await PinnedPolicyAsync(owner,tx,pin,ct) &&
                     await EditionFactsAsync(owner,tx,latest:2,latestFuture:true,ct) &&
                     !await new PostgresEffectiveAvailability(owner,tx).StillCurrentAsync(Tenant,Venue,pin.Revision,ct),
                     "Нужны новая реально sealed future edition и ещё действующая старая, без смены pin.");
                await AssertGateAsync(observer,held:true,ct);
                await UnchangedPolicyAsync(observer,baseline,ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c2b_policy_denied");
            }
            await UnchangedPolicyAsync(observer,baseline,ct);
            Console.WriteLine("C3B2C2B policy: same-tx trusted fault seals higher future edition after complete graph; old edition remains valid but bare COMMIT refuses fallback and rolls back publication and book.");

            Mark("late-expiry");
            await PublishAsync(owner,site,2,Edition.ShortLease,ct);
            baseline=await ReadPolicyImageAsync(observer,ct);
            await using(var tx=await BorrowAsync(owner,ct))
            {
                var xid=await StartPolicyAsync(owner,tx,oldTtl,candidate,ct);
                var pin=await PinPolicyAsync(owner,tx,2,ct);
                await FinishGraphAsync(owner,tx,xid,candidate,ct);
                Need(await ClockAsync(observer,null,ct)<pin.Until &&
                     await D1FactsAsync(observer,Session,Alternate,originalLive:true,ct),
                     "Pin и оригинальная сессия должны быть действительны после полного pending graph.");
                await UnchangedPolicyAsync(observer,baseline,ct);
                await AssertGateAsync(observer,held:true,ct);
                await WaitExpiryAsync(observer,pin.Until,ct);
                Need(await EditionFactsAsync(owner,tx,latest:2,latestFuture:false,ct) &&
                     await PinnedPolicyAsync(owner,tx,pin,ct) &&
                     !await new PostgresEffectiveAvailability(owner,tx).StillCurrentAsync(Tenant,Venue,pin.Revision,ct) &&
                     await ClockAsync(observer,null,ct)<candidate &&
                     await D1FactsAsync(observer,Session,Alternate,originalLive:true,ct),
                     "Истекла только точная новая sealed edition; старый выпуск, original D1 и candidate ещё живы.");
                await AssertGateAsync(observer,held:true,ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c2b_policy_denied");
            }
            await UnchangedPolicyAsync(observer,baseline,ct);
            await AssertGateAsync(observer,held:false,ct);
            Need(await ScalarBoolAsync(owner,null,$"""
                SELECT session_user=current_user AND nullif(current_setting('migo.tenant_id',true),'') IS NULL
                   AND nullif(current_setting('{StampName}',true),'') IS NULL
                   AND pg_current_xact_id_if_assigned() IS NULL
                   AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
                """,ct),"Тот же lease должен остаться чистым после late отката.");
            Console.WriteLine("C3B2C2B policy: native PG clock expires pinned edition after ten actual effects with original D1/candidate still live and old edition valid. Bare COMMIT named denial, independent baseline, clean lease/gate. No windows or occupancy re-read, no successful COMMIT.");
            return 0;
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg
                ?pg.SqlState+(pg.ConstraintName is { } n&&n.StartsWith("c3b2c",StringComparison.Ordinal)?"/"+n:"")
                :error.GetType().Name;
            Console.Error.WriteLine($"C3B2C2B runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task<LocalDay> PolicyDayAsync(NpgsqlConnection c,Guid tenant,Guid venue,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT timezone_name,local_day::timestamp AT TIME ZONE timezone_name,
                   (local_day+1)::timestamp AT TIME ZONE timezone_name
            FROM migo_catalog.venue CROSS JOIN LATERAL (SELECT (@game AT TIME ZONE timezone_name)::date AS local_day) d
            WHERE (tenant_id,id)=(@t,@v)
            """,c);
        q.Parameters.AddWithValue("game",Game);
        q.Parameters.AddWithValue("t",tenant);
        q.Parameters.AddWithValue("v",venue);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Need(await rows.ReadAsync(ct),"Нужна фактическая IANA зона и локальные границы суток fixture.");
        return new(tenant,venue,rows.GetString(0),rows.GetFieldValue<DateTimeOffset>(1),rows.GetFieldValue<DateTimeOffset>(2));
    }

    private static async Task<string> StartPolicyAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        DateTimeOffset oldTtl,DateTimeOffset candidate,CancellationToken ct)
    {
        await StampAsync(c,tx,Session,ct);
        return await ArmPinnedAsync(c,tx,Session,oldTtl,candidate,ct);
    }

    private static async Task<PolicyPin> PinPolicyAsync(NpgsqlConnection c,NpgsqlTransaction tx,long expected,
        CancellationToken ct,bool wrongCutoff=false)
    {
        // Не параметр revision/cutoff: оба значения получает native INSERT ... SELECT до первого book DML.
        // @fault активируется только в специальном отрицательном сценарии для late comparison.
        await using var q=new NpgsqlCommand("""
            WITH w AS MATERIALIZED (
              SELECT command_xid,tenant,venue FROM migo_c3b2c1_guard.witness
              WHERE command_xid=pg_current_xact_id_if_assigned()
            ), latest AS MATERIALIZED (
              SELECT p.revision FROM migo_d5_availability.publication p JOIN w ON (p.tenant_id,p.venue_id)=(w.tenant,w.venue)
              ORDER BY p.revision DESC LIMIT 1
            ), observed AS MATERIALIZED (SELECT clock_timestamp() AS t)
            INSERT INTO migo_c3b2c2b_late.policy_pin (command_xid,tenant,venue,revision,valid_until)
            SELECT w.command_xid,w.tenant,w.venue,e.revision,
                   e.valid_until+CASE WHEN @fault THEN interval '1 microsecond' ELSE interval '0' END
            FROM w CROSS JOIN latest l
            JOIN migo_d5_availability.edition e ON e.revision=l.revision
            JOIN migo_catalog.venue v ON (v.tenant_id,v.id,v.timezone_name)=(e.tenant_id,e.venue_id,e.zone_name)
            CROSS JOIN observed n
            WHERE (e.tenant_id,e.venue_id)=(w.tenant,w.venue) AND e.valid_from<=n.t AND n.t<e.valid_until
            RETURNING revision,valid_until,command_xid=pg_current_xact_id_if_assigned()
            """,c,tx);
        q.Parameters.AddWithValue("fault",wrongCutoff);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Need(await rows.ReadAsync(ct)&&rows.GetInt64(0)==expected&&rows.GetBoolean(2),
             "Не закреплена current latest sealed edition на том же native full XID.");
        return new(rows.GetInt64(0),rows.GetFieldValue<DateTimeOffset>(1));
    }

    private static async Task<bool> PinnedPolicyAsync(NpgsqlConnection c,NpgsqlTransaction tx,PolicyPin pin,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT EXISTS(SELECT FROM migo_c3b2c2b_late.policy_pin WHERE command_xid=pg_current_xact_id_if_assigned()
                AND (tenant,venue,revision,valid_until)=(@t,@v,@revision,@until))
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("revision",pin.Revision);
        q.Parameters.AddWithValue("until",pin.Until);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static async Task FinishGraphAsync(NpgsqlConnection c,NpgsqlTransaction tx,string xid,DateTimeOffset candidate,CancellationToken ct)
    {
        await ReleaseAsync(c,tx,ct);
        await CreateAsync(c,tx,Tenant,New,new(Subject,Admission),candidate,ct);
        await ReceiptAsync(c,tx,New,Key,IntentDigest,ct);
        await PendingAsync(c,tx,xid,10,true,candidate,ct);
    }

    private static async Task<bool> EditionFactsAsync(NpgsqlConnection c,NpgsqlTransaction tx,long latest,bool latestFuture,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            WITH seen AS MATERIALIZED (SELECT clock_timestamp() AS t)
            SELECT (SELECT max(p.revision) FROM migo_d5_availability.publication p WHERE (p.tenant_id,p.venue_id)=(@t,@v))=@latest
              AND EXISTS(SELECT FROM migo_d5_availability.edition e CROSS JOIN seen n
                         WHERE (e.tenant_id,e.venue_id,e.revision)=(@t,@v,1) AND e.valid_from<=n.t AND n.t<e.valid_until)
              AND EXISTS(SELECT FROM migo_d5_availability.edition e CROSS JOIN seen n
                         WHERE (e.tenant_id,e.venue_id,e.revision)=(@t,@v,@latest)
                            AND CASE WHEN @future THEN n.t<e.valid_from ELSE e.valid_until<=n.t END)
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("latest",latest);
        q.Parameters.AddWithValue("future",latestFuture);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static async Task<PolicyImage> ReadPolicyImageAsync(NpgsqlConnection observer,CancellationToken ct)
    {
        var state=await ReadStateAsync(observer,ct);
        await using var q=new NpgsqlCommand("""
            SELECT jsonb_build_array(
               (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,venue_id,revision) FROM migo_d5_availability.edition r),
               (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,venue_id,revision) FROM migo_d5_availability.publication r),
               (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,venue_id,revision,resource_id) FROM migo_d5_availability.resource_scope r),
               (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,venue_id,revision,resource_id,kind,ordinal) FROM migo_d5_availability.effective_window r)
            )::text
            WHERE NOT EXISTS(SELECT FROM migo_c3b2c2b_late.policy_pin)
            """,observer);
        return new(state,await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Independent observer видит pending pin."));
    }

    private static async Task UnchangedPolicyAsync(NpgsqlConnection observer,PolicyImage expected,CancellationToken ct)=>
        Need(await ReadPolicyImageAsync(observer,ct)==expected,"Independent exact book, authority, history or published edition changed.");
}

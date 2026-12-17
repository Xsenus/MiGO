using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    private static readonly Guid Alternate=Id(5,81),Foreign=Id(5,82),ShortOriginal=Id(5,83);
    private const string BothImmediate=
        "SET CONSTRAINTS migo_c3b2c1_guard.c3b2c0a_authority,migo_c3b2c1_guard.c3b2c1_witness_commit IMMEDIATE";
    private const string StampName="migo.c3b2c2a_session_id";
    private sealed record State(string Book,string Authority);

    internal static async Task<int> RunAuthorityAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var password=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(password))return 2;
        var stage="setup";
        void Mark(string name)
        {
            stage=name;
            Console.Error.WriteLine($"C3B2C2A stage: {name}");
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
            Need(owner.ProcessID!=observer.ProcessID,"Нужен независимый PG backend, а не второй SELECT одного lease.");
            await using(var tx=await owner.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(owner,tx,OtherTenant,ct);
                await ScopeAsync(owner,tx,OtherTenant,Subject,Admission,Foreign,ct);
                await tx.CommitAsync(ct);
            }
            await MintAsync(owner,Alternate,TimeSpan.FromMinutes(10),ct);
            var oldTtl=await OldExpiryAsync(observer,ct);
            var longCandidate=(await ClockAsync(observer,null,ct)).AddMinutes(2);
            var baseline=await ReadStateAsync(observer,ct);

            Mark("missing-scope");
            // Первое использование GUC на этом новом backend: фактический SQL NULL, не пустая строка после RESET.
            foreach(var stamp in new string?[]{null,"not-a-synthetic-uuid",Id(5,97).ToString("D")})
            {
                await using var tx=await BorrowAsync(owner,ct);
                if(stamp is not null)await SetLocalAsync(owner,tx,StampName,stamp,ct);
                var xid=await FinishPinnedAsync(owner,tx,Session,oldTtl,longCandidate,ct);
                await PendingAsync(owner,tx,xid,10,true,longCandidate,ct);
                if(stamp is null)
                    Need(await ScalarBoolAsync(owner,tx,$"SELECT current_setting('{StampName}',true) IS NULL",ct),
                        "Ожидался фактический NULL session scope на новом backend.");
                await UnchangedStateAsync(observer,baseline,ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c2a_session_mismatch");
                await UnchangedStateAsync(observer,baseline,ct);
            }
            await using(var tx=await BorrowAsync(owner,ct))
            {
                await StampAsync(owner,tx,Session,ct);
                var xid=await FinishPinnedAsync(owner,tx,Session,oldTtl,longCandidate,ct);
                await PendingAsync(owner,tx,xid,10,true,longCandidate,ct);
                await SetLocalAsync(owner,tx,"migo.tenant_id",OtherTenant.ToString("D"),ct);
                await ControlAsync(owner,tx,"SET LOCAL ROLE migo_c3b2c2a_authority",ct);
                Need(await ScalarBoolAsync(owner,tx,"""
                    SELECT row_security_active('migo_c3b2c1_guard.witness'::regclass)
                       AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.witness)
                    """,ct),"Wrong five-field tenant context exposed the actual queued witness.");
                await ControlAsync(owner,tx,"RESET ROLE",ct);
                // У authority настоящий queued event, но witness закрыт политикой чужого tenant.
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c2a_witness_scope");
            }
            await UnchangedStateAsync(observer,baseline,ct);
            Console.WriteLine("C3B2C2A authority: true SQL NULL, malformed and unknown stamp rejected on full graph; a mismatched tenant hides the exact queued witness and fails closed.");

            Mark("complete-control");
            foreach(var original in new[]{Session,Alternate})
            {
                var another=original==Session?Alternate:Session;
                await using var tx=await BorrowAsync(owner,ct);
                await StampAsync(owner,tx,original,ct);
                var xid=await FinishPinnedAsync(owner,tx,original,oldTtl,longCandidate,ct);
                await PendingAsync(owner,tx,xid,10,true,longCandidate,ct);
                await AssertPinnedRlsAsync(owner,tx,original,another,ct);
                await UnchangedStateAsync(observer,baseline,ct);
                await AssertGateAsync(observer,held:true,ct);
                // Положительная форма: настоящий defer authority читает witness до C1 cleanup.
                await ControlAsync(owner,tx,BothImmediate,ct);
                Need(await ScalarBoolAsync(owner,tx,"""
                    SELECT NOT EXISTS(SELECT FROM migo_c3b2c1_guard.witness)
                      AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.stamp)
                      AND (SELECT count(*) FROM migo_hold_history.receipt)=2
                    """,ct),"Обе native проверки завершают только private cleanup; new receipt ещё pending.");
                await tx.RollbackAsync(ct);
                await UnchangedStateAsync(observer,baseline,ct);
            }
            Console.WriteLine("C3B2C2A authority: both separately live original sessions pass as independent pinned controls; real SELECT-only RLS hides alternative/foreign rows. Both named events check in native order, C1 cleanup runs, then explicit rollback without committed replacement.");

            Mark("substitution");
            await using(var tx=await BorrowAsync(owner,ct))
            {
                await StampAsync(owner,tx,Session,ct);
                var xid=await FinishPinnedAsync(owner,tx,Session,oldTtl,longCandidate,ct);
                // Обычный fixture owner помнит exact XID, но у FORCE RLS нет UPDATE policy на witness.
                await using(var q=new NpgsqlCommand("""
                    UPDATE migo_c3b2c1_guard.witness SET initiating_session=@other WHERE command_xid::text=@xid
                    """,owner,tx))
                {
                    q.Parameters.AddWithValue("other",Alternate);
                    q.Parameters.AddWithValue("xid",xid);
                    Need(await q.ExecuteNonQueryAsync(ct)==0,"Исходный session pin нельзя изменить обычным SQL под owner RLS.");
                }
                await PendingAsync(owner,tx,xid,10,true,longCandidate,ct);
                await AssertPinnedRlsAsync(owner,tx,Session,Alternate,ct);
                Need(await D1FactsAsync(observer,Session,Alternate,originalLive:true,ct),"Нужны две одновременно живые сессии одной admission.");
                await SetLocalAsync(owner,tx,StampName,Alternate.ToString("D"),ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c2a_session_mismatch");
                await UnchangedStateAsync(observer,baseline,ct);
            }

            Mark("venue-hold");
            foreach(var hold in new[]{false,true})
            {
                await using var tx=await BorrowAsync(owner,ct);
                await StampAsync(owner,tx,Session,ct);
                var xid=await FinishPinnedAsync(owner,tx,Session,oldTtl,longCandidate,ct);
                await PendingAsync(owner,tx,xid,10,true,longCandidate,ct);
                await ControlAsync(owner,tx,"SET LOCAL ROLE migo_owner",ct);
                var sql=hold?"""
                    DELETE FROM migo_d6b2_fixture.permit WHERE (tenant_id,account_id,admission_id,venue_id)=(@t,@subject,@admission,@v)
                    """:"""
                    UPDATE migo_c1_read.venue_grant SET active=false WHERE (tenant_id,account_id,venue_id)=(@t,@subject,@v) AND active
                    """;
                await using(var q=new NpgsqlCommand(sql,owner,tx))
                {
                    Common(q);
                    Need(await q.ExecuteNonQueryAsync(ct)==1,"Только один точный авторизационный факт меняется в той же tx.");
                }
                await ControlAsync(owner,tx,"RESET ROLE",ct);
                await using(var q=new NpgsqlCommand("""
                    SELECT EXISTS(SELECT FROM migo_d2_scope.venue_admission
                                     WHERE (tenant_id,account_id,admission_id,venue_id)=(@t,@subject,@admission,@v))
                       AND EXISTS(SELECT FROM migo_d6b2_fixture.permit
                                     WHERE (tenant_id,account_id,admission_id,venue_id)=(@t,@subject,@admission,@v))<>@hold
                       AND EXISTS(SELECT FROM migo_c1_read.venue_grant
                                     WHERE (tenant_id,account_id,venue_id)=(@t,@subject,@v) AND active)=@hold
                    """,owner,tx))
                {
                    Common(q);
                    q.Parameters.AddWithValue("hold",hold);
                    Need(await q.ExecuteScalarAsync(ct)is true,"D2 и Hold должны различаться, и сохранять exact venue binding.");
                }
                Need(await D1FactsAsync(observer,Session,Alternate,originalLive:true,ct),"D1 должен оставаться current отдельно от fault.");
                await UnchangedStateAsync(observer,baseline,ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514",hold?"c3b2c2a_hold_denied":"c3b2c2a_d2_denied");
                await UnchangedStateAsync(observer,baseline,ct);
            }
            Console.WriteLine("C3B2C2A authority: ordinary owner RLS cannot rewrite the original pin; retarget to another simultaneously live same-admission session fails named mismatch. Separate in-tx D2 inactive grant and Hold-only removal fail named at bare COMMIT; independent auth/book/history unchanged, not cooperative races.");

            Mark("c1-regression");
            await using(var tx=await BorrowAsync(owner,ct))
            {
                await StampAsync(owner,tx,Session,ct);
                var xid=await ArmPinnedAsync(owner,tx,Session,oldTtl,longCandidate,ct);
                await ReleaseAsync(owner,tx,ct);
                await CreateAsync(owner,tx,Tenant,New,new(Subject,Admission),longCandidate,ct);
                await PendingAsync(owner,tx,xid,9,false,longCandidate,ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c1_incomplete");
                await UnchangedStateAsync(observer,baseline,ct);
            }
            await using(var tx=await BorrowAsync(owner,ct))
            {
                await StampAsync(owner,tx,Session,ct);
                var candidate=(await ClockAsync(owner,tx,ct)).AddMilliseconds(1700);
                var xid=await FinishPinnedAsync(owner,tx,Session,oldTtl,candidate,ct);
                await PendingAsync(owner,tx,xid,10,true,candidate,ct);
                await UnchangedStateAsync(observer,baseline,ct);
                await EnrolledHoldAvailabilityProof.WaitExpiryAsync(observer,candidate,ct);
                Need(await D1FactsAsync(observer,Session,Alternate,originalLive:true,ct),"C1 candidate-only control needs live pinned D1.");
                await AssertGateAsync(observer,held:true,ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c1_candidate_expired");
                await UnchangedStateAsync(observer,baseline,ct);
            }
            Console.WriteLine("C3B2C2A authority: valid pinned D1 leaves C1's actual missing-receipt and native candidate-only TTL COMMIT rejection names unchanged.");

            Mark("late-d1");
            var originalTtl=await MintAsync(owner,ShortOriginal,TimeSpan.FromMilliseconds(1850),ct);
            baseline=await ReadStateAsync(observer,ct); // только синтетический fixture seed с новым handle, не эффект команды.
            await using(var tx=await BorrowAsync(owner,ct))
            {
                await StampAsync(owner,tx,ShortOriginal,ct);
                var xid=await FinishPinnedAsync(owner,tx,ShortOriginal,oldTtl,longCandidate,ct);
                await PendingAsync(owner,tx,xid,10,true,longCandidate,ct);
                Need(await D1FactsAsync(observer,ShortOriginal,Alternate,originalLive:true,ct),"Original должен быть жив после фактических pending эффектов.");
                await UnchangedStateAsync(observer,baseline,ct);
                await AssertGateAsync(observer,held:true,ct);
                await EnrolledHoldAvailabilityProof.WaitExpiryAsync(observer,originalTtl,ct);
                Need(await D1FactsAsync(observer,ShortOriginal,Alternate,originalLive:false,ct)&&
                     await ClockAsync(observer,null,ct)<longCandidate,
                     "Истекает только original, не alternative и не candidate hold.");
                await AssertGateAsync(observer,held:true,ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c2a_d1_denied");
            }
            await UnchangedStateAsync(observer,baseline,ct);
            await AssertGateAsync(observer,held:false,ct);
            Need(await ScalarBoolAsync(owner,null,$"""
                SELECT session_user=current_user AND nullif(current_setting('migo.tenant_id',true),'') IS NULL
                   AND nullif(current_setting('{StampName}',true),'') IS NULL
                   AND pg_current_xact_id_if_assigned() IS NULL
                   AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
                """,ct),"Same owner lease должен остаться чистым после отказа.");
            Console.WriteLine("C3B2C2A authority: native clock expires only the original after complete pending graph, alternate and candidate stay live, unchanged LOCAL stamp; bare COMMIT named D1 denial rolls back. Tenant xact gate busy before COMMIT/free after rollback, independent baseline and clean lease. No D5, release, or committed replacement.");
            return 0;
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg
                ?pg.SqlState+(pg.ConstraintName is { } n&&(n.StartsWith("c3b2c1_",StringComparison.Ordinal)||
                  n.StartsWith("c3b2c2a_",StringComparison.Ordinal))?"/"+n:"")
                :error.GetType().Name;
            Console.Error.WriteLine($"C3B2C2A runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task<DateTimeOffset> MintAsync(NpgsqlConnection c,Guid session,TimeSpan duration,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,Tenant,ct);
        var expiry=(await ClockAsync(c,tx,ct))+duration;
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            VALUES (@t,@subject,@admission,@session,clock_timestamp(),@expires)
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("session",session);
        q.Parameters.AddWithValue("expires",expiry);
        Need(await q.ExecuteNonQueryAsync(ct)==1,"Нужен реальный distinct D1 session той же durable admission.");
        await tx.CommitAsync(ct);
        return expiry;
    }

    private static async Task<string> ArmPinnedAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid original,
        DateTimeOffset oldTtl,DateTimeOffset candidate,CancellationToken ct)
    {
        // Только доверенный bootstrap выбирает оригинал. Admission, account и UUID читаются из actual D1 row,
        // не из изменяемого LOCAL stamp и не из нагрузки запроса. C1 witness остаётся immutable через FORCE RLS.
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_c3b2c1_guard.witness
             (tenant,venue,subject,admission,initiating_session,old_holder,old_admission,operation,key_digest,intent_version,intent_digest,
              old_booking,old_snapshot,new_booking,new_snapshot,old_ttl,candidate_ttl,game,resources,old_req,new_req,old_alloc,new_alloc,pads)
            SELECT j.tenant_id,@v,j.account_id,j.admission_id,j.session_id,@previous,@previous_admission,'hold_replace',@key,1,@fingerprint,
                   @old,@old_snapshot,@new,@new_snapshot,@old_ttl,@candidate,tstzrange(@start,@end,'[)'),
                   @resources,@old_req,@new_req,@old_alloc,@new_alloc,@pads
              FROM migo_session_store.verified_session j
              JOIN migo_session_store.membership_admission a ON (a.tenant_id,a.account_id,a.admission_id)=
                   (j.tenant_id,j.account_id,j.admission_id)
              WHERE (j.tenant_id,j.account_id,j.session_id)=(@t,@subject,@original)
                AND j.admission_id=@admission AND a.revoked_at IS NULL AND j.revoked_at IS NULL
            RETURNING command_xid::text
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("original",original);
        q.Parameters.AddWithValue("previous",Previous);
        q.Parameters.AddWithValue("previous_admission",PreviousAdmission);
        q.Parameters.AddWithValue("old",Old.Booking);
        q.Parameters.AddWithValue("old_snapshot",Old.Snapshot);
        q.Parameters.AddWithValue("old_ttl",oldTtl);
        q.Parameters.AddWithValue("candidate",candidate);
        q.Parameters.AddWithValue("start",Intent.Start);
        q.Parameters.AddWithValue("end",Intent.End);
        q.Parameters.AddWithValue("resources",Resources);
        q.Parameters.AddWithValue("old_req",Old.Reqs);
        q.Parameters.AddWithValue("new_req",New.Reqs);
        q.Parameters.AddWithValue("old_alloc",Old.Alloc);
        q.Parameters.AddWithValue("new_alloc",New.Alloc);
        q.Parameters.AddWithValue("pads",Pads);
        return await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Не закреплена exact native D1 witness row.");
    }

    private static async Task<string> FinishPinnedAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid original,
        DateTimeOffset oldTtl,DateTimeOffset candidate,CancellationToken ct)
    {
        var xid=await ArmPinnedAsync(c,tx,original,oldTtl,candidate,ct);
        await ReleaseAsync(c,tx,ct);
        await CreateAsync(c,tx,Tenant,New,new(Subject,Admission),candidate,ct);
        await ReceiptAsync(c,tx,New,Key,IntentDigest,ct);
        return xid;
    }

    private static async Task AssertPinnedRlsAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid original,Guid another,
        CancellationToken ct)
    {
        // Только fixture bootstrap может SET ROLE; новая роль NOLOGIN и к ней нет memberships.
        await ControlAsync(c,tx,"SET LOCAL ROLE migo_c3b2c2a_authority",ct);
        await using var q=new NpgsqlCommand("""
            SELECT current_user='migo_c3b2c2a_authority' AND session_user='migo_bootstrap'
               AND row_security_active('migo_session_store.verified_session'::regclass)
               AND row_security_active('migo_d2_scope.venue_admission'::regclass)
               AND row_security_active('migo_d6b2_fixture.permit'::regclass)
               AND (SELECT count(*)=1 FROM migo_session_store.verified_session)
               AND EXISTS(SELECT FROM migo_session_store.verified_session
                           WHERE (tenant_id,account_id,admission_id,session_id)=(@t,@subject,@admission,@original))
               AND NOT EXISTS(SELECT FROM migo_session_store.verified_session WHERE session_id IN (@another,@foreign))
               AND (SELECT count(*)=1 FROM migo_d2_scope.venue_admission
                           WHERE (tenant_id,account_id,admission_id,venue_id)=(@t,@subject,@admission,@v))
               AND (SELECT count(*)=1 FROM migo_d6b2_fixture.permit)
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("original",original);
        q.Parameters.AddWithValue("another",another);
        q.Parameters.AddWithValue("foreign",Foreign);
        Need(await q.ExecuteScalarAsync(ct)is true,"Actual authority RLS should expose original only, not alternative/foreign.");
        await ControlAsync(c,tx,"RESET ROLE",ct);
    }

    private static async Task<bool> D1FactsAsync(NpgsqlConnection c,Guid original,Guid another,
        bool originalLive,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            WITH seen AS MATERIALIZED (SELECT clock_timestamp() AS t),
            eligible AS MATERIALIZED (
              SELECT j.session_id FROM migo_session_store.verified_session j
                JOIN migo_session_store.membership_admission m USING(tenant_id,account_id,admission_id)
                CROSS JOIN seen WHERE (j.tenant_id,j.account_id,j.admission_id)=(@t,@subject,@admission)
                AND j.revoked_at IS NULL AND m.revoked_at IS NULL AND m.admitted_at<=j.starts_at
                AND j.starts_at<=seen.t AND seen.t<j.expires_at
            )
            SELECT EXISTS(SELECT FROM eligible WHERE session_id=@original)=@live
               AND EXISTS(SELECT FROM eligible WHERE session_id=@another)
            """,c);
        Common(q);
        q.Parameters.AddWithValue("original",original);
        q.Parameters.AddWithValue("another",another);
        q.Parameters.AddWithValue("live",originalLive);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static async Task AssertGateAsync(NpgsqlConnection observer,bool held,CancellationToken ct)
    {
        // Путь acquisition зафиксирован в OwnerGateAsync (xact). Эта probe не объявляет pg_locks authority.
        await using var q=new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(184161052,hashtext(@tenant))",observer);
        q.Parameters.AddWithValue("tenant",Tenant.ToString("D"));
        Need(await q.ExecuteScalarAsync(ct)is bool got && got!=held,"Independent backend did not observe expected tenant gate lifetime.");
    }

    private static async Task<State> ReadStateAsync(NpgsqlConnection c,CancellationToken ct)
    {
        var image=await ImageAsync(c,ct);
        await using var q=new NpgsqlCommand("""
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,account_id,admission_id) FROM migo_session_store.membership_admission r),
                (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,session_id) FROM migo_session_store.verified_session r),
                (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,account_id,admission_id,venue_id) FROM migo_d2_scope.venue_admission r),
                (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,account_id,venue_id) FROM migo_c1_read.venue_grant r),
                (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,account_id,admission_id,venue_id) FROM migo_d6b2_fixture.permit r)
            )::text
            """,c);
        return new(image,await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Missing independent authority image."));
    }

    private static async Task UnchangedStateAsync(NpgsqlConnection c,State expected,CancellationToken ct)
    {
        Need(await ReadStateAsync(c,ct)==expected,"Authority/book/history image changed outside controlled pending transaction.");
    }

    private static Task StampAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid session,CancellationToken ct)=>
        SetLocalAsync(c,tx,StampName,session.ToString("D"),ct);

    private static async Task SetLocalAsync(NpgsqlConnection c,NpgsqlTransaction tx,string name,string value,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT set_config(@name,@value,true)",c,tx);
        q.Parameters.AddWithValue("name",name);
        q.Parameters.AddWithValue("value",value);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> ScalarBoolAsync(NpgsqlConnection c,NpgsqlTransaction? tx,string sql,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand(sql,c,tx);
        return await q.ExecuteScalarAsync(ct)is true;
    }
}

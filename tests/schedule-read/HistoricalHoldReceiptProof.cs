using System.Data;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;
using NpgsqlTypes;
using static MiGO.Api.Tests.HoldReplacementIntentV1;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

// Fixture без Attempt: результаты заранее создаёт одноразовый bootstrap. SQL читателя не открывает
// книгу и не получает admission из запроса; независимый наблюдатель проверяет отсутствие записи.
internal static class HistoricalHoldReceiptProof
{
    private static readonly Guid A=Id(1,1),B=Id(1,2),A1=Id(2,1),A2=Id(2,2),Court=Id(3,1),Court2=Id(3,2),Coach=Id(3,3);
    private static readonly DateTimeOffset Game=new(2044,2,1,12,0,0,TimeSpan.Zero);
    private const string Key="history-fixture_1",OtherKey="history-fixture_2",NewKey="history-fixture_3";
    private readonly record struct Stamp(Guid Tenant,Guid Subject,Guid Admission,Guid Session)
    {
        internal VerifiedVenueCalendarContext Context=>new(Tenant==A?"fixture-a":"fixture-b",new(Session,new(Tenant,Subject)));
    }
    private readonly record struct Anchor(Guid Booking,Guid Snapshot);
    private readonly record struct Fact(Stamp Stamp,Guid Venue,Anchor Ref,Guid Court,int Hours)
    {
        internal Demand Demand=>new(new(Stamp.Tenant,Stamp.Subject,Venue,Stamp.Admission),
            new(Court,10,20),new(Coach,30,40),Game.AddHours(Hours),Game.AddHours(Hours).AddMinutes(20));
    }
    // Не возвращает ни причину, ни решение о resend. Ноль строк, невалидный scope и сбой дают одно not-known.
    private readonly record struct Outcome(Anchor? Historical);
    private readonly record struct ReadObservation(Outcome Outcome,bool Uncertain,bool StatementCancelled);
    private readonly record struct Bound(string VirtualTransaction);

    internal static async Task<int> RunAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var passwords=new string[4];
        for(var i=0;i<passwords.Length;i++)
        {
            var value=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(value))return 2;
            passwords[i]=value!;
        }
        var stage="codec";
        void Mark(string name)
        {
            stage=name;
            Console.Error.WriteLine($"C3B2B2 stage: {name}");
        }
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(21));
            var ct=budget.Token;
            await using var route=PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",passwords[0]);
            await using var srcA=PersistentBookingMoveProof.Source(socket,"migo_hold_history_a",passwords[1],proveNoReset:true);
            await using var srcB=PersistentBookingMoveProof.Source(socket,"migo_hold_history_b",passwords[2],proveNoReset:true);
            await using var owners=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",passwords[3],maxPool:2);
            await using var owner=await owners.OpenConnectionAsync(ct);
            await using var observer=await owners.OpenConnectionAsync(ct);
            await using var ca=await srcA.OpenConnectionAsync(ct);
            await using var cb=await srcB.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(ca,socket.Run,"migo_hold_history_a",ct);
            await PersistentBookingMoveProof.IdentityAsync(cb,socket.Run,"migo_hold_history_b",ct);
            Need(new[]{owner.ProcessID,observer.ProcessID,ca.ProcessID,cb.ProcessID}.Distinct().Count()==4,
                "Нужны раздельные физические backend.");

            Mark("codec");
            await CodecAsync(observer,ct);
            Console.WriteLine("C3B2B2 historical receipt: actual PG18 byte frames and SHA-256 match pinned C# key and three UTC/offset/Unix vectors; two finite cutoffs, native invalid bounds and app-only sub-microsecond rejection.");
            Mark("seed");
            var a=new Stamp(A,Id(6,91),Id(7,91),Id(5,91));
            var b=new Stamp(B,a.Subject,a.Admission,Id(5,92));
            var stranger=new Stamp(A,Id(6,92),Id(7,92),Id(5,93));
            var viewOnly=new Stamp(A,Id(6,93),Id(7,93),Id(5,94));
            foreach(var x in new[]{a,b,stranger,viewOnly})
                Need(await PostgresVenueAuthority.MatchesRouteAsync(route,x.Context,ct),"Нет реального доверенного route.");
            await PrincipalAsync(owner,a,[A1,A2],ct);
            await PrincipalAsync(owner,b,[A1],ct);
            await PrincipalAsync(owner,stranger,[A1],ct);
            await PrincipalAsync(owner,viewOnly,[A1],ct,hold:false);
            var aa=new Fact(a,A1,new(Id(8,91),Id(9,91)),Court,0);
            var aa2=new Fact(a,A2,new(Id(8,92),Id(9,92)),Court2,1);
            var bb=aa with{Stamp=b};
            var wrongHolder=new Fact(stranger,A1,new(Id(8,93),Id(9,93)),Court,2);
            // Канонические исходные синтетические holds; это не результат команды замены.
            var until=await SeedHoldAsync(owner,aa,ct,TimeSpan.FromMilliseconds(1400));
            await SeedHoldAsync(owner,aa2,ct);
            await SeedHoldAsync(owner,bb,ct);
            await SeedHoldAsync(owner,wrongHolder,ct);
            await SeedReceiptAsync(owner,aa,Key,ct);
            await SeedReceiptAsync(owner,aa2,OtherKey,ct);
            await SeedReceiptAsync(owner,bb,Key,ct);
            await SeedReceiptAsync(owner,wrongHolder,NewKey,ct);
            Mark("constraints");
            var seeded=await ImageAsync(observer,ct);
            await SeedReceiptAsync(owner,aa2,Key,ct,where:"history_operation_key",state:"23505");
            // Обе ссылки в каждом отрицании ссылаются на существующие локальные данные, но не на один exact anchor.
            await SeedReceiptAsync(owner,wrongHolder with{Stamp=a},"invalid_holder",ct,where:"history_exact_holder");
            await SeedReceiptAsync(owner,aa with{Ref=new(aa.Ref.Booking,aa2.Ref.Snapshot)},"invalid_snapshot",ct,where:"history_exact_snapshot");
            await SeedReceiptAsync(owner,aa,"invalid_null",ct,where:"",state:"23502",missingSnapshot:true);
            foreach(var statement in new[]{"UPDATE migo_hold_history.receipt SET intent_version=1 WHERE tenant_id=@tenant",
                                           "DELETE FROM migo_hold_history.receipt WHERE tenant_id=@tenant"})
            {
                await using var tx=await owner.BeginTransactionAsync(ct);
                await using var q=new NpgsqlCommand(statement,owner,tx);
                q.Parameters.AddWithValue("tenant",A);
                await RejectAsync(q,"23514","history_immutable",ct);
            }
            Need(await ImageAsync(observer,ct)==seeded,"Сломанные ссылки/повтор/мутация изменили сохранённую книгу или receipt.");
            Console.WriteLine("C3B2B2 historical receipt: owner-only seed, valid A2 duplicate denied by shared namespace; wrong live anchors, NULL and update/delete denied; exact independent image unchanged.");

            Mark("positive");
            // До native expiry сравниваем точные ссылки с persisted roots, а не количество возвращённых строк.
            Need(await AppAsync(route,ca,a,aa.Demand,Key,ct)==new Outcome(aa.Ref)&&
                 await AppAsync(route,cb,b,bb.Demand,Key,ct)==new Outcome(bb.Ref)&&aa.Ref==bb.Ref&&a.Session!=b.Session&&
                 await AppAsync(route,ca,a,aa2.Demand,OtherKey,ct)==new Outcome(aa2.Ref)&&
                 await AppAsync(route,ca,stranger,wrongHolder.Demand,NewKey,ct)==new Outcome(wrongHolder.Ref),
                "У обеих ролей и реальных A1/A2 anchors должны быть собственные положительные исходы.");
            // Положительный A2 остаётся тем же (D1/D2/session, ключ, fingerprint, booking и receipt):
            // удаляем только Hold, проверяем deny, затем возвращаем ровно этот permit.
            await SetHoldAsync(owner,aa2,false,ct);
            Need(await DirectAsync(ca,a,aa2.Demand,OtherKey,ct,requireCompleted:true)==default&&
                 await AppAsync(route,ca,a,aa.Demand,Key,ct)==new Outcome(aa.Ref),
                 "Отсутствие только exact Hold обязано скрыть существующую A2 history и сохранить A1 access.");
            await SetHoldAsync(owner,aa2,true,ct);
            Need(await AppAsync(route,ca,a,aa2.Demand,OtherKey,ct)==new Outcome(aa2.Ref),
                 "Тот же A2 actor снова читает прежний exact outcome после восстановления только Hold.");

            Need(await DirectAsync(ca,b,bb.Demand,Key,ct)==default&&
                 await AppAsync(route,ca,a,aa2.Demand,Key,ct)==default&&
                 await AppAsync(route,ca,stranger,aa.Demand,Key,ct)==default&&
                 await AppAsync(route,ca,viewOnly,aa.Demand,Key,ct)==default&&
                 await AppAsync(route,ca,a,aa.Demand with{End=aa.Demand.End.AddTicks(10)},Key,ct)==default&&
                 await AppAsync(route,ca,a,aa.Demand with{End=aa.Demand.End.AddTicks(1)},Key,ct)==default&&
                 await AppAsync(route,ca,a,aa.Demand,"nonexistent",ct)==default&&
                 await DirectAsync(ca,a,aa.Demand,Key,ct,readOnly:false)==default&&
                 await DirectAsync(ca,a,aa.Demand,Key,ct,level:IsolationLevel.RepeatableRead)==default&&
                 await DirectAsync(ca,a,aa.Demand,Key,ct,bind:false)==default,
                "Чужой tenant/subject, полный A2 с чужим intent, без Hold, нет контекста, неправильный режим и неизвестность не выдают receipt.");
            foreach(var raw in new[]{"SELECT * FROM migo_hold_history.receipt","SELECT id FROM migo_booking.booking",
                                     "DELETE FROM migo_hold_history.receipt WHERE false","SET ROLE migo_hold_history_guard",
                                     "SELECT migo_d6c2_gate.actor_tenant()"})
            {
                await using var q=new NpgsqlCommand(raw,ca);
                var expected=raw.Contains("d6c2",StringComparison.Ordinal)?"3F000":"42501"; // Профиль C2 вообще не установлен.
                await RejectAsync(q,expected,"",ct);
            }
            Need(await ImageAsync(observer,ct)==seeded,"Read-only контроль изменил book или receipt.");
            Console.WriteLine("C3B2B2 historical receipt: positive A1/A2 and B with colliding local IDs and distinct sessions, existing A2 historical outcome withheld when only Hold is absent and recovered after exact restoration; foreign/intent denied, one caller EXECUTE only. Reads under tenant xact gate, no write XID or resource/booking row locks.");

            Mark("expiry");
            await EnrolledHoldAvailabilityProof.WaitExpiryAsync(observer,until,ct);
            var before=await ReceiptImageAsync(observer,ct);
            await ExpireAsync(owner,aa,ct);
            var expired=await ImageAsync(observer,ct);
            Need(expired!=seeded&&await ReceiptImageAsync(observer,ct)==before,
                "Native D6 transition должен изменить книгу, но не историю.");
            var second=a with{Session=Id(5,95)};
            await using(var tx=await owner.BeginTransactionAsync(ct))
            {
                await OwnerGateAsync(owner,tx,A,ct);
                await AddSessionAsync(owner,tx,second,ct);
                await tx.CommitAsync(ct);
            }
            Need(await AppAsync(route,ca,second,aa.Demand,Key,ct)==new Outcome(aa.Ref)&&
                 await ImageAsync(observer,ct)==expired,"После actual expiry новый живой session той же admission читает исторический exact ответ.");

            Mark("revoke");
            await RevokeFirstAsync(owner,observer,ca,second,aa.Demand,ct);
            var again=second with{Session=Id(5,96),Admission=Id(7,96)};
            await PrincipalAsync(owner,again,[A1],ct,newSubject:false);
            var newAnchor=aa with{Stamp=again,Ref=new(Id(8,96),Id(9,96)),Hours=3};
            await SeedHoldAsync(owner,newAnchor,ct);
            // Новый допуск реально действителен, но даже его exact собственная anchor не создаёт второй старый key.
            await SeedReceiptAsync(owner,newAnchor,Key,ct,where:"history_operation_key",state:"23505");
            await SeedReceiptAsync(owner,aa with{Stamp=again},"wrong_admission",ct,where:"history_exact_holder");
            await SeedReceiptAsync(owner,newAnchor,NewKey,ct);
            var final=await ImageAsync(observer,ct);
            Need(await AppAsync(route,ca,again,newAnchor.Demand,NewKey,ct)==new Outcome(newAnchor.Ref)&&
                 await AppAsync(route,ca,again,aa.Demand,Key,ct)==default&&
                 await AppAsync(route,ca,again,newAnchor.Demand,Key,ct)==default&&
                 await AppAsync(route,ca,a,aa.Demand,Key,ct)==default&&
                 await AppAsync(route,cb,b,bb.Demand,Key,ct)==new Outcome(bb.Ref),
                 "Свежая новая admission разрешена отдельно; прежний key и исход не оживают.");
            await UncertainAsync(owner,ca,again,newAnchor.Demand,ct);
            Mark("clean");
            Need(await ImageAsync(observer,ct)==final&&await CleanAsync(ca,ct)&&await CleanAsync(cb,ct)&&
                 await AppAsync(route,ca,again,newAnchor.Demand,NewKey,ct)==new Outcome(newAnchor.Ref)&&
                 await ImageAsync(observer,ct)==final,
                "После native refusal/statement failure тот же backend чист, книга и receipt не изменены.");
            Console.WriteLine("C3B2B2 historical receipt: native held→expired keeps exact outcome; new live same-admission session reads, actual revoke-first native tenant wait rereads and denies on same virtual transaction; valid new admission cannot read old key. Timed-out read is unknown without retry, fresh independent reads and snapshots unchanged.");
            return 0;
        }
        catch(Exception error)
        {
            string safe=error is ProofFailure?error.Message:error is PostgresException pg?pg.SqlState:error.GetType().Name;
            Console.Error.WriteLine($"C3B2B2 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task CodecAsync(NpgsqlConnection c,CancellationToken ct)
    {
        var ids=Enumerable.Range(1,6).Select(i=>Guid.Parse($"{i}a020304-0506-4708-890a-0b0c0d0e0f0{i}")).ToArray();
        var baseIntent=new Demand(new(ids[0],ids[1],ids[2],ids[3]),new(ids[4],0,60),new(ids[5],86400,1),
            Game.AddTicks(1234560),Game.AddHours(1).AddTicks(6543210));
        var offsets=baseIntent with{Start=baseIntent.Start.ToOffset(TimeSpan.FromHours(7)),
                                    End=baseIntent.End.ToOffset(TimeSpan.FromHours(-5))};
        var epoch=baseIntent with{Start=DateTimeOffset.UnixEpoch.AddTicks(-10),End=DateTimeOffset.UnixEpoch.AddTicks(10)};
        var bare=baseIntent with{Court=new(ids[4],0,0),Coach=new(ids[5],0,0)};
        var min=DateTimeOffset.MinValue.AddTicks(10);
        var max=new DateTimeOffset(DateTime.MaxValue.Ticks-DateTime.MaxValue.Ticks%10,TimeSpan.Zero);
        await using var tx=await c.BeginTransactionAsync(ct);
        await ControlAsync(c,tx,"SET TRANSACTION READ ONLY; SET LOCAL TIME ZONE 'Pacific/Chatham'",ct);
        foreach(var d in new[]{baseIntent,offsets,epoch,bare with{Start=min,End=min.AddTicks(10)},
                bare with{Start=max.AddTicks(-10),End=max},bare with{Start=min.AddTicks(-10),End=min.AddTicks(10)},
                baseIntent with{Start=min,End=min.AddTicks(10)},baseIntent with{Court=new(ids[4],0,86401)}})
        {
            await using var q=new NpgsqlCommand("""
                WITH f AS MATERIALIZED (
                  SELECT migo_hold_history.intent_frame(@ids,@lo::timestamptz,@hi::timestamptz,@pads) AS intent,
                         convert_to('migo/hold-replace/key/v1','UTF8')||decode('00','hex')||convert_to('fixture-Key_42','UTF8') AS key)
                SELECT intent,sha256(intent),key,sha256(key),pg_current_xact_id_if_assigned() IS NULL FROM f
                """,c,tx);
            q.Parameters.AddWithValue("ids",ids);
            q.Parameters.AddWithValue("lo",d.Start.ToString("O",System.Globalization.CultureInfo.InvariantCulture));
            q.Parameters.AddWithValue("hi",d.End.ToString("O",System.Globalization.CultureInfo.InvariantCulture));
            q.Parameters.AddWithValue("pads",Pads(d));
            await using var rows=await q.ExecuteReaderAsync(ct);
            Need(await rows.ReadAsync(ct)&&BytesMatch(rows,0,IntentFrame(d))&&BytesMatch(rows,1,Fingerprint(d))&&
                BytesMatch(rows,2,KeyFrame("fixture-Key_42"))&&BytesMatch(rows,3,KeyDigest("fixture-Key_42"))&&rows.GetBoolean(4),
                "PostgreSQL frame/hash differs from exact codec vector.");
        }
        Need(IntentFrame(baseIntent with{Start=baseIntent.Start.AddTicks(1)}) is null,
            "Sub-microsecond must fail before Npgsql converts it.");
        await tx.RollbackAsync(ct);

        static bool BytesMatch(NpgsqlDataReader r,int n,byte[]? bytes)=>
            bytes is null?r.IsDBNull(n):!r.IsDBNull(n)&&bytes.AsSpan().SequenceEqual(r.GetFieldValue<byte[]>(n));
    }

    private static async Task PrincipalAsync(NpgsqlConnection c,Stamp stamp,Guid[] venues,CancellationToken ct,
        bool hold=true,bool newSubject=true)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,stamp.Tenant,ct);
        await using(var q=new NpgsqlCommand(newSubject?"""
            INSERT INTO migo_c1_read.membership(tenant_id,account_id,active) VALUES (@tenant,@subject,true);
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id) VALUES (@tenant,@subject,@admission);
            """:"""
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id) VALUES (@tenant,@subject,@admission);
            """,c,tx))
        {
            AddStamp(q,stamp);
            Need(await q.ExecuteNonQueryAsync(ct)==(newSubject?2:1),"Нужна отдельная D1 admission.");
        }
        await AddSessionAsync(c,tx,stamp,ct);
        foreach(var venue in venues)
        {
            const string permit="""
                INSERT INTO migo_d6b2_fixture.permit(tenant_id,account_id,admission_id,venue_id)
                VALUES (@tenant,@subject,@admission,@venue);
                """;
            await using var q=new NpgsqlCommand("""
                INSERT INTO migo_c1_read.venue_calendar_projection(tenant_id,venue_id)
                    VALUES (@tenant,@venue) ON CONFLICT DO NOTHING;
                INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active)
                    VALUES (@tenant,@subject,@venue,true) ON CONFLICT DO NOTHING;
                INSERT INTO migo_d2_scope.venue_admission(tenant_id,account_id,admission_id,venue_id)
                    VALUES (@tenant,@subject,@admission,@venue);
                """+(hold?permit:string.Empty),c,tx);
            AddStamp(q,stamp);
            q.Parameters.AddWithValue("venue",venue);
            Need(await q.ExecuteNonQueryAsync(ct)>=(hold?2:1),"Нужны scoped D2/Hold факты.");
        }
        await tx.CommitAsync(ct);
    }

    private static async Task SetHoldAsync(NpgsqlConnection c,Fact f,bool enabled,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,f.Stamp.Tenant,ct);
        var sql=enabled?"""
            INSERT INTO migo_d6b2_fixture.permit(tenant_id,account_id,admission_id,venue_id)
            VALUES (@tenant,@subject,@admission,@venue)
            """:"""
            DELETE FROM migo_d6b2_fixture.permit
            WHERE (tenant_id,account_id,admission_id,venue_id)=(@tenant,@subject,@admission,@venue)
            """;
        await using var q=new NpgsqlCommand(sql,c,tx);
        AddStamp(q,f.Stamp);
        q.Parameters.AddWithValue("venue",f.Venue);
        Need(await q.ExecuteNonQueryAsync(ct)==1,"Изменяется только один известный fixture Hold permit.");
        await tx.CommitAsync(ct);
    }

    private static async Task AddSessionAsync(NpgsqlConnection c,NpgsqlTransaction tx,Stamp stamp,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            VALUES (@tenant,@subject,@admission,@session,clock_timestamp(),clock_timestamp()+interval '1 hour')
            """,c,tx);
        AddStamp(q,stamp);
        q.Parameters.AddWithValue("session",stamp.Session);
        Need(await q.ExecuteNonQueryAsync(ct)==1,"Нужна новая реальная D1 сессия.");
    }

    private static async Task<DateTimeOffset> SeedHoldAsync(NpgsqlConnection c,Fact f,CancellationToken ct,TimeSpan? ttl=null)
    {
        var d=f.Demand;
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,f.Stamp.Tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,f.Stamp.Tenant,[d.Court.Id,d.Coach.Id],ct);
        await using var q=new NpgsqlCommand("SELECT clock_timestamp()",c,tx);
        var expiry=new DateTimeOffset((DateTime)(await q.ExecuteScalarAsync(ct))!)+(ttl??TimeSpan.FromMinutes(10));
        var h=new LedgerInsertHeader(f.Stamp.Tenant,f.Venue,f.Ref.Booking,f.Ref.Snapshot,d.Start,d.End,true);
        await PostgresLedgerInsert.InsertEnrolledHoldHeaderAsync(c,tx,h,expiry,new(f.Stamp.Subject,f.Stamp.Admission),ct);
        await PostgresLedgerInsert.InsertAllocationAsync(c,tx,h,new(d.Court.Id,Guid.NewGuid(),Guid.NewGuid(),d.Court.Before,d.Court.After),false,ct,true);
        await PostgresLedgerInsert.InsertAllocationAsync(c,tx,h,new(d.Coach.Id,Guid.NewGuid(),Guid.NewGuid(),d.Coach.Before,d.Coach.After),true,ct,true);
        await tx.CommitAsync(ct);
        return expiry;
    }

    private static async Task SeedReceiptAsync(NpgsqlConnection c,Fact f,string key,CancellationToken ct,
        string? where=null,string state="23503",bool missingSnapshot=false)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,f.Stamp.Tenant,ct);
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_hold_history.receipt
                (tenant_id,subject_id,operation,key_digest,venue_id,admission_id,intent_version,intent_digest,booking_id,snapshot_id,outcome)
            VALUES (@tenant,@subject,'hold_replace',@key,@venue,@admission,1,@intent,@booking,@snapshot,'replacement_held')
            """,c,tx);
        AddStamp(q,f.Stamp);
        q.Parameters.AddWithValue("key",KeyDigest(key)!);
        q.Parameters.AddWithValue("intent",Fingerprint(f.Demand)!);
        q.Parameters.AddWithValue("venue",f.Venue);
        q.Parameters.AddWithValue("booking",f.Ref.Booking);
        q.Parameters.AddWithValue("snapshot",NpgsqlDbType.Uuid,missingSnapshot?DBNull.Value:f.Ref.Snapshot);
        if(where is not null)await RejectAsync(q,state,where,ct);
        else
        {
            Need(await q.ExecuteNonQueryAsync(ct)==1,"Нужна известная синтетическая historical receipt.");
            await tx.CommitAsync(ct);
        }
    }

    private static async Task ExpireAsync(NpgsqlConnection c,Fact f,CancellationToken ct)
    {
        var d=f.Demand;
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerGateAsync(c,tx,f.Stamp.Tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,f.Stamp.Tenant,[d.Court.Id,d.Coach.Id],ct);
        await using var q=new NpgsqlCommand("""
            UPDATE migo_booking.booking SET state='expired'
              WHERE (tenant_id,id,current_snapshot_id,state)=(@tenant,@booking,@snapshot,'held')
                AND expires_at<=clock_timestamp();
            UPDATE migo_booking.allocation SET state='released'
              WHERE (tenant_id,booking_id,snapshot_id,state)=(@tenant,@booking,@snapshot,'held');
            """,c,tx);
        AddStamp(q,f.Stamp);
        q.Parameters.AddWithValue("booking",f.Ref.Booking);
        q.Parameters.AddWithValue("snapshot",f.Ref.Snapshot);
        Need(await q.ExecuteNonQueryAsync(ct)==3,"Нативное истечение затрагивает только root+2 allocations.");
        await tx.CommitAsync(ct);
    }

    private static async Task<Outcome> AppAsync(NpgsqlDataSource route,NpgsqlConnection actor,
        Stamp stamp,Demand d,string key,CancellationToken ct)
    {
        // Только синтетический adapter: из d используются venue и игровое окно, tenant, subject и admission
        // не отправляются из d; route проверяется по доверенному Stamp, а admission заново определяет БД.
        if(IntentFrame(d) is null||KeyDigest(key) is null)return default;
        try
        {
            return await PostgresVenueAuthority.MatchesRouteAsync(route,stamp.Context,ct)
                ?await DirectAsync(actor,stamp,d,key,ct):default;
        }
        catch(NpgsqlException) { return default; }
    }

    private static async Task<Outcome> DirectAsync(NpgsqlConnection c,Stamp stamp,Demand d,string key,
        CancellationToken ct,bool readOnly=true,IsolationLevel level=IsolationLevel.ReadCommitted,bool bind=true,
        bool requireCompleted=false)
    {
        await using var tx=await c.BeginTransactionAsync(level,ct);
        await BindAsync(c,tx,stamp,d.Scope.Venue,readOnly,bind,ct);
        var before=await LeaseAsync(c,tx,tenantLock:false,ct);
        var observed=await ReadOnceAsync(c,tx,stamp,d,key,ct);
        if(observed.Uncertain)
        {
            // В различающей проверке deny должен прийти нулём строк, не таймаутом или SQL-ошибкой.
            Need(!requireCompleted,"Withdrawal control did not finish the SQL statement.");
            return default; // disposal rolls back; there is no retry or second effect
        }
        var result=observed.Outcome;
        var after=await LeaseAsync(c,tx,tenantLock:result.Historical is not null,ct);
        Need(before==after,"Read-only проверка должна остаться на том же virtual transaction.");
        await tx.CommitAsync(ct);
        return result;
    }

    private static async Task BindAsync(NpgsqlConnection c,NpgsqlTransaction tx,Stamp stamp,Guid venue,
        bool readOnly,bool bind,CancellationToken ct)
    {
        if(readOnly)await ControlAsync(c,tx,"SET TRANSACTION READ ONLY",ct);
        if(!bind)return;
        await using var q=new NpgsqlCommand("""
            SELECT set_config('migo.tenant_id',@tenant,true),set_config('migo.session_subject_id',@subject,true),
                   set_config('migo.hold_history_venue_id',@venue,true)
            """,c,tx);
        q.Parameters.AddWithValue("tenant",stamp.Tenant.ToString("D"));
        q.Parameters.AddWithValue("subject",stamp.Subject.ToString("D"));
        q.Parameters.AddWithValue("venue",venue.ToString("D"));
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task<ReadObservation> ReadOnceAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        Stamp stamp,Demand d,string key,CancellationToken ct)
    {
        try { return new(await ReadAsync(c,tx,stamp,d,key,ct),false,false); }
        catch(NpgsqlException e) { return new(default,true,e is PostgresException p&&p.SqlState=="57014"); }
    }

    private static async Task<Outcome> ReadAsync(NpgsqlConnection c,NpgsqlTransaction tx,Stamp stamp,
        Demand d,string key,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT booking_id,snapshot_id FROM migo_hold_history.reconcile(@session,@court,@coach,@lo,@hi,@pads,@key)
            """,c,tx);
        q.Parameters.AddWithValue("session",stamp.Session);
        q.Parameters.AddWithValue("court",d.Court.Id);
        q.Parameters.AddWithValue("coach",d.Coach.Id);
        q.Parameters.AddWithValue("lo",d.Start.ToUniversalTime());
        q.Parameters.AddWithValue("hi",d.End.ToUniversalTime());
        q.Parameters.AddWithValue("pads",Pads(d));
        q.Parameters.AddWithValue("key",KeyDigest(key)!);
        await using var rows=await q.ExecuteReaderAsync(ct);
        if(!await rows.ReadAsync(ct))return default;
        var own=new Anchor(rows.GetGuid(0),rows.GetGuid(1));
        Need(!await rows.ReadAsync(ct),"Исторический поиск вернул больше одного исхода.");
        return new(own);
    }

    private static async Task<Bound> LeaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,bool tenantLock,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT virtualtransaction FROM pg_locks
             WHERE pid=pg_backend_pid() AND locktype='virtualxid' AND mode='ExclusiveLock' AND granted
               AND pg_current_xact_id_if_assigned() IS NULL
               AND NOT EXISTS(SELECT FROM pg_locks l WHERE l.pid=pg_backend_pid()
                  AND (l.locktype='tuple'
                    OR (l.locktype='relation' AND EXISTS(SELECT FROM pg_class r JOIN pg_namespace n ON n.oid=r.relnamespace
                             WHERE r.oid=l.relation AND n.nspname='migo_booking'))
                    OR (l.locktype='advisory' AND
                    (l.classid<>184161052 OR l.objsubid<>2 OR l.mode<>'ExclusiveLock'))))
               AND (NOT @must OR EXISTS(SELECT FROM pg_locks l WHERE l.pid=pg_backend_pid() AND l.locktype='advisory'
                    AND l.classid=184161052 AND l.objsubid=2 AND l.objid::bigint=(hashtext(current_setting('migo.tenant_id',true))::bigint & 4294967295)
                    AND l.granted))
            """,c,tx);
        q.Parameters.AddWithValue("must",tenantLock);
        return await q.ExecuteScalarAsync(ct) is string v?new(v):throw new ProofFailure("No exact read-only lock/no-XID evidence.");
    }

    private static async Task RevokeFirstAsync(NpgsqlConnection owner,NpgsqlConnection witness,NpgsqlConnection actor,
        Stamp stamp,Demand d,CancellationToken ct)
    {
        await using var read=await actor.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await BindAsync(actor,read,stamp,d.Scope.Venue,true,true,ct);
        var virtualTx=await LeaseAsync(actor,read,false,ct);
        await using var revoke=await owner.BeginTransactionAsync(ct);
        await OwnerGateAsync(owner,revoke,stamp.Tenant,ct);
        await using(var sql=new NpgsqlCommand("""
            UPDATE migo_session_store.membership_admission SET revoked_at=clock_timestamp()
            WHERE (tenant_id,account_id,admission_id)=(@tenant,@subject,@admission) AND revoked_at IS NULL
            """,owner,revoke))
        {
            AddStamp(sql,stamp);
            Need(await sql.ExecuteNonQueryAsync(ct)==1,"Нужен реальный pending D1 revoke.");
        }
        using var pendingCt=CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending=ReadAsync(actor,read,stamp,d,Key,pendingCt.Token);
        var committed=false;
        try
        {
            await WaitForGateAsync(witness,actor.ProcessID,owner.ProcessID,stamp.Tenant,virtualTx,pending,ct);
            await revoke.CommitAsync(ct);
            committed=true;
            Need(await pending==default&&await LeaseAsync(actor,read,true,ct)==virtualTx,
                "Sentinel after actual revoke-first wait must deny on the same clean read lease.");
        }
        finally
        {
            try
            {
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if(!committed)await revoke.RollbackAsync(cleanup.Token);
            }
            finally
            {
                if(!pending.IsCompleted)await pendingCt.CancelAsync();
                try { await pending; } catch(NpgsqlException) { } catch(OperationCanceledException) { }
            }
        }
        await read.CommitAsync(ct);
    }

    private static async Task WaitForGateAsync(NpgsqlConnection observe,int actor,int owner,Guid tenant,
        Bound lease,Task pending,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(1.5));
        await using var q=new NpgsqlCommand("""
            SELECT @owner=ANY(pg_blocking_pids(@actor)) AND EXISTS (
                SELECT FROM pg_locks WHERE pid=@actor AND locktype='advisory' AND classid=184161052
                  AND objsubid=2 AND objid::bigint=(hashtext(@tenant)::bigint & 4294967295)
                  AND NOT granted AND mode='ExclusiveLock' AND virtualtransaction=@lease)
            """,observe);
        q.Parameters.AddWithValue("owner",owner);
        q.Parameters.AddWithValue("actor",actor);
        q.Parameters.AddWithValue("tenant",tenant.ToString("D"));
        q.Parameters.AddWithValue("lease",lease.VirtualTransaction);
        while(!pending.IsCompleted)
        {
            if(await q.ExecuteScalarAsync(timeout.Token)is true)return;
            await Task.Delay(10,timeout.Token);
        }
        throw new ProofFailure("Не наблюдался native blocker canonical tenant gate.");
    }

    private static async Task UncertainAsync(NpgsqlConnection owner,NpgsqlConnection actor,Stamp stamp,Demand d,CancellationToken ct)
    {
        // Прямой вызов доказывает не просто absent key: живой собственный anchor за действительно занятым gate.
        // Поломка запроса не повторяет его и не открывает право нового ключа. C3B2B2 не моделирует потерю COMMIT.
        await using var blocker=await owner.BeginTransactionAsync(ct);
        await OwnerGateAsync(owner,blocker,stamp.Tenant,ct);
        await using var tx=await actor.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await BindAsync(actor,tx,stamp,d.Scope.Venue,true,true,ct);
        await ControlAsync(actor,tx,"SET LOCAL statement_timeout='250ms'",ct);
        var mapped=await ReadOnceAsync(actor,tx,stamp,d,NewKey,ct);
        Need(mapped is {Uncertain:true,StatementCancelled:true,Outcome.Historical:null},
            "Занятый fixture gate должен прервать реальное чтение; тот же mapper не даёт известного исхода.");
        await tx.RollbackAsync(ct);
        await blocker.RollbackAsync(ct);
    }

    private static async Task<string> ReceiptImageAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,subject_id,key_digest)::text FROM migo_hold_history.receipt r
            """,c);
        return await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Нет независимого receipt snapshot.");
    }

    private static async Task<string> ImageAsync(NpgsqlConnection c,CancellationToken ct)=>
        await EnrolledHoldAvailabilityProof.ImageAsync(c,ct)+"|"+await ReceiptImageAsync(c,ct);

    private static async Task<bool> CleanAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT FROM unnest(ARRAY['migo.tenant_id','migo.session_subject_id','migo.hold_history_venue_id']) k
                                   WHERE nullif(current_setting(k,true),'') IS NOT NULL)
               AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
            """,c);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static async Task RejectAsync(NpgsqlCommand q,string state,string name,CancellationToken ct)
    {
        try { await q.ExecuteNonQueryAsync(ct); }
        catch(PostgresException e) when(e.SqlState==state&&(name.Length==0||e.ConstraintName==name)) { return; }
        throw new ProofFailure("Expected native scoped SQL rejection did not occur.");
    }

    private static async Task ControlAsync(NpgsqlConnection c,NpgsqlTransaction tx,string sql,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand(sql,c,tx);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static int[] Pads(Demand d)=>[d.Court.Before,d.Court.After,d.Coach.Before,d.Coach.After];

    private static void AddStamp(NpgsqlCommand q,Stamp s)
    {
        q.Parameters.AddWithValue("tenant",s.Tenant);
        q.Parameters.AddWithValue("subject",s.Subject);
        q.Parameters.AddWithValue("admission",s.Admission);
    }

    private static Guid Id(int group,int value)=>Guid.Parse($"{group}0000000-0000-0000-0000-{value:D12}");
    private static void Need(bool pass,string message)
    {
        if(!pass)throw new ProofFailure(message);
    }
}

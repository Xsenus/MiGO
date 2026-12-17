using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;
using static MiGO.Api.Tests.HoldReplacementIntentV1;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

// Только доверенный bootstrap disposable PG18; ни одной writer LOGIN/API или успешного COMMIT.
internal static partial class PendingHoldWitnessProof
{
    private static readonly Guid Tenant=Id(1,1),OtherTenant=Id(1,2), Venue=Id(2,1), OtherVenue=Id(2,2),
        Court=Id(3,1),Coach=Id(3,3),Subject=Id(6,41),Admission=Id(7,41),Session=Id(5,41),
        Previous=Id(6,42),PreviousAdmission=Id(7,42),PreviousSession=Id(5,42);
    private static readonly Guid[] Resources=[Court,Coach];
    private static readonly int[] Pads=[10,20,30,40];
    private static readonly DateTimeOffset Game=new(2044,2,10,12,0,0,TimeSpan.Zero);
    private static readonly Demand Intent=new(new(Tenant,Subject,Venue,Admission),
        new(Court,Pads[0],Pads[1]),new(Coach,Pads[2],Pads[3]),Game,Game.AddMinutes(20));
    private static readonly byte[] Key=KeyDigest("fixture-c1-pending")!, IntentDigest=Fingerprint(Intent)!,
        PriorKey=KeyDigest("fixture-c1-prior")!;
    private static readonly TimeSpan PriorOffset=TimeSpan.FromHours(2);
    private const string NamedImmediate="SET CONSTRAINTS migo_c3b2c1_guard.c3b2c1_witness_commit IMMEDIATE";

    private readonly record struct Pair(Guid Booking,Guid Snapshot,Guid[] Reqs,Guid[] Alloc)
    {
        internal LedgerInsertHeader Header(Guid tenant,TimeSpan offset)=>new(tenant,Venue,Booking,Snapshot,Intent.Start+offset,Intent.End+offset,true);
    }
    private static readonly Pair Old=new(Id(8,41),Id(9,41),[Id(4,41),Id(4,42)],[Id(3,71),Id(3,72)]);
    private static readonly Pair New=new(Id(8,43),Id(9,43),[Id(4,43),Id(4,44)],[Id(3,73),Id(3,74)]);
    private static readonly Pair Prior=new(Id(8,45),Id(9,45),[Id(4,45),Id(4,46)],[Id(3,75),Id(3,76)]);

    internal static async Task<int> RunAsync(string path,bool seed)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var password=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(password))return 2;
        var stage=seed?"seed":"baseline";
        void Mark(string name)
        {
            stage=name;
            Console.Error.WriteLine($"C3B2C1 stage: {name}");
        }
        try
        {
            Mark(stage);
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(19));
            var ct=budget.Token;
            await using var src=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,proveNoReset:true,maxPool:2);
            await using var owner=await src.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(owner,socket.Run,"migo_bootstrap",ct);
            if(seed)
            {
                await SeedAsync(owner,ct);
                Console.WriteLine("C3B2C1 witness: existing A/B enrolled holds and one unrelated same-subject history seeded before overlay; no candidate receipt.");
                return 0;
            }
            await using var observe=await src.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observe,socket.Run,"migo_bootstrap",ct);
            Need(owner.ProcessID!=observe.ProcessID,"Нужен независимый backend, а не второй snapshot в том же lease.");
            var oldTtl=await OldExpiryAsync(observe,ct);
            var baseline=await ImageAsync(observe,ct);
            var longTtl=(await ClockAsync(observe,null,ct)).AddMinutes(2);

            Mark("unarmed");
            foreach(var old in new[]{true,false})
            {
                await using var tx=await BorrowAsync(owner,ct);
                if(old)
                    await RejectedAsync(()=>RootReleaseAsync(owner,tx,ct),"23514","c3b2c1_unarmed");
                else
                    await RejectedAsync(()=>RootInsertAsync(owner,tx,longTtl,Venue,ct),"23514","c3b2c1_unarmed");
                await tx.RollbackAsync(ct);
                await UnchangedAsync(observe,baseline,ct);
            }
            await using(var tx=await BorrowAsync(owner,ct))
            {
                await ControlAsync(owner,tx,NamedImmediate,ct);
                await RejectedAsync(()=>ArmAsync(owner,tx,oldTtl,longTtl,ct),"23514","c3b2c1_incomplete");
                await tx.RollbackAsync(ct);
            }
            await UnchangedAsync(observe,baseline,ct);

            Mark("wrong-duplicate");
            await using(var tx=await BorrowAsync(owner,ct))
            {
                await ArmAsync(owner,tx,oldTtl,longTtl,ct);
                // A2 реально есть; root иначе допустим как enrolled INSERT, но вне exact witness.
                await RejectedAsync(()=>RootInsertAsync(owner,tx,longTtl,OtherVenue,ct),"23514","c3b2c1_wrong_edge");
                await tx.RollbackAsync(ct);
            }
            await using(var tx=await BorrowAsync(owner,ct))
            {
                await ArmAsync(owner,tx,oldTtl,longTtl,ct);
                // Только privileged отрицательная проба: дублируем private ordinal до настоящего UPDATE.
                await using var duplicate=new NpgsqlCommand("""
                    INSERT INTO migo_c3b2c1_guard.stamp(command_xid,effect_kind,ordinal,entity)
                    VALUES (pg_current_xact_id(),'old_root',0,@old)
                    """,owner,tx);
                duplicate.Parameters.AddWithValue("old",Old.Booking);
                Need(await duplicate.ExecuteNonQueryAsync(ct)==1,"Duplicate probe requires an existing exact private ordinal.");
                await RejectedAsync(()=>RootReleaseAsync(owner,tx,ct),"23505","c3b2c1_stamp_key");
                await tx.RollbackAsync(ct);
            }
            await UnchangedAsync(observe,baseline,ct);
            Console.WriteLine("C3B2C1 witness: unarmed actual otherwise-valid old UPDATE and new INSERT rejected before DML; early IMMEDIATE, armed wrong venue and actual duplicate AFTER stamp rejected; independent rows unchanged.");

            Mark("incomplete");
            foreach(var addNew in new[]{false,true})
            {
                await using var tx=await BorrowAsync(owner,ct);
                var xid=await ArmAsync(owner,tx,oldTtl,longTtl,ct);
                await ReleaseAsync(owner,tx,ct);
                if(addNew)
                    await CreateAsync(owner,tx,Tenant,New,new(Subject,Admission),longTtl,ct);
                await PendingAsync(owner,tx,xid,addNew?9:3,false,longTtl,ct);
                await UnchangedAsync(observe,baseline,ct);
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c1_incomplete");
                await UnchangedAsync(observe,baseline,ct);
            }
            Console.WriteLine("C3B2C1 witness: pending actual old 1+2 and separate full old/new graph without receipt both reach bare COMMIT and fail named incomplete; no receipt synthesis or partial persistence.");

            Mark("complete-rollback");
            await using(var tx=await BorrowAsync(owner,ct))
            {
                var xid=await CompleteAsync(owner,tx,oldTtl,longTtl,ct);
                await PendingAsync(owner,tx,xid,10,true,longTtl,ct);
                await UnchangedAsync(observe,baseline,ct);
                await CleanupReadsAsync(owner,tx,ct);
                // Только привилегированное наблюдение cleanup definer. НЕ успешный COMMIT.
                await ControlAsync(owner,tx,NamedImmediate,ct);
                await using var q=new NpgsqlCommand("""
                    SELECT pg_current_xact_id_if_assigned()::text=@xid
                       AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.witness)
                       AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.stamp)
                       AND (SELECT count(*) FROM migo_hold_history.receipt WHERE key_digest=@key)=1
                    """,owner,tx);
                q.Parameters.AddWithValue("xid",xid);
                q.Parameters.AddWithValue("key",Key);
                Need(await q.ExecuteScalarAsync(ct)is true,"Named guard должен удалить только private proof, не pending receipt.");
                await tx.RollbackAsync(ct);
            }
            await UnchangedAsync(observe,baseline,ct);
            Console.WriteLine("C3B2C1 witness: actual 10 distinct full-XID stamps, exact old/new edges and one pending receipt; cleanup role sees exact candidate, not prior same-subject history/foreign book, separate backend still sees baseline. Privileged named IMMEDIATE cleans only stamps/witness, explicit rollback follows, no success COMMIT.");

            Mark("candidate-late");
            await using(var tx=await BorrowAsync(owner,ct))
            {
                var shortTtl=(await ClockAsync(owner,tx,ct)).AddMilliseconds(1450);
                var xid=await CompleteAsync(owner,tx,oldTtl,shortTtl,ct);
                await PendingAsync(owner,tx,xid,10,true,shortTtl,ct);
                await UnchangedAsync(observe,baseline,ct);
                await EnrolledHoldAvailabilityProof.WaitExpiryAsync(observe,shortTtl,ct);
                // Без прикладной проверки или DML после наблюдения expiry: именно deferred bare COMMIT.
                await RejectedAsync(()=>tx.CommitAsync(ct),"23514","c3b2c1_candidate_expired");
            }
            await UnchangedAsync(observe,baseline,ct);
            await using var clean=new NpgsqlCommand("""
                SELECT session_user=current_user AND nullif(current_setting('migo.tenant_id',true),'') IS NULL
                   AND pg_current_xact_id_if_assigned() IS NULL
                   AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
                """,owner);
            Need(await clean.ExecuteScalarAsync(ct)is true,"У той же физической сессии остались LOCAL, роль или locks.");
            Console.WriteLine("C3B2C1 witness: actual pending new TTL was live, then native clock expired; bare COMMIT failed named candidate-expired with exact independent baseline and clean same lease. No late D1/D5, no committed replacement.");
            return 0;
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg
                ?pg.SqlState+(pg.ConstraintName is { } n&&n.StartsWith("c3b2c1_",StringComparison.Ordinal)?"/"+n:"")
                :error.GetType().Name;
            Console.Error.WriteLine($"C3B2C1 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task SeedAsync(NpgsqlConnection owner,CancellationToken ct)
    {
        foreach(var tenant in new[]{Tenant,OtherTenant})
        {
            await using var tx=await owner.BeginTransactionAsync(ct);
            await OwnerGateAsync(owner,tx,tenant,ct);
            await PostgresLedgerInsert.LockAsync(owner,tx,tenant,Resources,ct);
            await ScopeAsync(owner,tx,tenant,Previous,PreviousAdmission,tenant==Tenant?PreviousSession:Id(5,44),ct);
            if(tenant==Tenant)
                await ScopeAsync(owner,tx,tenant,Subject,Admission,Session,ct);
            var now=await ClockAsync(owner,tx,ct);
            await CreateAsync(owner,tx,tenant,Old,new(Previous,PreviousAdmission),
                now+(tenant==Tenant?TimeSpan.FromMilliseconds(200):TimeSpan.FromMinutes(10)),ct);
            if(tenant==Tenant)
            {
                // Исторический положительный контроль уже существует в том же tenant/subject/venue/admission,
                // но на отдельном valid hold, другом key и точном другом anchor; это не candidate.
                await CreateAsync(owner,tx,tenant,Prior,new(Subject,Admission),now.AddMinutes(10),ct,PriorOffset);
                var known=Intent with{Start=Intent.Start+PriorOffset,End=Intent.End+PriorOffset};
                await ReceiptAsync(owner,tx,Prior,PriorKey,Fingerprint(known)!,ct);
            }
            await tx.CommitAsync(ct);
        }
    }

    private static async Task ScopeAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,Guid person,
        Guid admission,Guid session,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_c1_read.membership(tenant_id,account_id,active) VALUES (@t,@p,true);
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id) VALUES (@t,@p,@a);
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
                VALUES (@t,@p,@a,@s,clock_timestamp(),clock_timestamp()+interval '1 hour');
            INSERT INTO migo_c1_read.venue_calendar_projection(tenant_id,venue_id) VALUES (@t,@v) ON CONFLICT DO NOTHING;
            INSERT INTO migo_c1_read.venue_grant(tenant_id,account_id,venue_id,active) VALUES (@t,@p,@v,true);
            INSERT INTO migo_d2_scope.venue_admission VALUES (@t,@p,@a,@v);
            INSERT INTO migo_d6b2_fixture.permit VALUES (@t,@p,@a,@v);
            """,c,tx);
        q.Parameters.AddWithValue("t",tenant);
        q.Parameters.AddWithValue("v",Venue);
        q.Parameters.AddWithValue("p",person);
        q.Parameters.AddWithValue("a",admission);
        q.Parameters.AddWithValue("s",session);
        Need(await q.ExecuteNonQueryAsync(ct)>=6,"Не созданы точные synthetic D1/D2/Hold facts.");
    }

    private static async Task<NpgsqlTransaction> BorrowAsync(NpgsqlConnection c,CancellationToken ct)
    {
        var tx=await c.BeginTransactionAsync(ct);
        try
        {
            await OwnerGateAsync(c,tx,Tenant,ct);
            await PostgresLedgerInsert.LockAsync(c,tx,Tenant,Resources,ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    private static async Task<string> ArmAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        DateTimeOffset oldTtl,DateTimeOffset candidate,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_c3b2c1_guard.witness
             (tenant,venue,subject,admission,initiating_session,old_holder,old_admission,operation,key_digest,intent_version,intent_digest,
              old_booking,old_snapshot,new_booking,new_snapshot,old_ttl,candidate_ttl,game,resources,old_req,new_req,old_alloc,new_alloc,pads)
            VALUES (@t,@v,@subject,@admission,@session,@previous,@previous_admission,'hold_replace',@key,1,@fingerprint,
                    @old,@old_snapshot,@new,@new_snapshot,@old_ttl,@candidate,tstzrange(@start,@end,'[)'),
                    @resources,@old_req,@new_req,@old_alloc,@new_alloc,@pads)
            RETURNING command_xid::text
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("session",Session);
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
        return await q.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Native full witness XID not set.");
    }

    private static async Task RootReleaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            UPDATE migo_booking.booking SET state='expired'
             WHERE (tenant_id,id,current_snapshot_id,state)=(@t,@old,@snapshot,'held')
               AND expires_at<=clock_timestamp()
            """,c,tx);
        q.Parameters.AddWithValue("t",Tenant);
        q.Parameters.AddWithValue("old",Old.Booking);
        q.Parameters.AddWithValue("snapshot",Old.Snapshot);
        Need(await q.ExecuteNonQueryAsync(ct)==1,"Expected actual old root UPDATE.");
    }

    private static async Task ReleaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await RootReleaseAsync(c,tx,ct);
        await using var q=new NpgsqlCommand("""
            UPDATE migo_booking.allocation SET state='released'
             WHERE (tenant_id,booking_id,snapshot_id,state)=(@t,@old,@snapshot,'held') AND id=ANY(@ids)
            """,c,tx);
        q.Parameters.AddWithValue("t",Tenant);
        q.Parameters.AddWithValue("old",Old.Booking);
        q.Parameters.AddWithValue("snapshot",Old.Snapshot);
        q.Parameters.AddWithValue("ids",Old.Alloc);
        Need(await q.ExecuteNonQueryAsync(ct)==2,"Expected exactly two actual old allocation UPDATEs.");
    }

    private static async Task RootInsertAsync(NpgsqlConnection c,NpgsqlTransaction tx,DateTimeOffset expiry,
        Guid venue,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_booking.booking
                (tenant_id,id,current_snapshot_id,state,expires_at,holder_account_id,holder_admission_id,holder_venue_id)
            VALUES (@t,@new,@new_snapshot,'held',@candidate,@subject,@admission,@venue_override)
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("candidate",expiry);
        q.Parameters.AddWithValue("venue_override",venue);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task CreateAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,Pair pair,LedgerHolder holder,
        DateTimeOffset ttl,CancellationToken ct,TimeSpan offset=default)
    {
        var header=pair.Header(tenant,offset);
        await PostgresLedgerInsert.InsertEnrolledHoldHeaderAsync(c,tx,header,ttl,holder,ct);
        for(var i=0;i<2;i++)
            await PostgresLedgerInsert.InsertAllocationAsync(c,tx,header,
                new(Resources[i],pair.Reqs[i],pair.Alloc[i],Pads[2*i],Pads[2*i+1]),i==1,ct,true);
    }

    private static async Task<string> CompleteAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        DateTimeOffset oldTtl,DateTimeOffset candidate,CancellationToken ct)
    {
        var xid=await ArmAsync(c,tx,oldTtl,candidate,ct);
        await ReleaseAsync(c,tx,ct);
        await CreateAsync(c,tx,Tenant,New,new(Subject,Admission),candidate,ct);
        await ReceiptAsync(c,tx,New,Key,IntentDigest,ct);
        return xid;
    }

    private static async Task ReceiptAsync(NpgsqlConnection c,NpgsqlTransaction tx,Pair pair,
        byte[] key,byte[] fingerprint,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_hold_history.receipt
             (tenant_id,subject_id,operation,key_digest,venue_id,admission_id,intent_version,intent_digest,booking_id,snapshot_id,outcome)
            VALUES (@t,@subject,'hold_replace',@key,@v,@admission,1,@fingerprint,@booking,@snapshot,'replacement_held')
            """,c,tx);
        q.Parameters.AddWithValue("t",Tenant);
        q.Parameters.AddWithValue("v",Venue);
        q.Parameters.AddWithValue("subject",Subject);
        q.Parameters.AddWithValue("admission",Admission);
        q.Parameters.AddWithValue("key",key);
        q.Parameters.AddWithValue("fingerprint",fingerprint);
        q.Parameters.AddWithValue("booking",pair.Booking);
        q.Parameters.AddWithValue("snapshot",pair.Snapshot);
        Need(await q.ExecuteNonQueryAsync(ct)==1,"Expected one exact synthetic historical receipt.");
    }

    private static async Task PendingAsync(NpgsqlConnection c,NpgsqlTransaction tx,string xid,int count,bool full,
        DateTimeOffset candidate,CancellationToken ct)
    {
        // На том же lease, только read as bootstrap; scoped NOLOGIN guard отдельно выполняется базой.
        await ControlAsync(c,tx,"RESET ROLE",ct);
        await using var q=new NpgsqlCommand("""
            SELECT pg_current_xact_id_if_assigned()::text=@xid
               AND (SELECT count(*)=1 FROM migo_c3b2c1_guard.witness WHERE command_xid::text=@xid AND candidate_ttl=@candidate)
               AND (SELECT count(*)=@count AND bool_and(command_xid::text=@xid) FROM migo_c3b2c1_guard.stamp)
               AND migo_c3b2c1_guard.closed_graph(pg_current_xact_id_if_assigned())=@full
               AND (SELECT count(*)=CASE WHEN @full THEN 1 ELSE 0 END FROM migo_hold_history.receipt WHERE key_digest=@key)
               AND @candidate>clock_timestamp()
            """,c,tx);
        q.Parameters.AddWithValue("xid",xid);
        q.Parameters.AddWithValue("count",count);
        q.Parameters.AddWithValue("full",full);
        q.Parameters.AddWithValue("key",Key);
        q.Parameters.AddWithValue("candidate",candidate);
        Need(await q.ExecuteScalarAsync(ct)is true,"Pending exact graph, native stamps, XID или живой TTL не подтверждены.");
    }

    private static async Task<DateTimeOffset> ClockAsync(NpgsqlConnection c,NpgsqlTransaction? tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT clock_timestamp()",c,tx);
        return new((DateTime)(await q.ExecuteScalarAsync(ct))!);
    }

    private static async Task<DateTimeOffset> OldExpiryAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT expires_at FROM migo_booking.booking
            WHERE (tenant_id,id,current_snapshot_id,state)=(@t,@old,@snapshot,'held')
            """,c);
        q.Parameters.AddWithValue("t",Tenant);
        q.Parameters.AddWithValue("old",Old.Booking);
        q.Parameters.AddWithValue("snapshot",Old.Snapshot);
        var ttl=await q.ExecuteScalarAsync(ct) is DateTime time?new DateTimeOffset(time):
            throw new ProofFailure("Нет исходного complete held root для отрицательных случаев.");
        while(await ClockAsync(c,null,ct)<ttl)
            await Task.Delay(10,ct);
        return ttl;
    }

    private static async Task CleanupReadsAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        // SET ROLE используется только fixture bootstrap: у cleanup NOLOGIN, нет membership или
        // разрешения на ручной вызов из продукта. Подтверждаем не просто форму policy в каталоге.
        await ControlAsync(c,tx,"SET LOCAL ROLE migo_c3b2c1_cleanup",ct);
        await using var q=new NpgsqlCommand("""
            SELECT current_user='migo_c3b2c1_cleanup' AND session_user='migo_bootstrap'
               AND row_security_active('migo_hold_history.receipt'::regclass)
               AND row_security_active('migo_booking.allocation'::regclass)
               AND (SELECT count(*)=1 FROM migo_hold_history.receipt)
               AND EXISTS(SELECT FROM migo_hold_history.receipt WHERE (tenant_id,subject_id,venue_id,admission_id,key_digest,booking_id,snapshot_id)
                    =(@t,@subject,@v,@admission,@key,@new,@new_snapshot))
               AND NOT EXISTS(SELECT FROM migo_hold_history.receipt WHERE key_digest=@prior_key)
               AND NOT EXISTS(SELECT FROM migo_booking.booking WHERE tenant_id=@other OR id=@prior_booking)
               AND (SELECT count(*)=4 FROM migo_booking.snapshot_requirement)
               AND (SELECT count(*)=4 FROM migo_booking.allocation)
            """,c,tx);
        Common(q);
        q.Parameters.AddWithValue("prior_key",PriorKey);
        q.Parameters.AddWithValue("prior_booking",Prior.Booking);
        q.Parameters.AddWithValue("other",OtherTenant);
        Need(await q.ExecuteScalarAsync(ct)is true,"Cleanup читает только exact candidate и child scope; prior A и B скрыты.");
        await ControlAsync(c,tx,"RESET ROLE",ct);
    }

    private static async Task<string> ImageAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using(var q=new NpgsqlCommand("""
            SELECT (SELECT count(*)=1 FROM migo_hold_history.receipt)
               AND EXISTS(SELECT FROM migo_hold_history.receipt WHERE (tenant_id,subject_id,venue_id,admission_id,key_digest,booking_id,snapshot_id)
                    =(@t,@subject,@v,@admission,@prior_key,@prior_booking,@prior_snapshot))
               AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.witness)
               AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.stamp)
            """,c))
        {
            Common(q);
            q.Parameters.AddWithValue("prior_key",PriorKey);
            q.Parameters.AddWithValue("prior_booking",Prior.Booking);
            q.Parameters.AddWithValue("prior_snapshot",Prior.Snapshot);
            Need(await q.ExecuteScalarAsync(ct)is true,"Observer видит только ранее сохранённую unrelated history, без candidate/witness.");
        }
        await using var receipts=new NpgsqlCommand("""
            SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,subject_id,key_digest)::text FROM migo_hold_history.receipt r
            """,c);
        var history=await receipts.ExecuteScalarAsync(ct) as string??throw new ProofFailure("Нет независимой history image.");
        return await EnrolledHoldAvailabilityProof.ImageAsync(c,ct)+"|"+history;
    }

    private static async Task UnchangedAsync(NpgsqlConnection c,string baseline,CancellationToken ct)
    {
        Need(await ImageAsync(c,ct)==baseline,"Independent book/snapshot/requirements/allocations/receipts differ from seed.");
    }

    private static async Task RejectedAsync(Func<Task> act,string state,string constraint)
    {
        try { await act(); }
        catch(PostgresException error) when(error.SqlState==state&&error.ConstraintName==constraint) { return; }
        throw new ProofFailure("Named native guard rejection did not occur.");
    }

    private static async Task ControlAsync(NpgsqlConnection c,NpgsqlTransaction tx,string sql,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand(sql,c,tx);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static void Common(NpgsqlCommand q)
    {
        q.Parameters.AddWithValue("t",Tenant);
        q.Parameters.AddWithValue("v",Venue);
        q.Parameters.AddWithValue("subject",Subject);
        q.Parameters.AddWithValue("admission",Admission);
        q.Parameters.AddWithValue("key",Key);
        q.Parameters.AddWithValue("fingerprint",IntentDigest);
        q.Parameters.AddWithValue("new",New.Booking);
        q.Parameters.AddWithValue("new_snapshot",New.Snapshot);
    }

    private static Guid Id(int group,int n)=>Guid.Parse($"{group}0000000-0000-0000-0000-{n:D12}");
    private static void Need(bool condition,string reason)
    {
        if(!condition)throw new ProofFailure(reason);
    }
}

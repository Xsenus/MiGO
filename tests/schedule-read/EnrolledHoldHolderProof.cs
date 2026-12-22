using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Stand;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal static class EnrolledHoldHolderProof
{
    private static readonly Guid A=Id(1,1),B=Id(1,2),Venue1=Id(2,1),Venue2=Id(2,2),
        Account=Id(3,6),OriginalAdmission=Id(7,6),Readmitted=Id(7,70),ForeignAccount=Id(3,71),ForeignAdmission=Id(7,71),
        ASession=Id(5,6),BSession=Id(5,16),FreshASession=Id(5,70),Court1=Id(3,1),Court2=Id(3,2),Coach=Id(3,3);
    private static readonly DateTimeOffset Day=new(2045,1,28,0,0,0,TimeSpan.Zero);

    internal static async Task<int> RunAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null || !Console.IsInputRedirected) return 2;
        string[] passwords=new string[5];
        for(var i=0;i<passwords.Length;i++)
        {
            var value=await Console.In.ReadLineAsync();
            if(!StandSocket.IsPassword(value)) return 2;
            passwords[i]=value!;
        }
        var stage="scope/PID";
        try
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct=limit.Token;
            await using var resolver=PersistentBookingMoveProof.Source(socket,"migo_probe_resolver",passwords[0]);
            await using var aSource=PersistentBookingMoveProof.Source(socket,"migo_d6b2_holder_a",passwords[1],proveNoReset:true);
            await using var bSource=PersistentBookingMoveProof.Source(socket,"migo_d6b2_holder_b",passwords[2],proveNoReset:true);
            await using var revokeSource=PersistentBookingMoveProof.Source(socket,"migo_d2_revoker_a",passwords[3]);
            await using var admin=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",passwords[4],maxPool:2);
            await using var observer=await admin.OpenConnectionAsync(ct);
            await using var setup=await admin.OpenConnectionAsync(ct);
            await using var revoke=await revokeSource.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(setup,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(revoke,socket.Run,"migo_d2_revoker_a",ct);
            var aPid=await CleanAsync(aSource,socket.Run,"migo_d6b2_holder_a",ct);
            var bPid=await CleanAsync(bSource,socket.Run,"migo_d6b2_holder_b",ct);
            Require(new[]{aPid,bPid,revoke.ProcessID,observer.ProcessID,setup.ProcessID}.Distinct().Count()==5,
                "Должно быть пять независимых PG backend.");
            var enroller=new StandHoldEnrollment(resolver,aSource);
            var other=new StandHoldEnrollment(resolver,bSource);
            var a=Context(A,ASession);
            var b=Context(B,BSession);
            var original=At(1,9,Venue1,Court1);
            var a2=At(2,11,Venue2,Court2);

            stage="explicit permit, derived binding and exact scope";
            await GrantD4ForA2Async(setup,ct);
            Require(await enroller.CreateAsync(a,original,ct)==EnrollmentStatus.NoAccess
                    && await enroller.CreateAsync(a,a2,ct)==EnrollmentStatus.NoAccess
                    && await ImageAsync(observer,A,original.Booking,ct)==Absent && await ImageAsync(observer,A,a2.Booking,ct)==Absent,
                "Действующее D2 View/Move или выданное D4 Confirm A2 не должны неявно создавать Hold.");
            await GrantEnrollAsync(setup,A,OriginalAdmission,Venue1,ct);
            await GrantEnrollAsync(setup,B,OriginalAdmission,Venue1,ct);
            Require(await enroller.CreateAsync(a,original,ct)==EnrollmentStatus.Created
                    && await other.CreateAsync(b,original,ct)==EnrollmentStatus.Created,
                "Новая enrolled пара не появилась под двумя явными tenant-bound permits.");
            var aImage=await ImageAsync(observer,A,original.Booking,ct);
            var bImage=await ImageAsync(observer,B,original.Booking,ct);
            Require(HolderIs(aImage,original,OriginalAdmission) && HolderIs(bImage,original,OriginalAdmission) &&
                    await enroller.CheckCurrentHolderAsync(a,Target(original),ct)==EnrollmentStatus.CurrentHolder &&
                    await other.CheckCurrentHolderAsync(b,Target(original),ct)==EnrollmentStatus.CurrentHolder,
                "Обе пары должны хранить исходное admission своего tenant, даже с одинаковыми локальными IDs.");
            Require(await enroller.CheckCurrentHolderAsync(a,Target(original) with {Snapshot=Id(5,94)},ct)==EnrollmentStatus.NotCurrentHolder
                    && await enroller.CheckCurrentHolderAsync(a with {RegisteredPublicId="fixture-b"},Target(original),ct)==EnrollmentStatus.NoAccess
                    && await enroller.CheckCurrentHolderAsync(b,Target(original),ct)==EnrollmentStatus.NoAccess,
                "Неверный snapshot/зарегистрированный route/tenant login не должны совпасть.");
            await GrantEnrollAsync(setup,A,OriginalAdmission,Venue2,ct);
            Require(await enroller.CheckCurrentHolderAsync(a,Target(original) with {Venue=Venue2},ct)==EnrollmentStatus.NotCurrentHolder,
                "Даже отдельное A2 enrollment permission не совпадает с исходным A1 snapshot.");
            Require(await enroller.CreateAsync(a,a2,ct)==EnrollmentStatus.Created &&
                    HolderIs(await ImageAsync(observer,A,a2.Booking,ct),a2,OriginalAdmission),
                "После явно отдельного допуска A2 действительно доступна.");

            stage="legacy and raw DB invariants";
            var legacy=At(3,12,Venue1,Court1);
            await SeedLegacyAsync(setup,legacy,ct);
            var old=await ImageAsync(observer,A,legacy.Booking,ct);
            Require(old is {State:"held",Account:null,Admission:null,HolderVenue:null,Allocations:2}
                    && await enroller.CheckCurrentHolderAsync(a,Target(legacy),ct)==EnrollmentStatus.NotCurrentHolder
                    && await enroller.CreateAsync(a,legacy,ct)==EnrollmentStatus.Conflict &&
                    await ImageAsync(observer,A,legacy.Booking,ct)==old,
                "Авторизованный Create не должен превращать существующий legacy hold в enrolled.");
            await RawRejectedAsync(setup,A,legacy,"d6b2_immutable_holder","23514","""
                UPDATE migo_booking.booking SET holder_account_id=@subject,holder_admission_id=@admission,holder_venue_id=@venue
                WHERE tenant_id=@tenant AND id=@booking
                """,ct);
            await RawRejectedAsync(setup,A,original,"d6b2_immutable_holder","23514","""
                UPDATE migo_booking.booking SET holder_account_id=NULL,holder_admission_id=NULL,holder_venue_id=NULL
                WHERE tenant_id=@tenant AND id=@booking
                """,ct);
            await RawRejectedAsync(setup,A,original,"d6b2_enrolled_promotion_closed","23514","""
                UPDATE migo_booking.booking SET state='confirmed' WHERE tenant_id=@tenant AND id=@booking
                """,ct);
            await ForeignAdmissionAsync(setup,ct);
            await InsertRejectedAsync(setup,At(4,14,Venue1,Court1),ForeignAccount,ForeignAdmission,Venue1,
                "d6b2_holder_admission",ct);
            await InsertRejectedAsync(setup,At(5,15,Venue1,Court1),Account,OriginalAdmission,Venue2,
                "d6b2_holder_exact_snapshot",ct);
            Require(await ImageAsync(observer,A,original.Booking,ct)==aImage && await ImageAsync(observer,A,legacy.Booking,ct)==old,
                "Raw отказ оставил изменение исходного holder или legacy истории.");
            Console.WriteLine("Booking holder D6B2: two tenant actors with identical local IDs and exact D1 admission; " +
                "separate Hold enrollment, A1/A2 binding, no legacy upgrade, exact FK and closed older promotion.");

            stage="actual server session expiry after pending complete pair";
            var pendingAttempt=At(7,18,Venue1,Court1);
            var shortSession=Id(5,72);
            var shortUntil=await IssueShortSessionAsync(setup,shortSession,ct);
            var sawPending=false;
            var late=await enroller.CreateAsync(Context(A,shortSession),pendingAttempt,ct,afterWrites:async (attempt,token)=>
            {
                Require(!sawPending && attempt.BackendPid==aPid && attempt.Xid.Length>0 &&
                        await CountsAsync(observer,A,pendingAttempt.Booking,token)==new PendingCounts(0,0,0,0),
                    "Pending root/snapshot + pair должны быть в одном XID и невидимы другому PG backend.");
                sawPending=true;
                await using var clock=new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()>=@until",observer);
                clock.Parameters.AddWithValue("until",shortUntil);
                Require(await clock.ExecuteScalarAsync(token)is false,"Сессия должна ещё действовать после всех pending DML.");
                while(await clock.ExecuteScalarAsync(token)is not true)
                    await Task.Delay(12,token); // Только частота опроса реального времени БД.
            });
            Require(sawPending && late==EnrollmentStatus.FinalAccessDenied &&
                await CountsAsync(observer,A,pendingAttempt.Booking,ct)==new PendingCounts(0,0,0,0) &&
                await CleanAsync(aSource,socket.Run,"migo_d6b2_holder_a",ct)==aPid,
                "Actual D1 expiry до COMMIT должен целиком откатить временный Hold и очистить прежний backend.");
            Console.WriteLine("Booking holder D6B2: actual still-valid D1 session after pending root/snapshot/pair in one PostgreSQL PID/XID; expiry before final check rolls back all four writes.");

            stage="revocation under existing gate and re-admission";
            var expires=At(90,21,Venue1,Court1);
            Require(await enroller.CreateAsync(a,expires,ct,TimeSpan.FromMilliseconds(1600))==EnrollmentStatus.Created,
                "Нет короткого hold для отдельной проверки expiry несмотря на revoke.");
            var filedExpiry=await ImageAsync(observer,A,expires.Booking,ct);
            Require(HolderIs(filedExpiry,expires,OriginalAdmission) && filedExpiry.Deadline is not null,
                "Короткая фикстура должна хранить исходного держателя и deadline.");
            var candidate=At(6,17,Venue1,Court1);
            await using(var revoking=await revoke.BeginTransactionAsync(ct))
            {
                await BindControlAsync(revoke,revoking,A,ct);
                await using(var q=new NpgsqlCommand("SELECT migo_d2_control.revoke_current('admission',@subject,@admission)",revoke,revoking))
                {
                    q.Parameters.AddWithValue("subject",Account);
                    q.Parameters.AddWithValue("admission",OriginalAdmission);
                    Require(await q.ExecuteScalarAsync(ct)is true,"Кооперативный отзыв не захватил реальное D1 admission.");
                }
                var stale=enroller.CreateAsync(a,candidate,ct);
                await WaitAsync(observer,aPid,revoke.ProcessID,stale,ct);
                Require(await ImageAsync(observer,A,candidate.Booking,ct)==Absent,"Незакоммиченный отзыв не разрешает ранний Hold.");
                await revoking.CommitAsync(ct);
                Require(await stale==EnrollmentStatus.NoAccess,"После COMMIT отзыва D1 первоначальная авторизация должна отказать.");
            }
            Require(await enroller.CheckCurrentHolderAsync(a,Target(original),ct)==EnrollmentStatus.NoAccess &&
                    await enroller.CreateAsync(a,candidate,ct)==EnrollmentStatus.NoAccess &&
                    await ImageAsync(observer,A,candidate.Booking,ct)==Absent && await ImageAsync(observer,A,original.Booking,ct)==aImage,
                "Отозванная инкарнация не может получить или изменить старое holder состояние.");
            var rawRevoked=At(8,20,Venue1,Court1);
            await RawRevokedDeniedAsync(aSource,rawRevoked,ct);
            Require(await CountsAsync(observer,A,rawRevoked.Booking,ct)==new PendingCounts(0,0,0,0),
                "Даже точный raw INSERT с историческим permit не должен записать отозванного держателя.");
            Console.WriteLine("Booking holder D6B2: actual scoped actor sees historical permit and committed D1 revoke; exact raw INSERT denied by current-admission RLS (not raw session authentication).");
            var fresh=Context(A,FreshASession);
            await ReadmitAsync(setup,ct);
            Require(await enroller.CreateAsync(fresh,candidate,ct)==EnrollmentStatus.NoAccess &&
                    await enroller.CheckCurrentHolderAsync(fresh,Target(original),ct)==EnrollmentStatus.NoAccess,
                "Новая D1/D2 инкарнация не должна унаследовать старый Hold enrollment permit.");
            await GrantEnrollAsync(setup,A,Readmitted,Venue1,ct);
            Require(await enroller.CreateAsync(fresh,candidate,ct)==EnrollmentStatus.Created &&
                    await enroller.CheckCurrentHolderAsync(fresh,Target(candidate),ct)==EnrollmentStatus.CurrentHolder &&
                    await enroller.CheckCurrentHolderAsync(fresh,Target(original),ct)==EnrollmentStatus.NotCurrentHolder &&
                    await enroller.CheckCurrentHolderAsync(a,Target(candidate),ct)==EnrollmentStatus.NoAccess &&
                    HolderIs(await ImageAsync(observer,A,candidate.Booking,ct),candidate,Readmitted) &&
                    await ImageAsync(observer,A,original.Booking,ct)==aImage &&
                    await ImageAsync(observer,B,original.Booking,ct)==bImage &&
                    await other.CheckCurrentHolderAsync(b,Target(original),ct)==EnrollmentStatus.CurrentHolder,
                "Новый stamp должен совпадать только с новой записью и не переписывать историческое admission.");
            await PastAsync(observer,filedExpiry.Deadline!.Value,ct);
            Require(await ImageAsync(observer,A,expires.Booking,ct)==filedExpiry,
                "Само истечение по часам и отзыв не меняют хранимые holder/allocate записи.");
            Require(await CleanAsync(aSource,socket.Run,"migo_d6b2_holder_a",ct)==aPid &&
                    await CleanAsync(bSource,socket.Run,"migo_d6b2_holder_b",ct)==bPid,
                "Lease после отказов не очищен либо не тот же backend.");
            Console.WriteLine("Booking holder D6B2: native D2 revoke-first wait; old session and fresh admission cannot reuse historical holder. " +
                "New explicit permit stores new D1 admission; old and B unchanged. Raw LOCAL scopes clear on same PID.");
            return 0;
        }
        catch(Exception ex) when(ex is NpgsqlException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            var why=ex switch {PostgresException pg=>$"SQLSTATE {pg.SqlState}",ProofFailure f=>f.Message,_=>ex.GetType().Name};
            Console.Error.WriteLine($"Booking holder D6B2 runtime: {stage}: {why}");
            return 1;
        }
    }

    private static async Task<DateTimeOffset> IssueShortSessionAsync(NpgsqlConnection c,Guid session,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerAsync(c,tx,A,ct);
        await using var q=new NpgsqlCommand("""
            WITH n AS MATERIALIZED(SELECT pg_catalog.clock_timestamp() AS observed)
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            SELECT @tenant,@subject,@admission,@session,n.observed,n.observed+interval '2 seconds' FROM n
            RETURNING expires_at
            """,c,tx);
        HolderParameters(q,A,OriginalAdmission,Venue1);
        q.Parameters.AddWithValue("session",session);
        DateTimeOffset until;
        await using(var rows=await q.ExecuteReaderAsync(ct))
        {
            Require(await rows.ReadAsync(ct),"Не получен настоящий срок D1 из PG.");
            until=rows.GetFieldValue<DateTimeOffset>(0);
        }
        await tx.CommitAsync(ct);
        return until;
    }

    private static async Task RawRevokedDeniedAsync(NpgsqlDataSource source,EnrollmentCommand wanted,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await BindControlAsync(c,tx,A,ct);
        await using(var scope=new NpgsqlCommand("""
            SELECT pg_catalog.set_config('migo.session_subject_id',@subject,true),
                   pg_catalog.set_config('migo.d6b2_admission_id',@admission,true),
                   pg_catalog.set_config('migo.d6b2_venue_id',@venue,true)
            """,c,tx))
        {
            scope.Parameters.AddWithValue("subject",Account.ToString("D"));
            scope.Parameters.AddWithValue("admission",OriginalAdmission.ToString("D"));
            scope.Parameters.AddWithValue("venue",wanted.Venue.ToString("D"));
            await scope.ExecuteNonQueryAsync(ct);
        }
        await using(var gate=new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()",c,tx))
            Require(await gate.ExecuteScalarAsync(ct)is true,"Raw witness берёт тот же закрытый tenant gate.");
        await using(var facts=new NpgsqlCommand("""
            SELECT pg_catalog.row_security_active('migo_booking.booking'::regclass)
                AND EXISTS(SELECT FROM migo_d6b2_fixture.permit WHERE (tenant_id,account_id,admission_id,venue_id)=
                             (@tenant,@subject,@admission,@venue)) AND EXISTS(
                        SELECT FROM migo_session_store.membership_admission
                        WHERE (tenant_id,account_id,admission_id)=(@tenant,@subject,@admission) AND revoked_at IS NOT NULL)
            """,c,tx))
        {
            HolderParameters(facts,A,OriginalAdmission,wanted.Venue);
            Require(await facts.ExecuteScalarAsync(ct)is true,"Raw actor должен видеть прежний точный permit и факт отзыва.");
        }
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state,expires_at,holder_account_id,holder_admission_id,holder_venue_id)
            VALUES (@tenant,@booking,@snapshot,'held',pg_catalog.clock_timestamp()+interval '5 minutes',@subject,@admission,@venue)
            """,c,tx);
        HolderParameters(q,A,OriginalAdmission,wanted.Venue);
        q.Parameters.AddWithValue("booking",wanted.Booking);
        q.Parameters.AddWithValue("snapshot",wanted.Snapshot);
        try { await q.ExecuteNonQueryAsync(ct); }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.InsufficientPrivilege) { return; }
        throw new ProofFailure("Exact raw INSERT с прежним permit после отзыва не получил RLS 42501 до deferred FK.");
    }

    private sealed record PendingCounts(long Roots,long Snapshots,long Requirements,long Allocations);

    private static async Task<PendingCounts> CountsAsync(NpgsqlConnection observer,Guid tenant,Guid booking,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM migo_booking.booking WHERE (tenant_id,id)=(@tenant,@booking)),
                   (SELECT count(*) FROM migo_booking.booking_snapshot WHERE (tenant_id,booking_id)=(@tenant,@booking)),
                   (SELECT count(*) FROM migo_booking.snapshot_requirement WHERE (tenant_id,booking_id)=(@tenant,@booking)),
                   (SELECT count(*) FROM migo_booking.allocation WHERE (tenant_id,booking_id)=(@tenant,@booking))
            """,observer);
        q.Parameters.AddWithValue("tenant",tenant);
        q.Parameters.AddWithValue("booking",booking);
        await using var rows=await q.ExecuteReaderAsync(ct);
        Require(await rows.ReadAsync(ct),"Нет независимого PostgreSQL снимка четырёх эффектов.");
        return new(rows.GetInt64(0),rows.GetInt64(1),rows.GetInt64(2),rows.GetInt64(3));
    }

    private static async Task GrantD4ForA2Async(NpgsqlConnection c,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerAsync(c,tx,A,ct);
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_d4_confirm.venue_permission(tenant_id,principal_id,admission_id,venue_id,permission_id)
            VALUES (@tenant,@subject,@admission,@venue,@id)
            """,c,tx);
        HolderParameters(q,A,OriginalAdmission,Venue2);
        q.Parameters.AddWithValue("id",Guid.NewGuid());
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Отдельное D4 право должно действительно существовать.");
        await tx.CommitAsync(ct);
    }

    private static async Task GrantEnrollAsync(NpgsqlConnection c,Guid tenant,Guid admission,Guid venue,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerAsync(c,tx,tenant,ct);
        await using var q=new NpgsqlCommand("INSERT INTO migo_d6b2_fixture.permit VALUES (@tenant,@subject,@admission,@venue)",c,tx);
        HolderParameters(q,tenant,admission,venue);
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Нет отдельного разрешения fixture Hold enrollment.");
        await tx.CommitAsync(ct);
    }

    private static async Task ReadmitAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerAsync(c,tx,A,ct);
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id)
            VALUES (@tenant,@subject,@admission);
            INSERT INTO migo_session_store.verified_session (tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            VALUES (@tenant,@subject,@admission,@session,clock_timestamp(),clock_timestamp()+interval '1 hour');
            INSERT INTO migo_d2_scope.venue_admission (tenant_id,account_id,admission_id,venue_id)
            VALUES (@tenant,@subject,@admission,@venue)
            """,c,tx);
        HolderParameters(q,A,Readmitted,Venue1);
        q.Parameters.AddWithValue("session",FreshASession);
        Require(await q.ExecuteNonQueryAsync(ct)==3,"Не выдана настоящая новая D1/D2 инкарнация.");
        await tx.CommitAsync(ct);
    }

    private static async Task ForeignAdmissionAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerAsync(c,tx,B,ct);
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id)
            VALUES (@tenant,@subject,@admission)
            """,c,tx);
        q.Parameters.AddWithValue("tenant",B); q.Parameters.AddWithValue("subject",ForeignAccount);
        q.Parameters.AddWithValue("admission",ForeignAdmission);
        Require(await q.ExecuteNonQueryAsync(ct)==1,"Отрицательный FK должен ссылаться на действительно существующий чужой D1 факт.");
        await tx.CommitAsync(ct);
    }

    private static async Task InsertRejectedAsync(NpgsqlConnection c,EnrollmentCommand request,Guid account,Guid admission,
        Guid filedVenue,string fk,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerAsync(c,tx,A,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,A,[request.Court.Id,request.Coach!.Value.Id],ct);
        await using var q=new NpgsqlCommand("""
            INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state,expires_at,holder_account_id,holder_admission_id,holder_venue_id)
            VALUES (@tenant,@booking,@snapshot,'held',clock_timestamp()+interval '5 minutes',@subject,@admission,@venue);
            INSERT INTO migo_booking.booking_snapshot(tenant_id,booking_id,id,version,venue_id,game,coach_required)
            VALUES (@tenant,@booking,@snapshot,1,@actual_venue,tstzrange(@start,@end,'[)'),true)
            """,c,tx);
        HolderParameters(q,A,admission,filedVenue,account);
        q.Parameters.AddWithValue("booking",request.Booking); q.Parameters.AddWithValue("snapshot",request.Snapshot);
        q.Parameters.AddWithValue("actual_venue",request.Venue);
        q.Parameters.AddWithValue("start",request.Start); q.Parameters.AddWithValue("end",request.End);
        try
        {
            Require(await q.ExecuteNonQueryAsync(ct)==2,"Не созданы pending root/snapshot для deferred constraint.");
            await PairAsync(c,tx,A,request,ct);
            await tx.CommitAsync(ct);
        }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.ForeignKeyViolation && ex.ConstraintName==fk)
        {
            return;
        }
        throw new ProofFailure("Сохранено неверное FK holder мимо ограничений D6B2.");
    }

    private static async Task RawRejectedAsync(NpgsqlConnection c,Guid tenant,EnrollmentCommand r,string constraint,
        string state,string sql,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerAsync(c,tx,tenant,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,tenant,[r.Court.Id,r.Coach!.Value.Id],ct);
        await using var q=new NpgsqlCommand(sql,c,tx);
        HolderParameters(q,tenant,OriginalAdmission,r.Venue);
        q.Parameters.AddWithValue("booking",r.Booking);
        try { await q.ExecuteNonQueryAsync(ct); }
        catch(PostgresException ex) when(ex.SqlState==state && ex.ConstraintName==constraint) { return; }
        throw new ProofFailure("Ожидаемый DB guard immutable/backfill/promotion не сработал.");
    }

    private static async Task SeedLegacyAsync(NpgsqlConnection c,EnrollmentCommand r,CancellationToken ct)
    {
        await using var tx=await c.BeginTransactionAsync(ct);
        await OwnerAsync(c,tx,A,ct);
        await PostgresLedgerInsert.LockAsync(c,tx,A,[r.Court.Id,r.Coach!.Value.Id],ct);
        await using var q=new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()+interval '5 minutes'",c,tx);
        DateTimeOffset until;
        await using(var rows=await q.ExecuteReaderAsync(ct))
        {
            Require(await rows.ReadAsync(ct),"Нет PG clock для unbound fixture.");
            until=rows.GetFieldValue<DateTimeOffset>(0);
        }
        await PostgresLedgerInsert.InsertHoldHeaderAsync(c,tx,Header(A,r),until,ct);
        await PairAsync(c,tx,A,r,ct);
        await tx.CommitAsync(ct);
    }

    private static async Task PairAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,EnrollmentCommand r,CancellationToken ct)
    {
        await PostgresLedgerInsert.InsertAllocationAsync(c,tx,Header(tenant,r),Allocation(r.Court),false,ct,held:true);
        await PostgresLedgerInsert.InsertAllocationAsync(c,tx,Header(tenant,r),Allocation(r.Coach!.Value),true,ct,held:true);
    }

    private sealed record Image(string State,Guid? Snapshot,Guid? Account,Guid? Admission,Guid? HolderVenue,
        long Allocations,DateTimeOffset? Deadline);
    private static readonly Image Absent=new("",null,null,null,null,0,null);
    private static bool HolderIs(Image actual,EnrollmentCommand command,Guid admission)=>
        actual is { State:"held",Account:not null,Admission:not null,HolderVenue:not null,Allocations:2 } &&
        actual.Account==Account && actual.Admission==admission && actual.HolderVenue==command.Venue && actual.Snapshot==command.Snapshot;

    private static async Task<Image> ImageAsync(NpgsqlConnection c,Guid tenant,Guid booking,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT b.state,b.current_snapshot_id,b.holder_account_id,b.holder_admission_id,b.holder_venue_id,
                   (SELECT count(*) FROM migo_booking.allocation a WHERE (a.tenant_id,a.booking_id,a.snapshot_id)=
                           (b.tenant_id,b.id,b.current_snapshot_id)),b.expires_at
            FROM migo_booking.booking b WHERE (b.tenant_id,b.id)=(@tenant,@booking)
            """,c);
        q.Parameters.AddWithValue("tenant",tenant); q.Parameters.AddWithValue("booking",booking);
        await using var r=await q.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) return Absent;
        return new(r.GetString(0),r.GetGuid(1),G(2),G(3),G(4),r.GetInt64(5),
            r.IsDBNull(6)?null:r.GetFieldValue<DateTimeOffset>(6));
        Guid? G(int index)=>r.IsDBNull(index)?null:r.GetGuid(index);
    }

    private static async Task OwnerAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,CancellationToken ct)
    {
        await using(var role=new NpgsqlCommand("SET LOCAL ROLE migo_owner",c,tx))
            await role.ExecuteNonQueryAsync(ct);
        await BindControlAsync(c,tx,tenant,ct);
        await using var gate=new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()",c,tx);
        Require(await gate.ExecuteScalarAsync(ct)is true,"Fixture owner тоже соблюдает C2 tenant gate.");
    }

    private static async Task BindControlAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,CancellationToken ct)
        =>Require(await PostgresVenueAuthority.BindTenantAsync(c,tx,tenant,ct),"Нет exact scope Stand контроллера.");

    private static async Task<int> CleanAsync(NpgsqlDataSource source,string run,string role,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c,run,role,ct);
        await using var q=new NpgsqlCommand("""
            SELECT nullif(current_setting('migo.tenant_id',true),'') IS NULL
                AND nullif(current_setting('migo.session_subject_id',true),'') IS NULL
                AND nullif(current_setting('migo.d6b2_venue_id',true),'') IS NULL
                AND nullif(current_setting('migo.d6b2_admission_id',true),'') IS NULL
            """,c);
        Require(await q.ExecuteScalarAsync(ct)is true,"На writer backend остался holder LOCAL scope.");
        return c.ProcessID;
    }

    private static async Task WaitAsync(NpgsqlConnection observe,int waiting,int blocker,Task result,CancellationToken ct)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        await using var q=new NpgsqlCommand("""
            SELECT @blocking=ANY(pg_catalog.pg_blocking_pids(@waiting))
                AND EXISTS(SELECT FROM pg_catalog.pg_locks WHERE pid=@waiting AND classid=184161052 AND objsubid=2
                           AND locktype='advisory' AND NOT granted)
            """,observe);
        q.Parameters.AddWithValue("blocking",blocker); q.Parameters.AddWithValue("waiting",waiting);
        while(!result.IsCompleted)
        {
            if(await q.ExecuteScalarAsync(limit.Token)is true) return;
            await Task.Delay(10,limit.Token); // Только опрос actual pg_blocking_pids.
        }
        throw new ProofFailure("Writer не наблюдался за реальным admission revoke в PG tenant gate.");
    }

    private static async Task PastAsync(NpgsqlConnection c,DateTimeOffset until,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT clock_timestamp()>=@until",c);
        q.Parameters.AddWithValue("until",until);
        while(await q.ExecuteScalarAsync(ct)is not true) await Task.Delay(10,ct);
    }

    private static void HolderParameters(NpgsqlCommand q,Guid tenant,Guid admission,Guid venue,Guid? account=null)
    {
        q.Parameters.AddWithValue("tenant",tenant); q.Parameters.AddWithValue("subject",account??Account);
        q.Parameters.AddWithValue("admission",admission); q.Parameters.AddWithValue("venue",venue);
    }

    private static VerifiedVenueCalendarContext Context(Guid tenant,Guid session)=>
        new(tenant==A?"fixture-a":"fixture-b",new(session,new(tenant,Account)));
    private static EnrollmentCommand At(int id,int hour,Guid venue,Guid court)=>
        new(venue,Id(4,id),Id(5,id),Day.AddHours(hour),Day.AddHours(hour+1),new(court,0,0),new(Coach,0,0));
    private static HolderTarget Target(EnrollmentCommand r)=>new(r.Venue,r.Booking,r.Snapshot);
    private static LedgerInsertHeader Header(Guid tenant,EnrollmentCommand r)=>
        new(tenant,r.Venue,r.Booking,r.Snapshot,r.Start,r.End,r.Coach is not null);
    private static LedgerResourceInsert Allocation(ConfirmResource r)=>new(r.Id,Guid.NewGuid(),Guid.NewGuid(),r.Before,r.After);
    private static Guid Id(int family,int value)=>Guid.Parse($"{family}0000000-0000-0000-0000-{value:D12}");
    private static void Require(bool ok,string issue) { if(!ok) throw new ProofFailure(issue); }
}

using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

// Отрицательная проба записывающего lease на прежних ACL. Старые IDs известны только harness;
// это не вход Attempt, флаг доступности или способ разрешить release.
internal static class EnrolledAttemptBoundaryProof
{
    internal static EnrollmentCommand Demand(Guid venue, Guid court, Guid coach, DateTimeOffset start,
        int pad, TimeSpan? duration=null) => new(venue,Guid.NewGuid(),Guid.NewGuid(),start,
            start+(duration??TimeSpan.FromMinutes(20)),new(court,pad,pad),new(coach,pad,pad));

    internal static async Task RunAsync(string run,NpgsqlDataSource writer,NpgsqlConnection observer,
        VerifiedVenueCalendarContext context,Guid admission,EnrollmentCommand free,HolderTarget expired,
        EnrollmentCommand same,HolderTarget shared,EnrollmentCommand otherVenueConflict,CancellationToken ct)
    {
        var subject=context.Session.Scope;
        var before=await ImageAsync(observer,ct);
        await using var actor=await writer.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(actor,run,"migo_d6b2_holder_a",ct);
        Check(actor.ProcessID!=observer.ProcessID && expired.Venue==same.Venue && shared.Venue!=otherVenueConflict.Venue,
            "Для доказательства нужны независимый backend и разные области для A2 shared case.");
        await HeldPairAsync(expired,mustBeExpired:true);
        await HeldPairAsync(shared,mustBeExpired:false);

        // Положительный контроль: прежний writer действительно может INSERT полный новый комплект.
        // Даже валидные pending строки в этом тесте сознательно откатываются, не выдаётся новый Hold.
        await using(var tx=await actor.BeginTransactionAsync(ct))
        {
            await EnrollScopeAsync(tx,free);
            await InsertHeaderAsync(tx,free);
            await InsertAsync(tx,free,coach:false);
            await InsertAsync(tx,free,coach:true);
            await using(var forced=new NpgsqlCommand("SET CONSTRAINTS ALL IMMEDIATE",actor,tx))
                await forced.ExecuteNonQueryAsync(ct);
            Check(await ImageAsync(observer,ct)==before,"Независимому backend видны pending root/pair.");
            await tx.RollbackAsync(ct);
        }

        await using(var tx=await actor.BeginTransactionAsync(ct))
        {
            await EnrollScopeAsync(tx,same);
            // Это точные SQL переходы, не WHERE false и не отказ READ ONLY. До них тот же actor прошёл D1/D2+Hold.
            foreach(var sql in new[]{
                """
                UPDATE migo_booking.booking SET state='expired'
                WHERE (tenant_id,id,current_snapshot_id)=(@tenant,@booking,@snapshot) AND state='held'
                """,
                """
                UPDATE migo_booking.allocation SET state='released'
                WHERE (tenant_id,venue_id,booking_id,snapshot_id)=(@tenant,@venue,@booking,@snapshot) AND state='held'
                """})
            {
                await tx.SaveAsync("no_release",ct);
                await using var update=new NpgsqlCommand(sql,actor,tx);
                BindTarget(update,expired);
                try
                {
                    await update.ExecuteNonQueryAsync(ct);
                    throw new ProofFailure("Действующий D6B2 actor не должен получать UPDATE на старый root/allocations.");
                }
                catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.InsufficientPrivilege) { }
                await tx.RollbackAsync("no_release",ct);
                await tx.ReleaseAsync("no_release",ct);
            }
            await InsertHeaderAsync(tx,same);
            await ExpectGiStAsync(tx,same,coach:false);
            await tx.RollbackAsync(ct);
        }

        await using(var tx=await actor.BeginTransactionAsync(ct))
        {
            await EnrollScopeAsync(tx,otherVenueConflict);
            await InsertHeaderAsync(tx,otherVenueConflict);
            await InsertAsync(tx,otherVenueConflict,coach:false);
            await ExpectGiStAsync(tx,otherVenueConflict,coach:true);
            await tx.RollbackAsync(ct);
        }

        await HeldPairAsync(expired,mustBeExpired:true);
        await HeldPairAsync(shared,mustBeExpired:false);
        await using var clean=new NpgsqlCommand("""
            SELECT NOT EXISTS (SELECT FROM unnest(ARRAY['migo.tenant_id','migo.session_subject_id',
                'migo.d6b2_venue_id','migo.d6b2_admission_id']) k WHERE nullif(current_setting(k,true),'') IS NOT NULL)
                AND NOT EXISTS (SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory')
            """,actor);
        Check(await clean.ExecuteScalarAsync(ct)is true && await ImageAsync(observer,ct)==before,
            "После реальных отказов остались LOCAL scope, locks или изменились book/receipts.");
        Console.WriteLine("Enrolled attempt boundary D6C3A: current Confirm without Hold writes nothing; exact Hold works on the existing write lease for a full pending valid pair, rolled back. Old root/allocation UPDATE both denied (42501); the expired A1 pair blocks direct court INSERT, live A2 shared coach blocks only after the A1 court INSERT (23P01 d3_no_overlap); independent book and receipts identical. No Attempt or new authority.");

        async Task EnrollScopeAsync(NpgsqlTransaction tx,EnrollmentCommand demand)
        {
            Check(demand.Valid && demand.Coach is not null &&
                await PostgresVenueAuthority.BindAccessScopeAsync(actor,tx,subject,VenueSessionAuthority.Durable,ct),
                "Нужен валидный durable scope и полный набор.");
            await using(var venue=new NpgsqlCommand("""
                SELECT set_config('migo.d6b2_venue_id',@venue,true) IS NOT NULL
                   AND migo_c2_gate.lock_current_tenant() WHERE migo_d6b2_fixture.allowed_org(@tenant)
                """,actor,tx))
            {
                venue.Parameters.AddWithValue("tenant",subject.TenantId);
                venue.Parameters.AddWithValue("venue",demand.Venue.ToString("D"));
                Check(await venue.ExecuteScalarAsync(ct)is true,"Нет текущего tenant-bound кластера/venue lease.");
            }
            await PostgresLedgerInsert.LockAsync(actor,tx,subject.TenantId,[demand.Court.Id,demand.Coach!.Value.Id],ct);
            var scope=new BookingSelection(new(subject.TenantId,RoleScopeKind.Venue,demand.Venue),subject.AccountId);
            Check((await PostgresVenueAuthority.ObserveAsync(actor,tx,scope,context.Session.SessionId,
                VenueSessionAuthority.Durable,ct))?.Admission==admission,"Нужен актуальный D1/D2 допуск, не истечение.");
            await using var hold=new NpgsqlCommand("""
                SELECT set_config('migo.d6b2_admission_id',@admission::uuid::text,true) IS NOT NULL
                   AND current_setting('transaction_read_only')='off'
                   AND current_setting('transaction_isolation')='read committed'
                FROM migo_d6b2_fixture.permit
                WHERE (tenant_id,account_id,admission_id,venue_id)=(@tenant,@subject,@admission,@venue)
                """,actor,tx);
            PostgresVenueAuthority.AddScope(hold,scope);
            hold.Parameters.AddWithValue("subject",subject.AccountId);
            hold.Parameters.AddWithValue("admission",admission);
            Check(await hold.ExecuteScalarAsync(ct)is true,"Нужен отдельный действующий Hold permit на записи.");
        }

        async Task HeldPairAsync(HolderTarget target,bool mustBeExpired)
        {
            await using var q=new NpgsqlCommand("""
                SELECT b.state='held' AND b.holder_account_id<>@subject
                   AND (b.expires_at<=clock_timestamp())=@expired AND
                   (SELECT count(*) FROM migo_booking.allocation a
                    WHERE (a.tenant_id,a.venue_id,a.booking_id,a.snapshot_id)=(@tenant,@venue,@booking,@snapshot)
                      AND a.state='held')=2
                FROM migo_booking.booking b
                WHERE (b.tenant_id,b.holder_venue_id,b.id,b.current_snapshot_id)=(@tenant,@venue,@booking,@snapshot)
                """,observer);
            BindTarget(q,target);
            q.Parameters.AddWithValue("subject",subject.AccountId);
            q.Parameters.AddWithValue("expired",mustBeExpired);
            Check(await q.ExecuteScalarAsync(ct)is true,"Для различающей пробы нужна существующая полная чужая held пара с точным TTL.");
        }

        void BindTarget(NpgsqlCommand q,HolderTarget target)
        {
            q.Parameters.AddWithValue("tenant",subject.TenantId);
            q.Parameters.AddWithValue("venue",target.Venue);
            q.Parameters.AddWithValue("booking",target.Booking);
            q.Parameters.AddWithValue("snapshot",target.Snapshot);
        }

        async Task ExpectGiStAsync(NpgsqlTransaction tx,EnrollmentCommand demand,bool coach)
        {
            try
            {
                await InsertAsync(tx,demand,coach);
                throw new ProofFailure("Прежний direct INSERT пересёк занятость канонического ресурса.");
            }
            catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.ExclusionViolation &&
                                             pg.ConstraintName=="d3_no_overlap") { }
        }

        LedgerInsertHeader Header(EnrollmentCommand d)=>new(subject.TenantId,d.Venue,d.Booking,d.Snapshot,d.Start,d.End,true);

        async Task InsertHeaderAsync(NpgsqlTransaction tx,EnrollmentCommand demand)
        {
            await using var clock=new NpgsqlCommand("SELECT clock_timestamp()+interval '5 minutes'",actor,tx);
            var expiry=await clock.ExecuteScalarAsync(ct) is DateTime value
                ?new DateTimeOffset(value):throw new ProofFailure("Не получен синтетический PostgreSQL TTL.");
            await PostgresLedgerInsert.InsertEnrolledHoldHeaderAsync(actor,tx,Header(demand),expiry,
                new(subject.AccountId,admission),ct);
        }

        Task InsertAsync(NpgsqlTransaction tx,EnrollmentCommand demand,bool coach)
        {
            var r=coach?demand.Coach!.Value:demand.Court;
            return PostgresLedgerInsert.InsertAllocationAsync(actor,tx,Header(demand),
                new(r.Id,Guid.NewGuid(),Guid.NewGuid(),r.Before,r.After),coach,ct,held:true);
        }
    }

    private static void Check(bool condition,string why)
    {
        if(!condition) throw new ProofFailure(why);
    }
}

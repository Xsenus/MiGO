using System.Data;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;
using static MiGO.Schedule.ReadProbe.EnrolledHoldAvailabilityProof;

namespace MiGO.Schedule.ReadProbe;

// Не маршрут и не будущая пользовательская команда. Два разграниченных прочтения, ни одно не разрешает запись.
internal static class EnrolledRecheckReadProof
{
    internal static async Task RunAsync(string run,NpgsqlDataSource resolver,NpgsqlDataSource d4,NpgsqlDataSource holder,
        NpgsqlConnection observer,NpgsqlConnection owner,VerifiedVenueCalendarContext candidate,VerifiedVenueCalendarContext foreign,
        Guid expectedAdmission,HolderTarget occupied,ConfirmBookingCommand request,CancellationToken ct)
    {
        Require(await PostgresVenueAuthority.MatchesRouteAsync(resolver,candidate,ct) &&
                await PostgresVenueAuthority.MatchesRouteAsync(resolver,foreign,ct),
            "Нужны два реально зарегистрированных tenant маршрута.");
        var original=await ImageAsync(observer,ct);
        await using var c=await holder.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c,run,"migo_d6b2_holder_a",ct);
        var d5=await ObserveBusyAsync(d4,run,candidate,request,ct);
        Require(d5.Pid!=c.ProcessID && observer.ProcessID!=c.ProcessID,
            "D5 и наблюдение Hold допуска не должны быть одним backend или транзакцией.");

        await using(var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            Require(!await StandHoldEnrollment.ObservePermitReadOnlyOnLeaseAsync(c,tx,candidate.Session,request.Venue,ct),
                "Диагностика не принимает read-write lease.");
        }
        await using(var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            await ReadOnlyAsync(c,tx,ct);
            Require(!await StandHoldEnrollment.ObservePermitReadOnlyOnLeaseAsync(c,tx,candidate.Session,request.Venue,ct),
                "Current Confirm не заменяет отсутствующий Hold permit.");
        }
        // Start without the first club's binding so this exercises the Hold role's own tenant check.
        await using(var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            await ReadOnlyAsync(c,tx,ct);
            Require(await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,foreign.Session.Scope,VenueSessionAuthority.Durable,ct) &&
                    !await StandHoldEnrollment.ObservePermitReadOnlyOnLeaseAsync(c,tx,foreign.Session,request.Venue,ct),
                "Роль Hold не должна получать доступ к другому клубу.");
        }
        Console.WriteLine("Enrolled recheck D6C1: independent READ ONLY D5 returned Busy for the existing expired-but-held pair; Confirm alone is not a Hold permit, a different tenant is denied; no shared D5/Hold transaction.");

        var (shortSession,until)=await IssueDiagnosticSessionAsync(owner,candidate.Session.Scope,expectedAdmission,request.Venue,ct);
        var bounded=candidate.Session with {SessionId=shortSession};
        (int Pid,string VirtualXid) observed;
        await using(var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct))
        {
            await ReadOnlyAsync(c,tx,ct);
            Require(await StandHoldEnrollment.ObservePermitReadOnlyOnLeaseAsync(c,tx,bounded,request.Venue,ct),
                "Новый точный Hold permit и действующая сессия действительно должны наблюдаться.");
            observed=await LeaseAsync(c,tx,ct);
            await ProveRoleSeparationAsync(c,tx,FixtureReader.Hold,ct);
            await using(var q=new NpgsqlCommand("SELECT count(id) FROM migo_booking.booking WHERE id=@old",c,tx))
            {
                q.Parameters.AddWithValue("old",occupied.Booking);
                Require(await q.ExecuteScalarAsync(ct)is 0L,"Current Hold permit не раскрывает чужого держателя той же площадки.");
            }
            await WaitExpiryAsync(observer,until,ct);
            Require(!await StandHoldEnrollment.ObservePermitReadOnlyOnLeaseAsync(c,tx,bounded,request.Venue,ct) &&
                    await LeaseAsync(c,tx,ct)==observed,
                "Истечение PostgreSQL должно изменить результат без нового lease/PID/virtual transaction.");
            // ACL отказ должен происходить ещё при разрешении имени, не из-за пустой области или TTL.
            await using(var acl=new NpgsqlCommand("SELECT NOT has_schema_privilege('migo_d5_bridge','USAGE')",c,tx))
                Require(await acl.ExecuteScalarAsync(ct)is true,"У Hold роли неожиданно есть USAGE на D5 bridge.");
            await using var blocked=new NpgsqlCommand("""
                SELECT count(*) FROM migo_d5_bridge.read_occupancy(
                    @resource,tstzrange(@lo,@hi,'[)'),2,@revision,@admission,@permission,@session)
                """,c,tx);
            blocked.Parameters.AddWithValue("resource",request.Court.Id);
            blocked.Parameters.AddWithValue("lo",request.Start);
            blocked.Parameters.AddWithValue("hi",request.End);
            blocked.Parameters.AddWithValue("revision",d5.Revision);
            blocked.Parameters.AddWithValue("admission",expectedAdmission);
            // Не переносим D4 stamp/permission на другой lease. Scalar вызов должен закрыться ещё по ACL схемы.
            blocked.Parameters.AddWithValue("permission",Guid.Empty);
            blocked.Parameters.AddWithValue("session",candidate.Session.SessionId);
            try
            {
                await blocked.ExecuteScalarAsync(ct);
                throw new ProofFailure("Hold login не должен иметь SELECT/EXECUTE на существующий D5 bridge.");
            }
            catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.InsufficientPrivilege&&
                pg.MessageText.Contains("permission denied for schema migo_d5_bridge",StringComparison.Ordinal)) { }
            await tx.RollbackAsync(ct);
        }
        Require(observed.Pid==c.ProcessID && await ScopeIsCleanAsync(c,ct) &&
                await ImageAsync(observer,ct)==original &&
                (await ObserveBusyAsync(d4,run,candidate,request,ct)).Revision==d5.Revision,
            "Read диагностик не должен менять старую пару, receipt, D5 revision или оставлять LOCAL.");
        Console.WriteLine("Enrolled recheck D6C1: explicit Hold permit was current then denied by database session expiry on the same READ ONLY PID/virtual transaction; old hold is not disclosed, D5 bridge schema access on Hold role denied, business image and ordinary D5 Busy unchanged. No action enabled.");
        Console.WriteLine("Enrolled recheck D6C2: fixed existing roles cannot compose a shared authority: live D5/Confirm scope cannot query Hold permit, live Hold scope cannot query the D5 publication; both real SET LOCAL ROLE attempts are denied and leave the same authenticated READ ONLY virtual transactions. No grant or write path added.");
    }

    internal static async Task<(int Pid,long Revision)> ObserveBusyAsync(NpgsqlDataSource d4,string run,
        VerifiedVenueCalendarContext context,ConfirmBookingCommand request,CancellationToken ct)
    {
        await using var c=await d4.OpenConnectionAsync(ct);
        await PersistentBookingMoveProof.IdentityAsync(c,run,"migo_d4_writer",ct);
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await ReadOnlyAsync(c,tx,ct);
        var subject=context.Session.Scope;
        var scope=new BookingSelection(new(subject.TenantId,RoleScopeKind.Venue,request.Venue),subject.AccountId);
        Require(await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,subject,VenueSessionAuthority.Durable,ct),
            "Не привязана D5 область.");
        await using(var q=new NpgsqlCommand("""
            SELECT set_config('migo.d4_venue_id',@venue,true) IS NOT NULL AND migo_c2_gate.lock_current_tenant()
            """,c,tx))
        {
            q.Parameters.AddWithValue("venue",request.Venue.ToString("D"));
            Require(await q.ExecuteScalarAsync(ct)is true,"Нет D5 tenant gate.");
        }
        var stamp=await PostgresVenueAuthority.ObserveConfirmAsync(c,tx,scope,context.Session.SessionId,ct)
            ??throw new ProofFailure("Нужна реально действующая отдельная scoped D4 authority.");
        await PostgresLedgerInsert.LockAsync(c,tx,subject.TenantId,
            request.Coach is { } coach?[request.Court.Id,coach.Id]:[request.Court.Id],ct);
        var availability=new PostgresEffectiveAvailability(c,tx);
        var got=await availability.EvaluateAsync(subject.TenantId,request,stamp,context.Session.SessionId,ct);
        // EvaluateAsync returns only the occupied decision; revision is checked separately in the same lease.
        Require(got.Decision==AvailabilityDecision.Occupied && (await LeaseAsync(c,tx,ct)).Pid==c.ProcessID,
            "Обычное D5 read-only наблюдение должно вернуть Busy, а не менять hold.");
        var policy=await availability.LoadAsync(subject.TenantId,request.Venue,request.Court.Id,ct)
            ??throw new ProofFailure("Нужна фактическая текущая публикация D5.");
        await ProveRoleSeparationAsync(c,tx,FixtureReader.Confirm,ct);
        return (c.ProcessID,policy.Revision);
    }

    private enum FixtureReader { Confirm, Hold }

    private static async Task ProveRoleSeparationAsync(NpgsqlConnection c,NpgsqlTransaction tx,FixtureReader actor,
        CancellationToken ct)
    {
        // Здесь не подставляются клиентские параметры: две фиксированные попытки на уже работающих synthetic ролях.
        var (self,other,crossRead,changeRole)=actor switch
        {
            FixtureReader.Confirm=>("migo_d4_writer","migo_d6b2_holder_a",
                "SELECT count(tenant_id) FROM migo_d6b2_fixture.permit","SET LOCAL ROLE migo_d6b2_holder_a"),
            FixtureReader.Hold=>("migo_d6b2_holder_a","migo_d4_writer",
                "SELECT count(revision) FROM migo_d5_availability.publication","SET LOCAL ROLE migo_d4_writer"),
            _=>throw new InvalidOperationException("Неизвестная fixture роль.")
        };
        var before=await LeaseAsync(c,tx,ct);
        foreach(var deniedSql in new[]{crossRead,changeRole})
        {
            await tx.SaveAsync("d6c2_expected_denial",ct);
            await using var q=new NpgsqlCommand(deniedSql,c,tx);
            try
            {
                await q.ExecuteNonQueryAsync(ct);
                throw new ProofFailure("Доступ на другом actor path неожиданно разрешён.");
            }
            catch(PostgresException pg) when(pg.SqlState==PostgresErrorCodes.InsufficientPrivilege) { }
            await tx.RollbackAsync("d6c2_expected_denial",ct);
            await tx.ReleaseAsync("d6c2_expected_denial",ct);
            await using var identity=new NpgsqlCommand("""
                SELECT session_user::text=@self AND current_user::text=@self AND NOT pg_has_role(@peer,'SET')
                """,c,tx);
            identity.Parameters.AddWithValue("self",self);
            identity.Parameters.AddWithValue("peer",other);
            Require(await identity.ExecuteScalarAsync(ct)is true && await LeaseAsync(c,tx,ct)==before,
                "Отказ не должен менять authenticated identity, область либо virtual transaction.");
        }
    }

    private static async Task<(Guid Session,DateTimeOffset Until)> IssueDiagnosticSessionAsync(NpgsqlConnection owner,
        StandAccountScope scope,Guid admission,Guid venue,CancellationToken ct)
    {
        await using var tx=await owner.BeginTransactionAsync(ct);
        await OwnerGateAsync(owner,tx,scope.TenantId,ct);
        var session=Guid.NewGuid();
        await using(var permit=new NpgsqlCommand("""
            INSERT INTO migo_d6b2_fixture.permit(tenant_id,account_id,admission_id,venue_id)
            VALUES (@tenant,@account,@admission,@venue)
            """,owner,tx))
        {
            Bind(permit);
            permit.Parameters.AddWithValue("venue",venue);
            Require(await permit.ExecuteNonQueryAsync(ct)==1,"Нет отдельной fixture записи Hold permit.");
        }
        await using var q=new NpgsqlCommand("""
            WITH n AS MATERIALIZED(SELECT pg_catalog.clock_timestamp() AS now)
            INSERT INTO migo_session_store.verified_session(tenant_id,account_id,admission_id,session_id,starts_at,expires_at)
            SELECT @tenant,@account,@admission,@session,n.now,n.now+interval '2 seconds' FROM n
            RETURNING expires_at
            """,owner,tx);
        Bind(q);
        q.Parameters.AddWithValue("session",session);
        if(await q.ExecuteScalarAsync(ct) is not DateTime until)
            throw new ProofFailure("Нет реальной короткоживущей D1 сессии после отдельного Hold permit.");
        await tx.CommitAsync(ct);
        return (session,new(until));

        void Bind(NpgsqlCommand cmd)
        {
            cmd.Parameters.AddWithValue("tenant",scope.TenantId);
            cmd.Parameters.AddWithValue("account",scope.AccountId);
            cmd.Parameters.AddWithValue("admission",admission);
        }
    }

    private static async Task ReadOnlyAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms';",c,tx);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task<(int Pid,string VirtualXid)> LeaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT pg_backend_pid(),virtualtransaction FROM pg_locks
            WHERE pid=pg_backend_pid() AND locktype='virtualxid' AND granted
              AND current_setting('transaction_read_only')='on' AND pg_current_xact_id_if_assigned() IS NULL
            """,c,tx);
        await using var r=await q.ExecuteReaderAsync(ct);
        Require(await r.ReadAsync(ct),"Нет доказанного PostgreSQL read-only virtual lease.");
        var result=(r.GetInt32(0),r.GetString(1));
        Require(!await r.ReadAsync(ct),"Неоднозначный virtual XID.");
        return result;
    }

    private static async Task<bool> ScopeIsCleanAsync(NpgsqlConnection c,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT FROM unnest(ARRAY['migo.tenant_id','migo.session_subject_id',
                       'migo.d6b2_venue_id','migo.d6b2_admission_id']) k WHERE nullif(current_setting(k,true),'') IS NOT NULL)
               AND NOT EXISTS(SELECT FROM pg_locks WHERE pid=pg_backend_pid() AND locktype='advisory' AND classid=184161052)
            """,c);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    private static void Require(bool condition,string message)
    {
        if(!condition) throw new ProofFailure(message);
    }
}

using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

// Команда только одноразового Stand. Нет транспорта, DI, auth из request или допуска к продуктовой записи.
internal readonly record struct EnrollmentCommand(Guid Venue,Guid Booking,Guid Snapshot,DateTimeOffset Start,DateTimeOffset End,
    ConfirmResource Court,ConfirmResource? Coach)
{
    internal bool Valid => Venue!=Guid.Empty && Booking!=Guid.Empty && Snapshot!=Guid.Empty && Court.Valid &&
        (Coach is not { } c || c.Valid && c.Id!=Court.Id) && Start.Offset==TimeSpan.Zero && End.Offset==TimeSpan.Zero &&
        Start.UtcTicks%10==0 && End.UtcTicks%10==0 && Start.UtcTicks>TimeSpan.TicksPerDay && Start<End &&
        End.UtcTicks<DateTime.MaxValue.Ticks-TimeSpan.TicksPerDay;
}

internal readonly record struct HolderTarget(Guid Venue,Guid Booking,Guid Snapshot)
{
    internal bool Valid => Venue!=Guid.Empty && Booking!=Guid.Empty && Snapshot!=Guid.Empty;
}
internal readonly record struct EnrollmentPending(int BackendPid,string Xid);
internal enum EnrollmentStatus { Created, CurrentHolder, NotCurrentHolder, NoAccess, FinalAccessDenied, Conflict, StoreUnavailable, Indeterminate }

internal sealed class StandHoldEnrollment(NpgsqlDataSource resolver,NpgsqlDataSource writer)
{
    internal Task<EnrollmentStatus> CreateAsync(VerifiedVenueCalendarContext context,EnrollmentCommand request,
        CancellationToken ct,TimeSpan? witnessLifetime=null,
        Func<EnrollmentPending,CancellationToken,Task>? afterWrites=null) =>
        RunAsync(context,new(request.Venue,request.Booking,request.Snapshot),request,
            witnessLifetime??TimeSpan.FromMinutes(5),afterWrites,ct);

    internal Task<EnrollmentStatus> CheckCurrentHolderAsync(VerifiedVenueCalendarContext context,HolderTarget target,CancellationToken ct)
        =>RunAsync(context,target,null,TimeSpan.Zero,null,ct);

    private async Task<EnrollmentStatus> RunAsync(VerifiedVenueCalendarContext context,HolderTarget target,
        EnrollmentCommand? create,TimeSpan lifetime,Func<EnrollmentPending,CancellationToken,Task>? afterWrites,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if(ReferenceEquals(resolver,writer)||!target.Valid||create is {Valid:false}||!PostgresVenueAuthority.ValidContext(context))
            return EnrollmentStatus.NoAccess;
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        var ct=budget.Token;
        var committing=false;
        try
        {
            if(!await PostgresVenueAuthority.MatchesRouteAsync(resolver,context,ct))
                return EnrollmentStatus.NoAccess;
            var picked=context.Session;
            var scope=new BookingSelection(new(picked.Scope.TenantId,RoleScopeKind.Venue,target.Venue),picked.Scope.AccountId);
            await using var c=await writer.OpenConnectionAsync(ct);
            await using var tx=await c.BeginTransactionAsync(ct);
            if(create is null)
                await ExecuteAsync(c,tx,"SET TRANSACTION READ ONLY",ct);
            await ExecuteAsync(c,tx,"SET LOCAL lock_timeout='2500ms'",ct);
            if(!await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,picked.Scope,VenueSessionAuthority.Durable,ct) ||
               !await BindVenueAndLockAsync(c,tx,scope,ct))
                return EnrollmentStatus.NoAccess;

            var first=await ObserveAuthorizedAsync(c,tx,scope,picked.SessionId,ct);
            if(first?.Admission is not { } issued)
                return EnrollmentStatus.NoAccess;
            // Admission не входит в EnrollmentCommand: сохраняем только исходный current D1 факт из той же tx.
            await BindAdmissionAsync(c,tx,issued,ct);
            if(create is not { } request)
            {
                var current=await MatchHolderAsync(c,tx,scope,target,issued,ct);
                return current?EnrollmentStatus.CurrentHolder:EnrollmentStatus.NotCurrentHolder;
            }

            await PostgresLedgerInsert.LockAsync(c,tx,scope.Scope.TenantId,
                request.Coach is { } coach?[request.Court.Id,coach.Id]:[request.Court.Id],ct);
            if(await ObserveAuthorizedAsync(c,tx,scope,picked.SessionId,ct) is not { } afterWait || !first.SameAccess(afterWait))
                return EnrollmentStatus.NoAccess;

            var h=new LedgerInsertHeader(scope.Scope.TenantId,request.Venue,request.Booking,request.Snapshot,
                request.Start,request.End,request.Coach is not null);
            await PostgresLedgerInsert.InsertEnrolledHoldHeaderAsync(c,tx,h,
                (await ClockAsync(c,tx,ct)).Add(lifetime),new(scope.SubjectId,issued),ct);
            await PostgresLedgerInsert.InsertAllocationAsync(c,tx,h,Allocation(request.Court),false,ct,held:true);
            if(request.Coach is { } promised)
                await PostgresLedgerInsert.InsertAllocationAsync(c,tx,h,Allocation(promised),true,ct,held:true);
            if(afterWrites is not null)
                await afterWrites(await PendingAsync(c,tx,scope,target,issued,ct),ct);
            if(await ObserveAuthorizedAsync(c,tx,scope,picked.SessionId,ct) is not { } final || !first.SameAccess(final))
                return EnrollmentStatus.FinalAccessDenied;
            ct.ThrowIfCancellationRequested();
            committing=true;
            await tx.CommitAsync(ct);
            return EnrollmentStatus.Created;
        }
        catch(PostgresException ex) when(!committing && (ex.SqlState==PostgresErrorCodes.ExclusionViolation ||
                                                         ex.SqlState==PostgresErrorCodes.UniqueViolation))
        {
            // Уже существующую или неполную запись нельзя достроить/переоформить. Никакого implicit retry.
            return EnrollmentStatus.Conflict;
        }
        catch(Exception ex) when(ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            if(committing) return EnrollmentStatus.Indeterminate;
            cancellation.ThrowIfCancellationRequested();
            return EnrollmentStatus.StoreUnavailable;
        }
    }

    // Только диагностическое наблюдение на уже заимствованном Stand lease.
    // Не возвращает stamp, идентификаторы, право на Attempt или сигнал для интерфейса.
    internal static async Task<bool> ObservePermitReadOnlyOnLeaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        StandSessionSelection verifiedSession,Guid venue,CancellationToken ct)
    {
        if(tx.Connection!=c||!verifiedSession.Scope.Valid||verifiedSession.SessionId==Guid.Empty||venue==Guid.Empty)
            return false;
        await using(var mode=new NpgsqlCommand("""
            SELECT current_setting('transaction_read_only')='on'
               AND current_setting('transaction_isolation')='read committed'
            """,c,tx))
            if(await mode.ExecuteScalarAsync(ct)is not true)
                return false;
        var subject=verifiedSession.Scope;
        var scope=new BookingSelection(new(subject.TenantId,RoleScopeKind.Venue,venue),subject.AccountId);
        if(!await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,subject,VenueSessionAuthority.Durable,ct)||
           !await BindVenueAndLockAsync(c,tx,scope,ct)||
           (await ObserveAuthorizedAsync(c,tx,scope,verifiedSession.SessionId,ct))?.Admission is not { } admission)
            return false;
        await BindAdmissionAsync(c,tx,admission,ct); // Только LOCAL для точной независимой RLS negative.
        return true;
    }

    private static async Task<bool> BindVenueAndLockAsync(NpgsqlConnection c,NpgsqlTransaction tx,BookingSelection scope,CancellationToken ct)
    {
        await using(var q=new NpgsqlCommand("""
            SELECT pg_catalog.set_config('migo.d6b2_venue_id',@venue,true)
              FROM (SELECT 1 WHERE migo_d6b2_fixture.allowed_org(@tenant)) ok
            """,c,tx))
        {
            q.Parameters.AddWithValue("venue",scope.Scope.VenueId!.Value.ToString("D"));
            q.Parameters.AddWithValue("tenant",scope.Scope.TenantId);
            if(await q.ExecuteScalarAsync(ct) is not string)
                return false;
        }
        await using var gate=new NpgsqlCommand("SELECT migo_c2_gate.lock_current_tenant()",c,tx);
        return await gate.ExecuteScalarAsync(ct) is true;
    }

    private static async Task<PostgresVenueAuthority.Stamp?> ObserveAuthorizedAsync(NpgsqlConnection c,NpgsqlTransaction tx,
        BookingSelection scope,Guid verifiedSession,CancellationToken ct)
    {
        var active=await PostgresVenueAuthority.ObserveAsync(c,tx,scope,verifiedSession,VenueSessionAuthority.Durable,ct);
        if(active?.Admission is not { } admission)
            return null;
        // Сам по себе D2 read/move stamp и право D4 Confirm Hold не дают. Нужен отдельный fixture enrollment permit.
        await using var q=new NpgsqlCommand("""
            SELECT true FROM migo_d6b2_fixture.permit
            WHERE (tenant_id,account_id,admission_id,venue_id)=(@tenant,@account,@admission,@venue)
            """,c,tx);
        PostgresVenueAuthority.AddScope(q,scope);
        q.Parameters.AddWithValue("account",scope.SubjectId);
        q.Parameters.AddWithValue("admission",admission);
        return await q.ExecuteScalarAsync(ct) is true?active:null;
    }

    private static async Task<bool> MatchHolderAsync(NpgsqlConnection c,NpgsqlTransaction tx,BookingSelection scope,
        HolderTarget requested,Guid currentAdmission,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT true FROM migo_booking.booking
            WHERE (tenant_id,id,current_snapshot_id,holder_venue_id,holder_account_id,holder_admission_id)
                =(@tenant,@booking,@snapshot,@venue,@account,@admission)
              AND state='held' AND pg_catalog.clock_timestamp()<expires_at
              AND pg_catalog.current_setting('transaction_read_only')='on'
            """,c,tx);
        PostgresVenueAuthority.AddScope(q,scope);
        q.Parameters.AddWithValue("booking",requested.Booking);
        q.Parameters.AddWithValue("snapshot",requested.Snapshot);
        q.Parameters.AddWithValue("account",scope.SubjectId);
        q.Parameters.AddWithValue("admission",currentAdmission);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static async Task<EnrollmentPending> PendingAsync(NpgsqlConnection c,NpgsqlTransaction tx,BookingSelection scope,
        HolderTarget target,Guid admission,CancellationToken ct)
    {
        // Вызывается только после успешных ExecuteNonQuery exact root/snapshot и обеих нужных allocation.
        // Дополнительных SELECT прав на snapshot/allocations fixture actor не получает.
        await using var q=new NpgsqlCommand("""
            SELECT pg_catalog.pg_current_xact_id()::text FROM migo_booking.booking
            WHERE (tenant_id,id,current_snapshot_id,holder_venue_id,holder_account_id,holder_admission_id)
                =(@tenant,@booking,@snapshot,@venue,@account,@admission) AND state='held'
            """,c,tx);
        PostgresVenueAuthority.AddScope(q,scope);
        q.Parameters.AddWithValue("booking",target.Booking);
        q.Parameters.AddWithValue("snapshot",target.Snapshot);
        q.Parameters.AddWithValue("account",scope.SubjectId);
        q.Parameters.AddWithValue("admission",admission);
        var xid=await q.ExecuteScalarAsync(ct) as string ??
            throw new InvalidOperationException("Не виден exact pending enrolled hold в этом PostgreSQL XID.");
        return new(c.ProcessID,xid);
    }

    private static async Task BindAdmissionAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid admission,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT pg_catalog.set_config('migo.d6b2_admission_id',@admission,true)",c,tx);
        q.Parameters.AddWithValue("admission",admission.ToString("D"));
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecuteAsync(NpgsqlConnection c,NpgsqlTransaction tx,string sql,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand(sql,c,tx);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task<DateTimeOffset> ClockAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT pg_catalog.clock_timestamp()",c,tx);
        await using var r=await q.ExecuteReaderAsync(ct);
        if(!await r.ReadAsync(ct)) throw new InvalidOperationException("Не получено серверное время.");
        return r.GetFieldValue<DateTimeOffset>(0);
    }

    private static LedgerResourceInsert Allocation(ConfirmResource r)=>new(r.Id,Guid.NewGuid(),Guid.NewGuid(),r.Before,r.After);
}

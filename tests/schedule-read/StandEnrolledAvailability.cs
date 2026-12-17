using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal enum EnrolledAvailabilityPhase { Eligible, PolicyDenied, NotQualified, StoreUnavailable }
internal readonly record struct EnrolledAvailabilityResult(EnrolledAvailabilityPhase Phase,AvailabilityDecision? Decision=null,
    long Revision=0);

// Read-only Stand qualification, не promotion и не доступ к записи. Цель не несёт resource/window, цены или ignore ID.
internal sealed class StandEnrolledAvailability(NpgsqlDataSource resolver,NpgsqlDataSource reader)
{
    internal async Task<EnrolledAvailabilityResult> EvaluateAsync(VerifiedVenueCalendarContext context,HolderTarget target,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if(ReferenceEquals(resolver,reader)||!target.Valid||!PostgresVenueAuthority.ValidContext(context))
            return new(EnrolledAvailabilityPhase.NotQualified);
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        var ct=budget.Token;
        try
        {
            if(!await PostgresVenueAuthority.MatchesRouteAsync(resolver,context,ct))
                return new(EnrolledAvailabilityPhase.NotQualified);
            await using var c=await reader.OpenConnectionAsync(ct);
            await using var tx=await c.BeginTransactionAsync(ct);
            await ConfigureAsync(c,tx,context,target,ct);
            if(!await LockTenantAsync(c,tx,context.Session.Scope.TenantId,ct))
                return new(EnrolledAvailabilityPhase.NotQualified);
            var pair=await LoadPairAsync(c,tx,ct);
            if(pair is null)
                return new(EnrolledAvailabilityPhase.NotQualified);
            var tenant=context.Session.Scope.TenantId;
            await PostgresLedgerInsert.LockAsync(c,tx,tenant,pair.Select(x=>x.Resource).ToArray(),ct);
            if(await LoadPairAsync(c,tx,ct) is not { } locked || !locked.SequenceEqual(pair))
                return new(EnrolledAvailabilityPhase.NotQualified);

            var policies=new PostgresEffectiveAvailability(c,tx);
            long? revision=null;
            foreach(var claim in locked)
            {
                // Padded [) загружается из original allocation. Пара проходит 102-02 только целиком и в одной revision.
                var facts=await policies.LoadAsync(tenant,target.Venue,claim.Resource,ct);
                if(facts is null || revision is long old && old!=facts.Revision)
                    return await LoadPairAsync(c,tx,ct) is null ? new(EnrolledAvailabilityPhase.NotQualified)
                        : new(EnrolledAvailabilityPhase.PolicyDenied,AvailabilityDecision.Unavailable);
                revision=facts.Revision;
                var gate=new AvailabilityGate(new ExactLedger(c,tx,tenant,claim,facts.Revision));
                var decision=await gate.EvaluateAsync(facts.Policy,new(tenant,claim.Resource),claim.Window,ct);
                if(decision!=AvailabilityDecision.Eligible)
                    return new(EnrolledAvailabilityPhase.PolicyDenied,decision,facts.Revision);
            }

            // После чтения политики срок сессии/hold может истечь без writer. Никакое решение не выдаёт будущую capability.
            if(await LoadPairAsync(c,tx,ct) is not { } final || !final.SequenceEqual(locked))
                return new(EnrolledAvailabilityPhase.NotQualified);
            return revision is long version && await policies.StillCurrentAsync(tenant,target.Venue,version,ct)
                ? new(EnrolledAvailabilityPhase.Eligible,AvailabilityDecision.Eligible,version)
                : new(EnrolledAvailabilityPhase.PolicyDenied,AvailabilityDecision.Unavailable);
        }
        catch(PostgresException ex) when(ex.SqlState==PostgresErrorCodes.InsufficientPrivilege)
        {
            return new(EnrolledAvailabilityPhase.NotQualified);
        }
        catch(Exception ex) when(ex is NpgsqlException or TimeoutException or OperationCanceledException or InvalidCastException)
        {
            cancellation.ThrowIfCancellationRequested();
            return new(EnrolledAvailabilityPhase.StoreUnavailable);
        }
    }

    internal static async Task ConfigureAsync(NpgsqlConnection c,NpgsqlTransaction tx,VerifiedVenueCalendarContext context,
        HolderTarget target,CancellationToken ct)
    {
        await using(var init=new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms';",c,tx))
            await init.ExecuteNonQueryAsync(ct);
        if(!await PostgresVenueAuthority.BindAccessScopeAsync(c,tx,context.Session.Scope,VenueSessionAuthority.Durable,ct))
            throw new InvalidOperationException("Не привязана D6B3 fixture область.");
        await using var q=new NpgsqlCommand("""
            SELECT pg_catalog.set_config('migo.d6b3_venue_id',@venue,true),
                   pg_catalog.set_config('migo.d6b3_booking_id',@booking,true),
                   pg_catalog.set_config('migo.d6b3_snapshot_id',@snapshot,true),
                   pg_catalog.set_config('migo.d6b3_session_id',@session,true)
            """,c,tx);
        q.Parameters.AddWithValue("venue",target.Venue.ToString("D"));
        q.Parameters.AddWithValue("booking",target.Booking.ToString("D"));
        q.Parameters.AddWithValue("snapshot",target.Snapshot.ToString("D"));
        q.Parameters.AddWithValue("session",context.Session.SessionId.ToString("D"));
        await q.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<bool> LockTenantAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT migo_c2_gate.lock_current_tenant() WHERE migo_d6b3_gate.allowed_org(@tenant)
            """,c,tx);
        q.Parameters.AddWithValue("tenant",tenant);
        return await q.ExecuteScalarAsync(ct) is true;
    }

    private static async Task<HeldWindow[]?> LoadPairAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT kind,resource_id,lower(during),upper(during) FROM migo_d6b3_gate.held_windows()
            ORDER BY kind
            """,c,tx);
        var claims=new List<HeldWindow>(2);
        await using var rows=await q.ExecuteReaderAsync(ct);
        while(await rows.ReadAsync(ct))
        {
            if(claims.Count==2)
                return null;
            var claim=new HeldWindow(rows.GetString(0),rows.GetGuid(1),
                new(rows.GetFieldValue<DateTimeOffset>(2),rows.GetFieldValue<DateTimeOffset>(3)));
            if(claim.Resource==Guid.Empty||!claim.Window.Valid)
                return null;
            claims.Add(claim);
        }
        return claims.Select(x=>x.Kind).SequenceEqual(["court"]) ||
            claims.Select(x=>x.Kind).SequenceEqual(["coach","court"]) && claims[0].Resource!=claims[1].Resource
            ? [..claims] : null;
    }

    private readonly record struct HeldWindow(string Kind,Guid Resource,ScheduleWindow Window);

    private sealed class ExactLedger(NpgsqlConnection c,NpgsqlTransaction tx,Guid tenant,HeldWindow claim,long revision)
        : ICanonicalLedgerReader
    {
        public async ValueTask<ResourceLedgerSnapshot?> ReadAsync(CanonicalResource resource,ScheduleWindow window,int take,
            CancellationToken ct)
        {
            if(resource!=new CanonicalResource(tenant,claim.Resource)||window!=claim.Window)
                return null;
            await using var q=new NpgsqlCommand("""
                SELECT venue_id,starts_at,ends_at,state FROM migo_d6b3_gate.read_exact_occupancy(@kind,@revision,@take)
                """,c,tx);
            q.Parameters.AddWithValue("kind",claim.Kind);
            q.Parameters.AddWithValue("revision",revision);
            q.Parameters.AddWithValue("take",take);
            var entries=new List<LedgerEntry>();
            await using var rows=await q.ExecuteReaderAsync(ct);
            while(await rows.ReadAsync(ct))
            {
                LedgerState? state=rows.GetString(3) switch
                {
                    "held"=>LedgerState.Held, "confirmed"=>LedgerState.Confirmed, _=>null,
                };
                if(state is null||entries.Count>=ScheduleReadLimits.LedgerEntries)
                    return null;
                entries.Add(new(resource,rows.GetGuid(0),new(rows.GetFieldValue<DateTimeOffset>(1),
                    rows.GetFieldValue<DateTimeOffset>(2)),LedgerSource.Booking,state.Value));
            }
            return new(resource,window,LedgerFreshness.Current,entries);
        }
    }
}

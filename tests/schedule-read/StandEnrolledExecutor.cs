using System.Data;
using MiGO.Api.Modules.Access;
using Npgsql;

namespace MiGO.Schedule.ReadProbe;

internal enum EnrolledExecution { Denied, Committed, Replayed, PolicyDenied, RolledBack, Indeterminate, StoreUnavailable }
internal readonly record struct EnrolledPending(int BackendPid);

// Только Stand. Никакой receipt capability от внешнего вызова Prepare; вся последовательность на одном активном lease.
internal sealed class StandEnrolledExecutor(NpgsqlDataSource resolver,NpgsqlDataSource writer)
{
    internal Task<EnrolledExecution> ExecuteAsync(VerifiedVenueCalendarContext context,HolderTarget target,string key,
        CancellationToken ct,Func<EnrolledPending,CancellationToken,Task>? witness=null)
        =>RunAsync(context,target,key,false,witness,ct);

    internal Task<EnrolledExecution> ReconcileAsync(VerifiedVenueCalendarContext context,HolderTarget target,string key,
        CancellationToken ct)=>RunAsync(context,target,key,true,null,ct);

    private async Task<EnrolledExecution> RunAsync(VerifiedVenueCalendarContext context,HolderTarget target,string key,
        bool reconcile,Func<EnrolledPending,CancellationToken,Task>? witness,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if(ReferenceEquals(resolver,writer)||!target.Valid||!PostgresVenueAuthority.ValidContext(context)||
           key is not {Length:>=1 and <=64}||key.Any(x=>!char.IsAsciiLetterOrDigit(x)&&x!='-'&&x!='_'))
            return reconcile?EnrolledExecution.Indeterminate:EnrolledExecution.Denied;
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(6));
        var ct=budget.Token;
        var committing=false;
        try
        {
            if(!await PostgresVenueAuthority.MatchesRouteAsync(resolver,context,ct))
                return reconcile?EnrolledExecution.Indeterminate:EnrolledExecution.Denied;
            await using var c=await writer.OpenConnectionAsync(ct);
            await using var tx=await c.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            if(!await BindLeaseAsync(c,tx,context,target,reconcile,ct))
                return reconcile?EnrolledExecution.Indeterminate:EnrolledExecution.Denied;
            var phase=await LookupAsync(c,tx,key,ct);
            if(phase==2) return EnrolledExecution.Replayed;
            if(reconcile) return EnrolledExecution.Indeterminate;
            if(phase!=1) return EnrolledExecution.Denied;
            var latest=await StandEnrolledAvailability.CheckExecutionAsync(c,tx,context.Session.Scope.TenantId,target,ct);
            if(latest.Phase==EnrolledAvailabilityPhase.StoreUnavailable) return EnrolledExecution.StoreUnavailable;
            if(latest.Phase!=EnrolledAvailabilityPhase.Eligible||latest.Revision<=0) return EnrolledExecution.PolicyDenied;
            if(!await ApplyAsync(c,tx,key,latest.Revision,ct)) return EnrolledExecution.PolicyDenied;

            if(witness is not null)
            {
                if(!await PendingAsync(c,tx,key,ct))
                    throw new InvalidOperationException("Не наблюдались реальные same-XID эффекты D6B4B.");
                await witness(new(c.ProcessID),ct);
            }
            if(!await PendingAsync(c,tx,key,ct)) return EnrolledExecution.RolledBack;
            ct.ThrowIfCancellationRequested();
            committing=true;
            await tx.CommitAsync(ct);
            return EnrolledExecution.Committed;
        }
        catch(PostgresException ex) when (!reconcile &&
            (ex.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.UniqueViolation or
                PostgresErrorCodes.ExclusionViolation || ex.SqlState==PostgresErrorCodes.CheckViolation &&
                (committing||ex.ConstraintName=="d6b4b_precommit"||ex.ConstraintName=="d6_hold_booking_transition")))
        {
            return EnrolledExecution.RolledBack; // Явный ответ PostgreSQL: переход не закоммичен.
        }
        catch(Exception e) when(e is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            if(committing||reconcile) return EnrolledExecution.Indeterminate; // Без автоматического resend/retry.
            cancellation.ThrowIfCancellationRequested();
            return EnrolledExecution.StoreUnavailable;
        }
    }

    internal static async Task<bool> BindLeaseAsync(NpgsqlConnection c,NpgsqlTransaction tx,VerifiedVenueCalendarContext context,
        HolderTarget target,bool readOnly,CancellationToken ct)
    {
        await using(var mode=new NpgsqlCommand(readOnly
            ?"SET TRANSACTION READ ONLY; SET LOCAL lock_timeout='2500ms';"
            :"SET TRANSACTION READ WRITE; SET LOCAL lock_timeout='2500ms';",c,tx))
            await mode.ExecuteNonQueryAsync(ct);
        await StandEnrolledAvailability.BindTargetAsync(c,tx,context,target,ct,execute:true);
        return await StandEnrolledAvailability.LockTenantAsync(c,tx,context.Session.Scope.TenantId,ct,execute:true);
    }

    internal static async Task<int> LookupAsync(NpgsqlConnection c,NpgsqlTransaction tx,string key,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT migo_d6b4b_exec.lookup(@key)",c,tx);
        q.Parameters.AddWithValue("key",key);
        return await q.ExecuteScalarAsync(ct) is int n?n:0;
    }

    internal static async Task<bool> ApplyAsync(NpgsqlConnection c,NpgsqlTransaction tx,string key,long revision,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT migo_d6b4b_exec.apply(@key,@revision)",c,tx);
        q.Parameters.AddWithValue("key",key);
        q.Parameters.AddWithValue("revision",revision);
        return await q.ExecuteScalarAsync(ct)is true;
    }

    internal static async Task<bool> PendingAsync(NpgsqlConnection c,NpgsqlTransaction tx,string key,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("SELECT migo_d6b4b_exec.pending_valid(@key)",c,tx);
        q.Parameters.AddWithValue("key",key);
        return await q.ExecuteScalarAsync(ct)is true;
    }
}

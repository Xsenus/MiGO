using System.Data;
using MiGO.Stand;
using Npgsql;
using static MiGO.Schedule.ReadProbe.EffectiveAvailabilityD5Proof;

namespace MiGO.Schedule.ReadProbe;

internal static partial class PendingHoldWitnessProof
{
    // Два отдельных fixture участника; tenant/venue и предметная пара остаются прежними.
    private static readonly PrewriteIdentity InactiveVenue=new(Id(6,177),Id(7,177),Id(5,177));
    private static readonly PrewriteIdentity WithoutHold=new(Id(6,178),Id(7,178),Id(5,178));

    internal static async Task<int> RunManagedPrewriteAdmissionAsync(string path)
    {
        var socket=StandSocket.Find(path);
        if(socket is null||!Console.IsInputRedirected)return 2;
        var password=await Console.In.ReadLineAsync();
        if(!StandSocket.IsPassword(password))return 2;
        var stage="fixture-setup";
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(19));
            var ct=budget.Token;
            await using var source=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,proveNoReset:true,maxPool:1);
            await using var monitors=PersistentBookingMoveProof.Source(socket,"migo_bootstrap",password!,maxPool:2);
            await using var observer=await monitors.OpenConnectionAsync(ct);
            await using var blocker=await monitors.OpenConnectionAsync(ct);
            await PersistentBookingMoveProof.IdentityAsync(observer,socket.Run,"migo_bootstrap",ct);
            await PersistentBookingMoveProof.IdentityAsync(blocker,socket.Run,"migo_bootstrap",ct);
            var oldTtl=await OldExpiryAsync(observer,ct);
            await using(var seed=await source.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(seed,socket.Run,"migo_bootstrap",ct);
                await SeedAdmissionDenialsAsync(seed,ct);
            }

            stage="independent-setup-facts";
            await ConfirmAdmissionSetupAsync(observer,InactiveVenue,active:false,permit:true,ct);
            await ConfirmAdmissionSetupAsync(observer,WithoutHold,active:true,permit:false,ct);
            await ConfirmAdmissionSetupAsync(observer,new(Subject,Admission,Session),active:true,permit:true,ct);
            var baseline=await ReadPolicyImageAsync(observer,ct);
            await AssertNoManagedCandidateAsync(observer,ct);
            await AssertGateAsync(observer,held:false,ct);

            await using var blockerTx=await blocker.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
            await OwnerGateAsync(blocker,blockerTx,Tenant,ct);
            var released=false;
            FenceObservation inactive,missing;
            try
            {
                stage="d2-only-before-tenant";
                inactive=await ObserveDenialAsync(InactiveVenue,FencePhase.D2InactiveBeforeTenant);
                stage="hold-only-before-tenant";
                missing=await ObserveDenialAsync(WithoutHold,FencePhase.HoldAbsentBeforeTenant);
                Need(inactive.Pid==missing.Pid&&inactive.Xid!=missing.Xid,
                     "Два различных отказа должны использовать чистый backend и разные native XID.");
            }
            finally
            {
                await ReleaseGateAsync();
            }
            await AssertGateAsync(observer,held:false,ct);

            stage="positive-separate-read-fence";
            await using(var fresh=await source.OpenConnectionAsync(ct))
            {
                await PersistentBookingMoveProof.IdentityAsync(fresh,socket.Run,"migo_bootstrap",ct);
                var accepted=await ObservePrewriteAsync(fresh,Session,oldTtl,ct);
                Need(accepted.Phase==FencePhase.ReadBoundary&&accepted.Pid==missing.Pid
                     &&accepted.Xid!=missing.Xid&&accepted.Xid!=inactive.Xid&&accepted.TenantStarted==1
                     &&accepted.PairsStarted==3&&accepted.ResourcesStarted==2&&accepted.RowsStarted==1,
                     "Новая транзакция прежнего чистого backend должна дойти только до read fence с полным допуском.");
            }
            stage="independent-after-rollback";
            await AssertGateAsync(observer,held:false,ct);
            await UnchangedPolicyAsync(observer,baseline,ct);
            await AssertNoManagedCandidateAsync(observer,ct);
            Console.WriteLine("C3B2D1C4 read fence: independent live D1 cases, inactive exact D2 grant with binding/Hold present, and separate exact Hold absent with D2 present. Distinct typed refusals while the native tenant gate remains held; zero tenant/pair/resource/row dispatch and no native book/resource/tenant locks.");
            Console.WriteLine("C3B2D1C4 rollback: separate complete admission on a fresh XID of the clean original backend reached only the read fence after blocker release. Explicit rollback and independent unchanged post-setup snapshot/gate; no measured business/private DML, COMMIT or writer ACL.");
            return 0;

            async Task<FenceObservation> ObserveDenialAsync(PrewriteIdentity identity,FencePhase expected)
            {
                await AssertGateAsync(observer,held:true,ct);
                await using var c=await source.OpenConnectionAsync(ct);
                await PersistentBookingMoveProof.IdentityAsync(c,socket.Run,"migo_bootstrap",ct);
                Need(new[]{observer.ProcessID,blocker.ProcessID,c.ProcessID}.Distinct().Count()==3,
                     "Нужны три отдельные physical сессии.");
                using var stop=CancellationTokenSource.CreateLinkedTokenSource(ct);
                var work=ObservePrewriteAsync(c,identity,oldTtl,stop.Token);
                try
                {
                    var denied=await work.WaitAsync(TimeSpan.FromMilliseconds(1200),ct);
                    Need(denied.Phase==expected&&denied.TenantStarted==0&&denied.PairsStarted==0
                         &&denied.ResourcesStarted==0&&denied.RowsStarted==0,
                         "Нужен точный typed отказ без tenant/pair/resource/row dispatch; таймер не засчитывается.");
                    await AssertGateAsync(observer,held:true,ct);
                    await UnchangedPolicyAsync(observer,baseline,ct);
                    return denied;
                }
                finally
                {
                    try { if(!work.IsCompleted)await ReleaseGateAsync(); }
                    finally { await DrainPrewriteWorkAsync(work,stop); }
                }
            }

            async Task ReleaseGateAsync()
            {
                if(released)return;
                using var release=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await blockerTx.RollbackAsync(release.Token);
                released=true;
            }
        }
        catch(Exception error)
        {
            var safe=error is ProofFailure?error.Message:error is PostgresException pg?pg.SqlState:error.GetType().Name;
            Console.Error.WriteLine($"C3B2D1C4 runtime: {stage}: {safe}");
            return 1;
        }
    }

    private static async Task SeedAdmissionDenialsAsync(NpgsqlConnection seed,CancellationToken ct)
    {
        // Изменяются только два отдельных synthetic участника ДО независимого снимка.
        await using var setup=await seed.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        await OwnerGateAsync(seed,setup,Tenant,ct);
        foreach(var identity in new[]{InactiveVenue,WithoutHold})
            await ScopeAsync(seed,setup,Tenant,identity.Subject,identity.Admission,identity.Session,ct);
        await using(var inactive=new NpgsqlCommand("""
            UPDATE migo_c1_read.venue_grant SET active=false
            WHERE (tenant_id,account_id,venue_id)=(@t,@subject,@v) AND active
            """,seed,setup))
        {
            AddAdmissionFixtureParameters(inactive,InactiveVenue);
            Need(await inactive.ExecuteNonQueryAsync(ct)==1,"Нужно выключить только отдельный точный venue grant штатным UPDATE.");
        }
        await using(var absent=new NpgsqlCommand("""
            DELETE FROM migo_d6b2_fixture.permit WHERE (tenant_id,account_id,admission_id,venue_id)=(@t,@subject,@admission,@v)
            """,seed,setup))
        {
            AddAdmissionFixtureParameters(absent,WithoutHold);
            Need(await absent.ExecuteNonQueryAsync(ct)==1,"Нужно убрать только отдельный точный Hold permit в setup.");
        }
        await setup.CommitAsync(ct);
    }

    private static async Task ConfirmAdmissionSetupAsync(NpgsqlConnection observer,PrewriteIdentity identity,bool active,bool permit,
        CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            WITH observed AS MATERIALIZED (SELECT pg_catalog.clock_timestamp() AS now)
            SELECT EXISTS(SELECT FROM migo_session_store.verified_session j
                JOIN migo_session_store.membership_admission m USING (tenant_id,account_id,admission_id) CROSS JOIN observed n
                WHERE (j.tenant_id,j.account_id,j.admission_id,j.session_id)=(@t,@subject,@admission,@session)
                  AND j.revoked_at IS NULL AND m.revoked_at IS NULL AND m.admitted_at<=j.starts_at
                  AND j.starts_at<=n.now AND n.now<j.expires_at)
              AND EXISTS(SELECT FROM migo_c1_read.tenant_state o WHERE o.tenant_id=@t AND o.enabled)
              AND EXISTS(SELECT FROM migo_c1_read.venue_calendar_projection v WHERE (v.tenant_id,v.venue_id)=(@t,@v))
              AND EXISTS(SELECT FROM migo_d2_scope.venue_admission a
                         WHERE (a.tenant_id,a.account_id,a.admission_id,a.venue_id)=(@t,@subject,@admission,@v))
              AND EXISTS(SELECT FROM migo_c1_read.venue_grant g
                         WHERE (g.tenant_id,g.account_id,g.venue_id)=(@t,@subject,@v) AND g.active=@active)
              AND EXISTS(SELECT FROM migo_d6b2_fixture.permit p
                         WHERE (p.tenant_id,p.account_id,p.admission_id,p.venue_id)=(@t,@subject,@admission,@v))=@permit
            """,observer);
        AddAdmissionFixtureParameters(q,identity);
        q.Parameters.AddWithValue("active",active);
        q.Parameters.AddWithValue("permit",permit);
        Need(await q.ExecuteScalarAsync(ct)is true,"Независимо не подтверждены exact setup D1/binding/grant/Hold.");
    }

    private static void AddAdmissionFixtureParameters(NpgsqlCommand q,PrewriteIdentity identity)
    {
        q.Parameters.AddWithValue("t",Tenant);
        q.Parameters.AddWithValue("v",Venue);
        q.Parameters.AddWithValue("subject",identity.Subject);
        q.Parameters.AddWithValue("admission",identity.Admission);
        q.Parameters.AddWithValue("session",identity.Session);
    }

    private static async Task<bool> NoManagedAdmissionDispatchAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var q=new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT FROM pg_locks WHERE pid=@waiter AND locktype='advisory' AND classid=184161052
                               AND objsubid=2)
               AND
            """+" "+NoPairOrResourceLocks,c,tx);
        q.Parameters.AddWithValue("waiter",c.ProcessID);
        return await q.ExecuteScalarAsync(ct)is true;
    }
}

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.LocalClub;
using Npgsql;

// Only in the disposable, three-site fixture. Read the calendar through ClubStore
// with the same single-connection runtime pool for every outcome.
internal static class CalendarPolicyProof
{
    internal static async Task Run(NpgsqlDataSource pool, NpgsqlConnection controller)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var services = new ServiceCollection()
            .AddSingleton(new ClubSignIn(TimeProvider.System))
            .AddSingleton(new ClubStaff()).BuildServiceProvider();
        var store = new ClubStore(pool);
        Task<object> Read(string actor) =>
            store.Calendar(new DefaultHttpContext { RequestServices = services },actor,ct);

        int pid;
        await using (var lease = await pool.OpenConnectionAsync(ct)) pid = lease.ProcessID;
        static async Task RequireDenied(Task<object> read)
        {
            try { await read; }
            catch (ClubFailure error) when (error.Code == "denied") { return; }
            throw new InvalidOperationException("Calendar returned without the required code.");
        }

        async Task SetCode(ClubSite site, bool required)
        {
            await using var gate = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended($1,0))",controller);
            gate.Parameters.AddWithValue(site.Lock("options"));
            await gate.ExecuteNonQueryAsync(ct);
            await using var save = new NpgsqlCommand("""
                INSERT INTO club.options(tenant,venue,actor,revision,access_version,request_id,
                    email,sms,require_code,local_pay,yookassa,tbank)
                SELECT tenant,venue,actor,revision+1,access_version+1,gen_random_uuid(),email,sms,$3,local_pay,yookassa,tbank
                FROM club.options WHERE tenant=$1 AND venue=$2 ORDER BY revision DESC LIMIT 1
                """,controller);
            save.Parameters.AddWithValue(site.Tenant);
            save.Parameters.AddWithValue(site.Venue);
            save.Parameters.AddWithValue(required);
            if (await save.ExecuteNonQueryAsync(ct) != 1)
                throw new InvalidOperationException("Expected one new policy revision.");
        }

        await using (var neighbors = await controller.BeginTransactionAsync(ct))
        {
            await SetCode(new ClubSite(1,2),true);
            await SetCode(new ClubSite(2,1),true);
            await neighbors.CommitAsync(ct);
        }
        await Read("player");
        await Read("guest");

        async Task Race(string actor, bool commit)
        {
            await using var change = await controller.BeginTransactionAsync(ct);
            await SetCode(ClubSite.Home,true);
            var pending = Read(actor);
            await using var blocked = new NpgsqlCommand(
                "SELECT pg_backend_pid() = ANY(pg_blocking_pids($1))",controller);
            blocked.Parameters.AddWithValue(pid);
            while (await blocked.ExecuteScalarAsync(ct) is not true)
            {
                if (pending.IsCompleted)
                {
                    await pending;
                    throw new InvalidOperationException("Calendar did not wait for its site's policy.");
                }
                await Task.Delay(5,ct);
            }
            if (commit)
            {
                await change.CommitAsync(ct);
                await RequireDenied(pending);
            }
            else
            {
                await change.RollbackAsync(ct);
                await pending;
            }
        }

        foreach (var actor in new[] { "player", "guest" })
        {
            await Race(actor,commit:false);
            await Race(actor,commit:true);
            await RequireDenied(Read(actor));
            await using var reopen = await controller.BeginTransactionAsync(ct);
            await SetCode(ClubSite.Home,false);
            await reopen.CommitAsync(ct);
            await Read(actor);
        }
        await Read("admin");
        await using var reused = await pool.OpenConnectionAsync(ct);
        if (reused.ProcessID != pid) throw new InvalidOperationException("Calendar runtime backend changed.");
        Console.WriteLine("Calendar policy: independent A2/B, A1 rollback, committed code requirement and pool reuse OK.");
    }
}

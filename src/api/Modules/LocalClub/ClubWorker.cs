using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed class ClubWorker([FromKeyedServices("dispatch")] NpgsqlDataSource delivery,
    [FromKeyedServices("play")] NpgsqlDataSource games, ILogger<ClubWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var queue = new NoticeQueue(delivery, 1, 1);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var tick = 0;
        Guid? nextGame = null;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await queue.SettleTestRefunds(stoppingToken); }
            catch (NpgsqlException) { log.LogWarning("Local test refund confirmation deferred."); }
            if (tick++ % 5 == 0)
            {
                // Resume one bounded batch per tick. The last batch wraps back to the first.
                try { nextGame = await ClubStore.ProcessGameDeadlines(games, nextGame, stoppingToken); }
                catch (Exception ex) when (ex is NpgsqlException or ClubFailure or System.Text.Json.JsonException)
                {
                    log.LogWarning("Local game deadlines deferred. Reads still evaluate current time.");
                }
                try { await ClubStore.ProcessCourtDeadlines(games, stoppingToken); }
                catch (Exception ex) when (ex is NpgsqlException or ClubFailure or System.Text.Json.JsonException)
                {
                    log.LogWarning("Local club deadlines deferred. Reads still evaluate current time.");
                }
            }
            try
            {
                foreach (var item in await queue.Claim(stoppingToken))
                {
                    try
                    {
                        await queue.Deliver(item, stoppingToken);
                        await queue.Finish(item, true, stoppingToken);
                    }
                    catch (NpgsqlException)
                    {
                        log.LogWarning("Local inbox delivery deferred.");
                        await queue.Finish(item, false, stoppingToken);
                    }
                }
            }
            catch (NpgsqlException)
            {
                log.LogWarning("Local inbox temporarily unavailable. Unacknowledged leases will expire.");
            }
            try { await queue.RouteMessages(stoppingToken); }
            catch (NpgsqlException) { log.LogWarning("Test channel simulation deferred. Inbox remains independent."); }
        }
    }
}

internal sealed partial class ClubStore
{
    internal static async Task<Guid?> ProcessGameDeadlines(NpgsqlDataSource games, Guid? from, CancellationToken ct)
    {
        await using var c = await games.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await Bind(c, "admin", ct);
        var page = await Board(c, "admin", from, null, ct);
        await tx.CommitAsync(ct);
        return page.Next;
    }

    internal static async Task ProcessCourtDeadlines(NpgsqlDataSource games, CancellationToken ct)
    {
        await using var c = await games.OpenConnectionAsync(ct);
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            await Bind(c, "admin", ct);
            await LineBoard(c, "admin", (await Profiles(c, ct)).Contains("coach"), ct);
            await tx.CommitAsync(ct);
        }
    }
}

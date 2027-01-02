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
            catch (Exception ex) when (StorageFailure(ex)) { log.LogWarning("Local test refund confirmation deferred."); }
            if (tick++ % 5 == 0)
            {
                // Resume one bounded batch per tick. The last batch wraps back to the first.
                try { nextGame = await ClubStore.ProcessGameDeadlines(games, nextGame, stoppingToken); }
                catch (Exception ex) when (StorageFailure(ex) || ex is ClubFailure or System.Text.Json.JsonException)
                {
                    log.LogWarning("Local game deadlines deferred. Reads still evaluate current time.");
                }
                try { await ClubStore.ProcessCourtDeadlines(games, stoppingToken); }
                catch (Exception ex) when (StorageFailure(ex) || ex is ClubFailure or System.Text.Json.JsonException)
                {
                    log.LogWarning("Local club deadlines deferred. Reads still evaluate current time.");
                }
            }
            await DispatchOnceAsync(queue, log, stoppingToken);
            try { await queue.RouteMessages(stoppingToken); }
            catch (Exception ex) when (StorageFailure(ex))
            {
                log.LogWarning("Test channel simulation deferred. Inbox remains independent.");
            }
        }
    }

    private static bool StorageFailure(Exception error) => error is NpgsqlException or TimeoutException;

    internal static async Task DispatchOnceAsync(INoticeDelivery queue, ILogger<ClubWorker> logger, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        List<NoticeLease> batch;
        try { batch = await queue.Claim(ct); }
        catch (Exception ex) when (StorageFailure(ex))
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning("Local inbox temporarily unavailable. Unacknowledged leases will expire.");
            return;
        }

        // Claim already consumed an attempt for every item. An uncertain result for
        // one lease must not abandon the other leases or trigger another claim.
        bool deferred = false, uncertain = false;
        foreach (var item in batch)
        {
            ct.ThrowIfCancellationRequested();
            try { await queue.Deliver(item, ct); }
            catch (Exception ex) when (StorageFailure(ex))
            {
                ct.ThrowIfCancellationRequested();
                deferred = true;
                // Fail is guarded by the original token and deadline. It cannot
                // requeue a delivery that committed before its response was lost.
                try { await queue.Fail(item, ct); }
                catch (Exception failure) when (StorageFailure(failure))
                {
                    ct.ThrowIfCancellationRequested();
                    uncertain = true;
                }
            }
        }
        if (uncertain) logger.LogWarning("Local inbox retry status unknown. Unacknowledged leases will expire.");
        else if (deferred) logger.LogWarning("Local inbox delivery deferred.");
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

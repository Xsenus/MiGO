using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

// A single worker owns these observations and runs its steps serially. A successful
// claim says nothing about a particular delivery, refund, or the other queues.
internal enum ClubWork { Refunds, Games, Courts, InboxClaim, Channels }

internal sealed class ClubWorkerSignals(ILogger<ClubWorker> logger)
{
    private readonly HashSet<ClubWork> unavailable = [];

    internal void Failed(ClubWork step)
    {
        if (!unavailable.Add(step)) return;
        switch (step)
        {
            case ClubWork.Refunds:
                logger.LogWarning("Local test refund confirmation deferred.");
                break;
            case ClubWork.Games:
                logger.LogWarning("Local game deadlines deferred. Reads still evaluate current time.");
                break;
            case ClubWork.Courts:
                logger.LogWarning("Local club deadlines deferred. Reads still evaluate current time.");
                break;
            case ClubWork.InboxClaim:
                logger.LogWarning("Local inbox temporarily unavailable. Unacknowledged leases will expire.");
                break;
            case ClubWork.Channels:
                logger.LogWarning("Test channel simulation deferred. Inbox remains independent.");
                break;
        }
    }

    internal void Resumed(ClubWork step)
    {
        if (unavailable.Remove(step)) logger.LogWarning("Local club worker resumed {Step}.", step);
    }

    internal void Deferred(bool uncertain)
    {
        if (uncertain) logger.LogWarning("Local inbox retry status unknown. Unacknowledged leases will expire.");
        else logger.LogWarning("Local inbox delivery deferred.");
    }
}

internal sealed class ClubWorker([FromKeyedServices("dispatch")] NpgsqlDataSource delivery,
    [FromKeyedServices("play")] NpgsqlDataSource games, ILogger<ClubWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var queue = new NoticeQueue(delivery, 1, 1);
        var signals = new ClubWorkerSignals(log);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var tick = 0;
        Guid? nextGame = null;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await queue.SettleTestRefunds(stoppingToken);
                signals.Resumed(ClubWork.Refunds);
            }
            catch (Exception ex) when (StorageFailure(ex)) { signals.Failed(ClubWork.Refunds); }
            if (tick++ % 5 == 0)
            {
                // Resume one bounded batch per tick. The last batch wraps back to the first.
                try
                {
                    nextGame = await ClubStore.ProcessGameDeadlines(games, nextGame, stoppingToken);
                    signals.Resumed(ClubWork.Games);
                }
                catch (Exception ex) when (StorageFailure(ex) || ex is ClubFailure or System.Text.Json.JsonException)
                {
                    signals.Failed(ClubWork.Games);
                }
                try
                {
                    await ClubStore.ProcessCourtDeadlines(games, stoppingToken);
                    signals.Resumed(ClubWork.Courts);
                }
                catch (Exception ex) when (StorageFailure(ex) || ex is ClubFailure or System.Text.Json.JsonException)
                {
                    signals.Failed(ClubWork.Courts);
                }
            }
            await DispatchOnceAsync(queue, signals, stoppingToken);
            try
            {
                await queue.RouteMessages(stoppingToken);
                signals.Resumed(ClubWork.Channels);
            }
            catch (Exception ex) when (StorageFailure(ex)) { signals.Failed(ClubWork.Channels); }
        }
    }

    private static bool StorageFailure(Exception error) => error is NpgsqlException or TimeoutException;

    internal static async Task DispatchOnceAsync(INoticeDelivery queue, ClubWorkerSignals signals, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        List<NoticeLease> batch;
        try { batch = await queue.Claim(ct); }
        catch (Exception ex) when (StorageFailure(ex))
        {
            ct.ThrowIfCancellationRequested();
            signals.Failed(ClubWork.InboxClaim);
            return;
        }
        ct.ThrowIfCancellationRequested();
        signals.Resumed(ClubWork.InboxClaim);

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
        if (deferred) signals.Deferred(uncertain);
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

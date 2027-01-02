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
        var dispatch = new ClubWorkerSignals(log);
        var schedule = new ClubWorkerSignals(log);
        Guid? nextGame = null;
        // Both jobs used to start at the first one-second tick. Preserve that
        // initial delay and use separate clocks for the two existing role pools.
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        await RunSchedulesAsync(Dispatch, Deadlines, stoppingToken);

        async Task Dispatch(CancellationToken ct)
        {
            try
            {
                await queue.SettleTestRefunds(ct);
                dispatch.Resumed(ClubWork.Refunds);
            }
            catch (Exception ex) when (StorageFailure(ex))
            {
                ct.ThrowIfCancellationRequested();
                dispatch.Failed(ClubWork.Refunds);
            }
            await DispatchOnceAsync(queue, dispatch, ct);
            try
            {
                await queue.RouteMessages(ct);
                dispatch.Resumed(ClubWork.Channels);
            }
            catch (Exception ex) when (StorageFailure(ex))
            {
                ct.ThrowIfCancellationRequested();
                dispatch.Failed(ClubWork.Channels);
            }
        }

        async Task Deadlines(CancellationToken ct)
        {
            // Resume one bounded batch per tick. The last batch wraps back to the first.
            try
            {
                nextGame = await ClubStore.ProcessGameDeadlines(games, nextGame, ct);
                schedule.Resumed(ClubWork.Games);
            }
            catch (Exception ex) when (StorageFailure(ex) || ex is ClubFailure or System.Text.Json.JsonException)
            {
                ct.ThrowIfCancellationRequested();
                schedule.Failed(ClubWork.Games);
            }
            try
            {
                await ClubStore.ProcessCourtDeadlines(games, ct);
                schedule.Resumed(ClubWork.Courts);
            }
            catch (Exception ex) when (StorageFailure(ex) || ex is ClubFailure or System.Text.Json.JsonException)
            {
                ct.ThrowIfCancellationRequested();
                schedule.Failed(ClubWork.Courts);
            }
        }
    }

    internal static async Task RunSchedulesAsync(Func<CancellationToken, Task> dispatch,
        Func<CancellationToken, Task> deadlines, CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var deliveries = Repeat(dispatch, TimeSpan.FromSeconds(1));
        var calendar = Repeat(deadlines, TimeSpan.FromSeconds(5));
        // A fault must stop the sibling and surface to the host. Always join both.
        await Task.WhenAny(deliveries, calendar);
        await lifetime.CancelAsync();
        await Task.WhenAll(deliveries, calendar);

        async Task Repeat(Func<CancellationToken, Task> work, TimeSpan period)
        {
            var token = lifetime.Token;
            using var timer = new PeriodicTimer(period);
            do
            {
                token.ThrowIfCancellationRequested();
                await work(token);
            } while (await timer.WaitForNextTickAsync(token));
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
        ct.ThrowIfCancellationRequested();
        signals.Resumed(ClubWork.InboxClaim);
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
        var page = await Board(tx, "admin", from, null, () => Bind(c, "admin", ct), ct);
        await tx.CommitAsync(ct);
        return page.Next;
    }

    internal static async Task ProcessCourtDeadlines(NpgsqlDataSource games, CancellationToken ct)
    {
        await using var c = await games.OpenConnectionAsync(ct);
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            await Bind(c, "admin", ct);
            await LineBoard(c, "admin", (await Profiles(c, ct)).Contains("coach"), deadlinesOnly: true, ct);
            await tx.CommitAsync(ct);
        }
    }
}

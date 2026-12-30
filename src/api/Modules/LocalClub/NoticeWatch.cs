using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal enum NoticeCondition { Clear, Waiting, Unavailable }

// Keep state only for this process and this queue. A missed read breaks the
// sequence. Neither a failed read nor the first late sample means recovery.
internal sealed class NoticeObservations
{
    private NoticeCondition published = NoticeCondition.Clear;
    private bool previousLate;

    internal NoticeCondition? Observe(bool? late)
    {
        var consecutive = previousLate && late is true;
        previousLate = late is true;
        if (previousLate && !consecutive) return null;
        var next = late switch
        {
            null => NoticeCondition.Unavailable,
            true => NoticeCondition.Waiting,
            false => NoticeCondition.Clear
        };
        if (next == published) return null;
        published = next;
        return next;
    }
}

// The dispatcher must not need to finish a cycle for the watch to run.
internal sealed class NoticeWatch(NoticeQueue queue, int minutes, ILogger<NoticeWatch> log) : BackgroundService
{
    private readonly NoticeObservations observations = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await CheckOnce(stoppingToken);
    }

    internal async Task CheckOnce(CancellationToken ct)
    {
        bool? late;
        try { late = await queue.IsWaiting(minutes, ct); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            if (ct.IsCancellationRequested) return;
            late = null;
        }

        switch (observations.Observe(late))
        {
            case NoticeCondition.Waiting:
                log.LogWarning("Local inbox work has waited at least {Minutes} min. Check the worker.", minutes);
                break;
            case NoticeCondition.Unavailable:
                log.LogWarning("Local inbox delay check unavailable. Queue state is unknown.");
                break;
            case NoticeCondition.Clear:
                log.LogWarning("Local inbox delay check recovered. No overdue work before the final attempt.");
                break;
        }
    }
}

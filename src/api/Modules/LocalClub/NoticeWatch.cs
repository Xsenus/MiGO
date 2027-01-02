using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal enum NoticeCondition { Clear, Waiting, Unavailable }

// Keep state only for this process and this queue. A missed read breaks the
// sequence. Neither a failed read nor the first late sample means recovery.
internal sealed class NoticeObservations
{
    private NoticeDelays? published = new NoticeDelays();
    private NoticeDelays previous;

    internal (NoticeCondition? Delivery, NoticeCondition? FinalLease) Observe(NoticeDelays? sample)
    {
        if (sample is not { } current)
        {
            previous = default;
            if (published is null) return default;
            published = null;
            return (NoticeCondition.Unavailable, NoticeCondition.Unavailable);
        }

        var next = new NoticeDelays(previous.Delivery && current.Delivery,
                                    previous.FinalLease && current.FinalLease);
        previous = current;
        // After an outage, wait until we know the queue is clear or at least
        // one delay is confirmed. Do not clear the other category speculatively.
        if (published is null && next == default)
        {
            if (current != default) return default;
            published = current;
            return (NoticeCondition.Clear, NoticeCondition.Clear);
        }
        var prior = published.GetValueOrDefault();
        published = next;
        return (Change(prior.Delivery, next.Delivery), Change(prior.FinalLease, next.FinalLease));
    }

    private static NoticeCondition? Change(bool before, bool after) =>
        before == after ? null : after ? NoticeCondition.Waiting : NoticeCondition.Clear;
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
        NoticeDelays? delays;
        try { delays = await queue.ReadDelays(minutes, ct); }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            if (ct.IsCancellationRequested) return;
            delays = null;
        }

        var (delivery, final) = observations.Observe(delays);
        // A failed read affects both observations. Report the outage only once.
        if (delivery == NoticeCondition.Unavailable)
        {
            log.LogWarning("Local inbox delay check unavailable. Queue state is unknown.");
            return;
        }
        if (delivery == NoticeCondition.Clear && final == NoticeCondition.Clear)
        {
            log.LogWarning("Local inbox delay check recovered. No overdue deliveries or final leases.");
            return;
        }
        switch (delivery)
        {
            case NoticeCondition.Waiting:
                log.LogWarning("Local inbox work has waited at least {Minutes} min. Check the worker.", minutes);
                break;
            case NoticeCondition.Clear:
                log.LogWarning("Local inbox delivery delay cleared. No overdue work before the final attempt.");
                break;
        }
        switch (final)
        {
            case NoticeCondition.Waiting:
                log.LogWarning("Local inbox final lease expired at least {Minutes} min ago. Check the worker before manual review.", minutes);
                break;
            case NoticeCondition.Clear:
                log.LogWarning("Local inbox final lease delay cleared. Check exhausted jobs separately.");
                break;
        }
    }
}

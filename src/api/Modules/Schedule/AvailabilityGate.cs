namespace MiGO.Api.Modules.Schedule;

// Вход уже переведён в однозначные моменты. Рабочие сутки, DST, длительность и буфер задаёт другой слой.
internal readonly record struct ScheduleWindow(DateTimeOffset Start, DateTimeOffset End)
{
    internal bool Valid => Start < End;
    internal bool Covers(ScheduleWindow other) => Start <= other.Start && other.End <= End;
    internal bool Overlaps(ScheduleWindow other) => Start < other.End && other.Start < End;
}

internal readonly record struct CanonicalResource(Guid TenantId, Guid ResourceId)
{
    internal bool Valid => TenantId != Guid.Empty && ResourceId != Guid.Empty;
}

// Площадка выбрана доверенной стороной; каталог и прикладное право на объект проверяются до расчёта.
internal sealed record AvailabilityPolicy(
    Guid TenantId,
    Guid VenueId,
    ScheduleWindow Horizon,
    IReadOnlyList<ScheduleWindow> Openings,
    IReadOnlyList<ScheduleWindow> Breaks,
    IReadOnlyList<ScheduleWindow> ClosedExceptions)
{
    internal bool IsValidFor(CanonicalResource resource) =>
        resource.Valid && TenantId == resource.TenantId && VenueId != Guid.Empty && Horizon.Valid &&
        Openings is not null && Breaks is not null && ClosedExceptions is not null &&
        (long)Openings.Count + Breaks.Count + ClosedExceptions.Count <= ScheduleReadLimits.PolicyWindows &&
        Openings.All(window => window.Valid) && Breaks.All(window => window.Valid) &&
        ClosedExceptions.All(window => window.Valid);
}

internal enum LedgerFreshness { Unknown, Current, Stale }
internal enum LedgerSource { Booking = 1, Closure }
internal enum LedgerState { Held = 1, Confirmed, Blocked, Released }

internal sealed record LedgerEntry(
    CanonicalResource Resource,
    Guid VenueId,
    ScheduleWindow Window,
    LedgerSource Source,
    LedgerState State);

internal sealed record ResourceLedgerSnapshot(
    CanonicalResource Resource, ScheduleWindow CoveredWindow, LedgerFreshness Freshness, IReadOnlyList<LedgerEntry> Entries)
{
    internal bool IsCompleteFor(CanonicalResource resource, ScheduleWindow window) =>
        Resource == resource && CoveredWindow == window && Freshness == LedgerFreshness.Current &&
        Entries is not null && Entries.Count <= ScheduleReadLimits.LedgerEntries && Entries.All(entry =>
            entry is not null && entry.Resource == resource && entry.VenueId != Guid.Empty && entry.Window.Valid &&
            entry.Window.Overlaps(window) &&
            (entry.Source, entry.State) is
                (LedgerSource.Booking, LedgerState.Held or LedgerState.Confirmed or LedgerState.Released) or
                (LedgerSource.Closure, LedgerState.Blocked or LedgerState.Released));
}

internal interface ICanonicalLedgerReader
{
    // Пересечения с окном, без фильтра по площадке. take включает дополнительную строку для обнаружения переполнения.
    // Не выдаём усечённую выборку за Current с полным покрытием. Исход неизвестен — null/не Current.
    ValueTask<ResourceLedgerSnapshot?> ReadAsync(
        CanonicalResource resource, ScheduleWindow window, int take, CancellationToken cancellation);
}

internal enum AvailabilityDecision
{
    Unavailable,
    OutsideHorizon,
    ClosedException,
    OutsideHours,
    Break,
    Repair,
    Occupied,
    Eligible
}

internal sealed class AvailabilityGate(ICanonicalLedgerReader ledger)
{
    internal async ValueTask<AvailabilityDecision> EvaluateAsync(
        AvailabilityPolicy policy, CanonicalResource resource, ScheduleWindow window, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!window.Valid || !policy.IsValidFor(resource))
        {
            return AvailabilityDecision.Unavailable;
        }

        var preliminary = CheckPolicy(policy, window);
        if (preliminary != AvailabilityDecision.Eligible)
            return preliminary;

        ResourceLedgerSnapshot? snapshot;
        try
        {
            snapshot = await ledger.ReadAsync(resource, window, ScheduleReadLimits.LedgerEntries + 1, cancellation);
        }
        catch (TimeoutException)
        {
            cancellation.ThrowIfCancellationRequested();
            return AvailabilityDecision.Unavailable;
        }

        cancellation.ThrowIfCancellationRequested();
        if (snapshot?.IsCompleteFor(resource, window) != true)
        {
            return AvailabilityDecision.Unavailable;
        }

        return FromEntries(snapshot.Entries);
    }

    // Read once for the hull of in-policy games. An incomplete hull invalidates the whole
    // answer, even if the missing ledger rows might concern just one candidate.
    internal async ValueTask<int[]?> EligibleAsync(AvailabilityPolicy policy, CanonicalResource resource,
        ScheduleWindow[] candidates, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!policy.IsValidFor(resource) || candidates.Any(w => !w.Valid))
            return null;
        var indices = Enumerable.Range(0, candidates.Length)
            .Where(i => CheckPolicy(policy, candidates[i]) == AvailabilityDecision.Eligible).ToArray();
        if (indices.Length == 0)
            return [];
        var hull = new ScheduleWindow(indices.Min(i => candidates[i].Start), indices.Max(i => candidates[i].End));
        var snapshot = await ledger.ReadAsync(resource, hull, ScheduleReadLimits.LedgerEntries + 1, ct);
        ct.ThrowIfCancellationRequested();
        if (snapshot?.IsCompleteFor(resource, hull) != true)
            return null;
        return indices.Where(i => FromEntries(snapshot.Entries.Where(e => e.Window.Overlaps(candidates[i])))
            == AvailabilityDecision.Eligible).ToArray();
    }

    private static AvailabilityDecision CheckPolicy(AvailabilityPolicy policy, ScheduleWindow window)
    {
        if (!policy.Horizon.Covers(window))
        {
            return AvailabilityDecision.OutsideHorizon;
        }

        // Закрывающее исключение не превращается в разрешение открыть другой день или уже занятый ресурс.
        if (policy.ClosedExceptions.Any(interval => interval.Overlaps(window)))
        {
            return AvailabilityDecision.ClosedException;
        }

        if (!CoveredByOpenings(policy.Openings, window))
        {
            return AvailabilityDecision.OutsideHours;
        }

        if (policy.Breaks.Any(interval => interval.Overlaps(window)))
        {
            return AvailabilityDecision.Break;
        }

        return AvailabilityDecision.Eligible;
    }

    private static AvailabilityDecision FromEntries(IEnumerable<LedgerEntry> entries)
    {
        var decision = AvailabilityDecision.Eligible;
        foreach (var entry in entries)
        {
            if (entry.State == LedgerState.Released)
            {
                continue;
            }

            if (entry.Source == LedgerSource.Closure)
            {
                decision = AvailabilityDecision.Repair;
            }
            else if (decision == AvailabilityDecision.Eligible)
            {
                decision = AvailabilityDecision.Occupied;
            }
        }

        // Это предварительный допуск, не подтверждение брони. Реальная команда пересчитает состояние под блокировкой.
        return decision;
    }

    private static bool CoveredByOpenings(IReadOnlyList<ScheduleWindow> openings, ScheduleWindow window)
    {
        var coveredThrough = window.Start;
        foreach (var opening in openings.OrderBy(item => item.Start))
        {
            if (opening.Start > coveredThrough)
            {
                return false; // Разрыв нельзя закрыть суммой двух несмежных интервалов.
            }

            if (opening.End > coveredThrough)
            {
                coveredThrough = opening.End;
            }

            if (coveredThrough >= window.End)
            {
                return true;
            }
        }

        return false;
    }
}

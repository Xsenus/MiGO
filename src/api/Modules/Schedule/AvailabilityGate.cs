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
    IReadOnlyList<ScheduleWindow> ClosedExceptions);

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
    CanonicalResource Resource, LedgerFreshness Freshness, IReadOnlyList<LedgerEntry> Entries);

internal interface ICanonicalLedgerReader
{
    // Ни фильтра по площадке, ни отдельного источника ремонта. Исход неизвестен — null/не Current.
    ValueTask<ResourceLedgerSnapshot?> ReadAsync(CanonicalResource resource, ScheduleWindow window, CancellationToken cancellation);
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
        if (!resource.Valid || policy.TenantId != resource.TenantId || policy.VenueId == Guid.Empty ||
            !window.Valid || !policy.Horizon.Valid || !ValidWindows(policy.Openings) ||
            !ValidWindows(policy.Breaks) || !ValidWindows(policy.ClosedExceptions))
        {
            return AvailabilityDecision.Unavailable;
        }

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

        ResourceLedgerSnapshot? snapshot;
        try
        {
            snapshot = await ledger.ReadAsync(resource, window, cancellation);
        }
        catch (TimeoutException)
        {
            cancellation.ThrowIfCancellationRequested();
            return AvailabilityDecision.Unavailable;
        }

        cancellation.ThrowIfCancellationRequested();
        if (snapshot is not { Freshness: LedgerFreshness.Current, Entries: not null } || snapshot.Resource != resource)
        {
            return AvailabilityDecision.Unavailable;
        }

        var decision = AvailabilityDecision.Eligible;
        foreach (var entry in snapshot.Entries)
        {
            if (!ValidEntry(entry, resource))
            {
                return AvailabilityDecision.Unavailable;
            }

            if (entry.State == LedgerState.Released || !entry.Window.Overlaps(window))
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

    private static bool ValidWindows(IReadOnlyList<ScheduleWindow>? windows) =>
        windows is not null && windows.All(window => window.Valid);

    private static bool ValidEntry(LedgerEntry? entry, CanonicalResource resource) =>
        entry is not null && entry.Resource == resource && entry.VenueId != Guid.Empty && entry.Window.Valid &&
        (entry.Source, entry.State) is
            (LedgerSource.Booking, LedgerState.Held or LedgerState.Confirmed or LedgerState.Released) or
            (LedgerSource.Closure, LedgerState.Blocked or LedgerState.Released);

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

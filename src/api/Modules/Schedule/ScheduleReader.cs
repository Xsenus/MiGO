namespace MiGO.Api.Modules.Schedule;

internal static class ScheduleReadLimits
{
    // Пределы одного чтения, не длительность брони, не горизонт и не граница операционного дня.
    internal static readonly TimeSpan WindowSpan = TimeSpan.FromDays(7);
    internal const int PolicyWindows = 256;
    internal const int LedgerEntries = 256;
}

// Запрос не выбирает клуб. Разрешённая пара площадка–ресурс приходит от доверенной стороны.
internal readonly record struct ScheduleReadRequest(Guid VenueId, Guid ResourceId, ScheduleWindow Window);
internal sealed record ScheduleReadScope(CanonicalResource Resource, AvailabilityPolicy Policy);

internal enum ScheduleReadStatus { InvalidWindow, Unavailable, Found }
internal enum ScheduleSpanState { Closed, Busy, Open }
internal readonly record struct ScheduleSpan(ScheduleWindow Window, ScheduleSpanState State);
internal sealed record ScheduleReadResult(ScheduleReadStatus Status, IReadOnlyList<ScheduleSpan> Spans);

internal sealed class ScheduleReader(ICanonicalLedgerReader ledger)
{
    internal async ValueTask<ScheduleReadResult> ReadAsync(
        ScheduleReadScope? scope, ScheduleReadRequest request, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var window = request.Window;
        if (!window.Valid || window.End - window.Start > ScheduleReadLimits.WindowSpan)
        {
            return new(ScheduleReadStatus.InvalidWindow, []);
        }

        if (scope is not { Policy: not null } || scope.Resource.ResourceId != request.ResourceId ||
            scope.Policy.VenueId != request.VenueId || !scope.Policy.IsValidFor(scope.Resource) ||
            !scope.Policy.Horizon.Covers(window))
        {
            return new(ScheduleReadStatus.Unavailable, []);
        }

        ResourceLedgerSnapshot? snapshot;
        try
        {
            snapshot = await ledger.ReadAsync(scope.Resource, window, ScheduleReadLimits.LedgerEntries + 1, cancellation);
        }
        catch (TimeoutException)
        {
            cancellation.ThrowIfCancellationRequested();
            return new(ScheduleReadStatus.Unavailable, []);
        }

        cancellation.ThrowIfCancellationRequested();
        if (snapshot?.IsCompleteFor(scope.Resource, window) != true)
        {
            return new(ScheduleReadStatus.Unavailable, []);
        }

        // Без кеша даже для повторного запроса: источник один, снимок запрашивается заново.
        return new(ScheduleReadStatus.Found, Project(window, scope.Policy, snapshot.Entries));
    }

    private static IReadOnlyList<ScheduleSpan> Project(
        ScheduleWindow window, AvailabilityPolicy policy, IReadOnlyList<LedgerEntry> entries)
    {
        var start = window.Start.ToUniversalTime();
        var end = window.End.ToUniversalTime();
        var edges = new SortedDictionary<DateTimeOffset, Counts> { [start] = default, [end] = default };

        void Add(ScheduleWindow interval, Counts change)
        {
            if (!interval.Overlaps(window))
            {
                return;
            }

            var lo = interval.Start <= start ? start : interval.Start.ToUniversalTime();
            var hi = interval.End >= end ? end : interval.End.ToUniversalTime();
            edges[lo] = edges.GetValueOrDefault(lo).Plus(change);
            edges[hi] = edges.GetValueOrDefault(hi).Minus(change);
        }

        foreach (var opening in policy.Openings)
            Add(opening, new(1, 0, 0));
        foreach (var pause in policy.Breaks)
            Add(pause, new(0, 1, 0));
        foreach (var exception in policy.ClosedExceptions)
            Add(exception, new(0, 1, 0));
        foreach (var entry in entries)
        {
            if (entry.State != LedgerState.Released)
                Add(entry.Window, new(0, 0, 1));
        }

        var output = new List<ScheduleSpan>();
        var counts = default(Counts);
        var previous = start;
        foreach (var (point, change) in edges)
        {
            if (point > previous)
            {
                // Сначала отрезок слева, затем переход: конец исключён, смежность разрыва не создаёт.
                var state = counts.State;
                if (output.Count > 0 && output[^1].State == state)
                {
                    output[^1] = new(new(output[^1].Window.Start, point), state);
                }
                else
                {
                    output.Add(new(new(previous, point), state));
                }
            }

            counts = counts.Plus(change);
            previous = point;
        }

        // Детали источника, объект брони, клиент и площадка другой записи в выдачу не входят.
        return output.AsReadOnly();
    }

    private readonly record struct Counts(int Openings, int Closings, int Occupancy)
    {
        internal Counts Plus(Counts delta) =>
            new(Openings + delta.Openings, Closings + delta.Closings, Occupancy + delta.Occupancy);

        internal Counts Minus(Counts delta) =>
            new(Openings - delta.Openings, Closings - delta.Closings, Occupancy - delta.Occupancy);

        internal ScheduleSpanState State => Openings == 0 || Closings > 0 ? ScheduleSpanState.Closed :
            Occupancy > 0 ? ScheduleSpanState.Busy : ScheduleSpanState.Open;
    }
}

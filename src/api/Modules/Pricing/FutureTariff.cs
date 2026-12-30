using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Pricing;

// Internal server input, after resolving venue-local dates to unambiguous instants.
// The selected scope is checked against a separately authorized target at both steps.
internal readonly record struct RateChange(TariffScope Scope, long Revision, Guid VersionId,
    string Currency, HourlyRate Replacement);

internal sealed class FutureTariff
{
    internal TariffPublication Before { get; }
    internal TariffPublication After { get; }
    internal HourlyRate Replacement { get; }
    internal DateTimeOffset PreparedAt { get; }
    private readonly TimeProvider clock;

    private FutureTariff(TariffPublication before, TariffPublication after, HourlyRate replacement,
        DateTimeOffset preparedAt, TimeProvider clock) =>
        (Before, After, Replacement, PreparedAt, this.clock) = (before, after, replacement, preparedAt, clock);

    internal bool StillFuture()
    {
        var now = clock.GetUtcNow();
        return now >= PreparedAt && now < Replacement.Window.Start;
    }

    internal static FutureTariff? Prepare(TariffPublication before, RateChange request, TimeProvider clock)
    {
        if (before.Active is not { } current || before.Scope != request.Scope ||
            request.Revision != before.Revision || before.Revision == long.MaxValue ||
            current.Id != request.VersionId || current.Currency != request.Currency ||
            request.Replacement is not { Window.Valid: true, MinorUnitsPerHour: >= 0 })
            return null;

        var window = request.Replacement.Window;
        var start = window.Start.ToUniversalTime();
        var end = window.End.ToUniversalTime();
        var replacement = new HourlyRate(new(start, end), request.Replacement.MinorUnitsPerHour);
        var rates = new List<HourlyRate>();
        var covered = start;
        bool changed = false;
        foreach (var rate in current.Rates)
        {
            if (!rate.Window.Overlaps(window))
            {
                rates.Add(rate);
                continue;
            }

            // A reprice can cross contiguous bands, but must never add coverage.
            if (rate.Window.Start > covered)
                return null;
            if (rate.Window.Start < start)
                rates.Add(new(new(rate.Window.Start, start), rate.MinorUnitsPerHour));
            if (rate.Window.End > end)
                rates.Add(new(new(end, rate.Window.End), rate.MinorUnitsPerHour));
            changed |= rate.MinorUnitsPerHour != replacement.MinorUnitsPerHour;
            covered = rate.Window.End;
        }
        if (!changed || covered < end)
            return null;

        rates.Add(replacement);
        var version = TariffVersion.Create(before.Scope, Guid.NewGuid(), current.Currency, rates);
        // Null means invalid here. Never turn a failed split into a suspension.
        if (version is null || TariffPublication.Create(before.Scope, before.Revision + 1, version) is not { } after)
            return null;
        var now = clock.GetUtcNow();
        return now != default && now < start ? new(before, after, replacement, now, clock) : null;
    }
}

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
    internal IReadOnlyList<HourlyRate> Replacements { get; }
    internal IReadOnlyList<ScheduleWindow> LocalWindows { get; }
    internal DateTimeOffset PreparedAt { get; }
    internal TimeProvider Clock { get; }

    private FutureTariff(TariffPublication before, TariffPublication after, HourlyRate[] replacements,
        ScheduleWindow[] localWindows, DateTimeOffset preparedAt, TimeProvider clock)
    {
        Before = before;
        After = after;
        Replacements = Array.AsReadOnly(replacements);
        LocalWindows = Array.AsReadOnly(localWindows);
        PreparedAt = preparedAt;
        Clock = clock;
    }

    // Changes are ordered by instant, irrespective of the order of the draft or a repeated wall hour.
    internal bool StillFuture(DateTimeOffset now) => now >= PreparedAt && now < Replacements[0].Window.Start;

    internal static FutureTariff? Prepare(TariffPublication before, ReadOnlySpan<RateChange> requests, TimeProvider clock)
    {
        if (before.Active is not { } current || before.Revision == long.MaxValue ||
            requests.Length is 0 or > TariffVersion.MaxRates)
            return null;

        var edits = new HourlyRate[requests.Length];
        for (var i = 0; i < edits.Length; ++i)
        {
            var request = requests[i];
            if (request.Scope != before.Scope || request.Revision != before.Revision ||
                request.VersionId != current.Id || request.Currency != current.Currency ||
                request.Replacement is not { Window.Valid: true, MinorUnitsPerHour: >= 0 })
                return null;
            edits[i] = request.Replacement;
        }

        Array.Sort(edits, (a, b) => a.Window.Start.CompareTo(b.Window.Start));
        var local = new ScheduleWindow[edits.Length];
        for (var i = 0; i < edits.Length; ++i)
        {
            var window = local[i] = edits[i].Window;
            if (i > 0 && local[i - 1].End > window.Start) return null;
            edits[i] = new(new(window.Start.ToUniversalTime(), window.End.ToUniversalTime()), edits[i].MinorUnitsPerHour);
        }

        var rates = Replace(current.Rates, edits);
        // Only the final plan must fit. Never expose a partial revision or turn a failed split into a suspension.
        if (rates is null ||
            TariffVersion.Create(before.Scope, Guid.NewGuid(), current.Currency, rates) is not { } version ||
            TariffPublication.Create(before.Scope, before.Revision + 1, version) is not { } after)
            return null;
        var now = clock.GetUtcNow();
        return now != default && now < edits[0].Window.Start ? new(before, after, edits, local, now, clock) : null;
    }

    private static List<HourlyRate>? Replace(IReadOnlyList<HourlyRate> original, HourlyRate[] edits)
    {
        var result = new List<HourlyRate>();
        var index = 0;
        HourlyRate? Next() => index < original.Count ? original[index++] : null;

        // Walk both sequences once. A suffix left by an edit can be split again by the next one.
        var remaining = Next();
        foreach (var edit in edits)
        {
            var start = edit.Window.Start;
            var end = edit.Window.End;
            while (remaining is { } earlier && earlier.Window.End <= start)
            {
                result.Add(earlier);
                remaining = Next();
            }
            if (remaining is not { } first || first.Window.Start > start) return null;
            if (first.Window.Start < start)
                result.Add(new(new(first.Window.Start, start), first.MinorUnitsPerHour));

            var covered = start;
            var changed = false;
            while (covered < end)
            {
                if (remaining is not { } part || part.Window.Start > covered) return null;
                changed |= part.MinorUnitsPerHour != edit.MinorUnitsPerHour;
                covered = part.Window.End;
                remaining = covered > end ? new HourlyRate(new(end, covered), part.MinorUnitsPerHour) : Next();
            }
            if (!changed) return null;
            result.Add(edit);
        }
        while (remaining is { } tail)
        {
            result.Add(tail);
            remaining = Next();
        }
        return result;
    }
}

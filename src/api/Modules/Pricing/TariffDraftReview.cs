using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Pricing;

// Each conflict identifies the requested local window (including its two offsets).
// A missing current rate is distinct from a rate of zero.
internal sealed record TariffDraftConflict(HourlyRate Requested, long FirstChangedRevision,
    TariffResult Original, TariffResult Current);

internal sealed record TariffDraftReview(long OriginalRevision, long CurrentRevision,
    IReadOnlyList<TariffDraftConflict> Conflicts, VenueTariffEditor.Draft? Preview)
{
    internal static IReadOnlyList<TariffDraftConflict>? Check(VenueTariffEditor.Draft draft,
        IReadOnlyList<TariffPublication> entries, CancellationToken ct)
    {
        var before = draft.Before;
        // A local publisher supplies a complete immutable journal starting at 1.
        if (before.Revision >= entries.Count || before.Active is not { } original ||
            !ReferenceEquals(before, entries[(int)before.Revision - 1]))
            return null;

        var changed = new long[draft.Replacements.Count];
        for (var revision = (int)before.Revision; revision < entries.Count; revision++)
        {
            ct.ThrowIfCancellationRequested();
            var publication = entries[revision];
            if (publication.Scope != before.Scope || publication.Revision != revision + 1 ||
                publication.Active is not { } next || next.Currency != original.Currency)
                return null;
            // Compare every intervening version, even if a later one restores the old rates.
            int left = 0, right = 0;
            for (var i = 0; i < changed.Length; i++)
                if (changed[i] == 0 && !SameSlices(draft.LocalWindows[i], original.Rates, next.Rates,
                        ref left, ref right))
                    changed[i] = publication.Revision;
        }

        var conflicts = new List<TariffDraftConflict>();
        for (var i = 0; i < changed.Length; i++)
        {
            if (changed[i] == 0) continue;
            ct.ThrowIfCancellationRequested();
            var window = draft.LocalWindows[i];
            conflicts.Add(new(new(window, draft.Replacements[i].MinorUnitsPerHour), changed[i],
                TariffCalculator.Calculate(before.Scope, original, window),
                TariffCalculator.Calculate(before.Scope, entries[^1].Active, window)));
        }
        return conflicts.AsReadOnly();
    }

    // Ordered, disjoint draft windows let both cursors advance monotonically within
    // one publication. A boundary outside the window must not count as a conflict.
    private static bool SameSlices(ScheduleWindow window, IReadOnlyList<HourlyRate> original,
        IReadOnlyList<HourlyRate> next, ref int left, ref int right)
    {
        var cursor = window.Start;
        while (cursor < window.End)
        {
            while (left < original.Count && original[left].Window.End <= cursor) left++;
            while (right < next.Count && next[right].Window.End <= cursor) right++;
            if (left == original.Count || right == next.Count) return false;
            var a = original[left];
            var b = next[right];
            if (a.Window.Start > cursor || b.Window.Start > cursor ||
                a.MinorUnitsPerHour != b.MinorUnitsPerHour) return false;
            var endA = a.Window.End < window.End ? a.Window.End : window.End;
            var endB = b.Window.End < window.End ? b.Window.End : window.End;
            if (endA != endB) return false;
            cursor = endA;
        }
        return true;
    }
}

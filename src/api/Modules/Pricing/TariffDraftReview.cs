using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Pricing;

// Each conflict identifies the requested local window (including its two offsets).
// A missing current rate is distinct from a rate of zero.
internal sealed record TariffDraftConflict(int Row, HourlyRate Requested, long FirstChangedRevision,
    TariffResult Original, TariffResult Current);

internal enum TariffConflictChoice { KeepPublished = 1, UseRequested = 2 }
internal readonly record struct TariffConflictDecision(TariffDraftConflict Conflict, TariffConflictChoice Choice);
internal sealed record TariffDraftResolution(long CurrentRevision, int KeptPublished, VenueTariffEditor.Draft? Preview);

// Only this scan can issue the conflict rows. Decisions belong to one review, not
// to a row number that could refer to a different draft or a repeated wall hour.
internal sealed class TariffDraftReview
{
    private readonly IReadOnlyList<TariffPublication> entries;
    internal VenueTariffEditor.Draft Original { get; }
    internal long OriginalRevision => Original.Before.Revision;
    internal long CurrentRevision => entries[^1].Revision;
    internal IReadOnlyList<TariffDraftConflict> Conflicts { get; }
    internal VenueTariffEditor.Draft? Preview { get; }

    private TariffDraftReview(VenueTariffEditor.Draft original, IReadOnlyList<TariffPublication> history,
        IReadOnlyList<TariffDraftConflict> conflicts, VenueTariffEditor.Draft? preview) =>
        (Original, entries, Conflicts, Preview) = (original, history, conflicts, preview);

    internal static TariffDraftReview? Check(VenueTariffEditor.Draft draft, IReadOnlyList<TariffPublication> entries,
        Func<RateChange[], VenueTariffEditor.Draft?> prepare, CancellationToken ct)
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
            // History corrections omit stretches already matching the selected rate.
            // If one of them changes there is no editable row to resolve. Rebuild the
            // comparison from the current journal to include the new difference.
            if (draft.HistoryWindow is { } range &&
                !SameRetainedRates(range, draft.LocalWindows, original.Rates, next.Rates)) return null;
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
            conflicts.Add(new(i + 1, new(window, draft.Replacements[i].MinorUnitsPerHour), changed[i],
                TariffCalculator.Calculate(before.Scope, original, window),
                TariffCalculator.Calculate(before.Scope, entries[^1].Active, window)));
        }
        VenueTariffEditor.Draft? preview = null;
        if (conflicts.Count == 0)
        {
            preview = prepare(Changes(draft, entries[^1], []));
            if (preview is null || !ReferenceEquals(preview.Before, entries[^1])) return null;
        }
        return new(draft, entries, conflicts.AsReadOnly(), preview);
    }

    internal RateChange[]? Resolve(IReadOnlyList<TariffPublication> current,
        ReadOnlySpan<TariffConflictDecision> decisions)
    {
        if (!ReferenceEquals(entries, current) || Conflicts.Count == 0 || decisions.Length != Conflicts.Count)
            return null;
        var pending = new HashSet<TariffDraftConflict>(Conflicts, ReferenceEqualityComparer.Instance);
        var keep = new HashSet<int>();
        foreach (var decision in decisions)
        {
            if (!pending.Remove(decision.Conflict)) return null;
            switch (decision.Choice)
            {
                case TariffConflictChoice.KeepPublished: keep.Add(decision.Conflict.Row); break;
                case TariffConflictChoice.UseRequested: break;
                default: return null;
            }
        }
        return Changes(Original, entries[^1], keep);
    }

    // Keep an entire published interval by omitting the corresponding edit. Never
    // copy rates from a caller, infer a partial interval, or lose the local offsets.
    private static RateChange[] Changes(VenueTariffEditor.Draft draft, TariffPublication head, HashSet<int> keep)
    {
        var active = head.Active!;
        var changes = new RateChange[draft.Replacements.Count - keep.Count];
        var index = 0;
        for (var i = 0; i < draft.Replacements.Count; i++)
            if (!keep.Contains(i + 1))
                changes[index++] = new(head.Scope, head.Revision, active.Id, active.Currency,
                    new(draft.LocalWindows[i], draft.Replacements[i].MinorUnitsPerHour));
        return changes;
    }

    private static bool SameRetainedRates(ScheduleWindow range, IReadOnlyList<ScheduleWindow> edits,
        IReadOnlyList<HourlyRate> original, IReadOnlyList<HourlyRate> next)
    {
        int left = 0, right = 0;
        var start = range.Start;
        foreach (var edit in edits)
        {
            if (start < edit.Start && !SameSlices(new(start, edit.Start), original, next, ref left, ref right))
                return false;
            start = edit.End;
        }
        return start == range.End || SameSlices(new(start, range.End), original, next, ref left, ref right);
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

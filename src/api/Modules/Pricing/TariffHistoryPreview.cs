using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Pricing;

// All three amounts describe the requested playing time, before any booking discount.
internal sealed record TariffHistoryPreview(long FromRevision, ScheduleWindow Window, TariffAmount Historical,
    TariffAmount Current, TariffAmount Proposed, VenueTariffEditor.Draft Preview);

internal sealed partial class VenueTariffEditor
{
    // The operator selects an edition and a future local interval in an already displayed journal.
    // Only the publisher's immutable entries supply amounts. Confirmation uses the ordinary draft path.
    internal TariffHistoryPreview? PreviewFromHistory(TariffOperator staff, PublishedRates displayed,
        long revision, ScheduleWindow window, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        VenueTariffAccess? policy;
        lock (gate) policy = current;
        if (policy is null || !window.Valid || InspectPublished(staff) is not { } view ||
            view != displayed || view.PolicyRevision != policy.Revision ||
            !ReferenceEquals(view.Entries, displayed.Entries) || revision < 1 || revision >= view.Entries.Count ||
            view.Entries[(int)revision - 1].Active is not { } prior || view.Entries[^1].Active is not { } live)
            return null;

        // A suspension or currency change breaks continuity even when later reversed.
        for (var index = (int)revision; index < view.Entries.Count; index++)
            if (view.Entries[index].Active?.Currency != prior.Currency) return null;

        if (TariffCalculator.Calculate(view.Scope, prior, window).Amount is not { } historical ||
            TariffCalculator.Calculate(view.Scope, live, window).Amount is not { } currentPrice ||
            ChangesFromHistory(view.Entries[^1], historical, currentPrice, policy.Zone, ct) is not { Length: > 0 } changes ||
            PrepareRates(staff, changes, window) is not { } draft ||
            !ReferenceEquals(draft.Before, view.Entries[^1]) ||
            TariffCalculator.Calculate(view.Scope, draft.After.Active, window).Amount is not { } proposed ||
            proposed.MinorUnits != historical.MinorUnits ||
            !draft.Matches(policy, staff) || !ReferenceEquals(InspectDraft(staff, draft), view.Entries))
            return null;
        ct.ThrowIfCancellationRequested();
        return new(revision, window, historical, currentPrice, proposed, draft);
    }

    // Both calculations fully cover the same interval. Walk their ordered slices together.
    // Keep matching stretches untouched. Coalesce only inside the same historical slice.
    private static RateChange[]? ChangesFromHistory(TariffPublication head, TariffAmount historical,
        TariffAmount currentPrice, TimeZoneInfo zone, CancellationToken ct)
    {
        var changes = new List<RateChange>();
        var index = 0;
        DateTimeOffset Local(DateTimeOffset time) => time.ToOffset(zone.GetUtcOffset(time));
        try
        {
            foreach (var rate in historical.Slices)
            {
                ct.ThrowIfCancellationRequested();
                DateTimeOffset? start = null;
                var cursor = rate.Window.Start;
                while (cursor < rate.Window.End)
                {
                    var active = currentPrice.Slices[index];
                    var end = active.Window.End < rate.Window.End ? active.Window.End : rate.Window.End;
                    var different = active.MinorUnitsPerHour != rate.MinorUnitsPerHour;
                    if (different) start ??= cursor;
                    if (start is { } from && (!different || end == rate.Window.End))
                    {
                        if (changes.Count == TariffVersion.MaxRates) return null;
                        var local = new ScheduleWindow(Local(from), Local(different ? end : cursor));
                        changes.Add(new(head.Scope, head.Revision, currentPrice.VersionId, currentPrice.Currency,
                            new(local, rate.MinorUnitsPerHour)));
                        start = null;
                    }
                    if (end == active.Window.End) index++;
                    cursor = end;
                }
            }
        }
        catch (ArgumentOutOfRangeException) { return null; }
        return [.. changes];
    }
}

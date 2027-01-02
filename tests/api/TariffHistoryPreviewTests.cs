using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class VenueTariffEditorTests
{
    [Fact]
    public void AnEditedRowStillOffersBothDecisionsAndKeepsTheOriginalTimeLimit()
    {
        var (shared, rates, log) = WithHistory();
        var range = new ScheduleWindow(Spring.Start.AddDays(-1), Later().Replacement.Window.End);
        var first = shared.Publish(admin, shared.PreviewRates(admin, [change, Later()])!)!;
        var draft = shared.PreviewFromHistory(owner, shared.InspectPublished(owner)!, 1, range)!.Preview;
        var competing = Later(1500) with { Revision = 2, VersionId = first.Active!.Id };
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, competing)!));
        var review = shared.ReviewChanges(owner, draft)!;
        var conflict = Assert.Single(review.Conflicts);
        Assert.Equal(2, conflict.Row);
        var kept = shared.ResolveChanges(owner, review, [new(conflict, TariffConflictChoice.KeepPublished)])!.Preview!;
        var restored = shared.ResolveChanges(owner, review, [new(conflict, TariffConflictChoice.UseRequested)])!.Preview!;
        Assert.Single(kept.Replacements);
        Assert.Equal(2, restored.Replacements.Count);
        Assert.Equal(1500, TariffCalculator.Calculate(Target, kept.After.Active, Later().Replacement.Window).Amount!.MinorUnits);
        Assert.Equal(1200, TariffCalculator.Calculate(Target, restored.After.Active, Later().Replacement.Window).Amount!.MinorUnits);
        clock.Now = range.Start;
        Assert.Null(shared.Publish(owner, kept));
        Assert.Null(shared.Publish(owner, restored));
        Assert.Equal(3, rates.Read(Target)!.Revision);
        Assert.Equal(2, Rows(A, log).Length);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(20, 2)]
    [InlineData(50, 3)]
    public void ChangesToAnInitiallyMatchingStretchRequireANewHistoryComparison(int offset, int rows)
    {
        var (shared, rates, log) = WithHistory();
        var start = Later().Replacement.Window.Start;
        ScheduleWindow Minutes(int minute) => new(start.AddMinutes(minute), start.AddMinutes(minute + 10));
        var changed = shared.Publish(admin, shared.PreviewRates(admin, [
            change with { Replacement = new(Minutes(10), 0) },
            change with { Replacement = new(Minutes(35), 2400) }])!)!;
        var range = new ScheduleWindow(start, start.AddHours(1));
        var draft = shared.PreviewFromHistory(owner, shared.InspectPublished(owner)!, 1, range)!.Preview;
        Assert.Equal(2, draft.Replacements.Count);
        var request = new RateChange(Target, 2, changed.Active!.Id, "XXX", new(Minutes(offset), 900));
        var next = shared.Publish(admin, shared.Preview(admin, request)!)!;
        Assert.Null(shared.Publish(owner, draft));
        Assert.Null(shared.ReviewChanges(owner, draft));
        var fresh = shared.PreviewFromHistory(owner, shared.InspectPublished(owner)!, 1, range)!;
        Assert.Equal(rows, fresh.Preview.Replacements.Count);
        Assert.Contains(fresh.Preview.LocalWindows, window => window.Covers(Minutes(offset)));
        Assert.Equal(30, fresh.Preview.LocalWindows.Sum(window => (window.End - window.Start).TotalMinutes));
        Assert.Equal(1200, fresh.Proposed.MinorUnits);
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, request with {
            Revision = 3, VersionId = next.Active!.Id, Replacement = new(Minutes(offset), 1200) })!));
        Assert.Null(shared.ReviewChanges(owner, draft));
        Assert.Equal(4, rates.Read(Target)!.Revision);
        Assert.Equal(3, Rows(A, log).Length);
    }

    [Theory]
    [InlineData("role")]
    [InlineData("session")]
    [InlineData("publication")]
    public void RecheckHistoryWhenThePlanOrGrantChangesDuringCalculation(string mutation)
    {
        var (shared, rates, log) = WithHistory();
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, change)!));
        var displayed = shared.InspectPublished(owner)!;
        var samples = 0;
        clock.Sample = () =>
        {
            if (++samples != 3) return;
            if (mutation == "session") sessions.RevokeSession(owner.Session.SessionId);
            else if (mutation == "role") Assert.True(shared.TryRefresh(access with { Revision = 2, Editors = [] }));
            else Assert.True(rates.TryPublish(Target, 2, null));
        };
        try { Assert.Null(shared.PreviewFromHistory(owner, displayed, 1, Spring)); }
        finally { clock.Sample = null; }
        Assert.True(samples >= 3);
        Assert.Equal(mutation == "publication" ? 3 : 2, rates.Read(Target)!.Revision);
        Assert.Single(Rows(A, log));
        Assert.Empty(Rows(B, log));
    }

    [Fact]
    public void AllFourQuarterPatternsRestoreEachDifferentMinuteAndLeaveItsNeighborsAlone()
    {
        // Use differently partitioned plans and a selection that clips both outer quarters.
        var start = Later().Replacement.Window.Start;
        ScheduleWindow Minutes(int from, int to) => new(start.AddMinutes(from), start.AddMinutes(to));
        static long Rate(int pattern, int minute) => (pattern & 1 << (minute / 15)) == 0 ? 0 : 2400;
        TariffVersion PlanFor(int pattern)
        {
            var rows = new List<HourlyRate>();
            var from = 0;
            for (var to = 15; to <= 60; to += 15)
            {
                if (to < 60 && Rate(pattern, from) == Rate(pattern, to)) continue;
                rows.Add(new(Minutes(from, to), Rate(pattern, from)));
                from = to;
            }
            return TariffVersion.Create(Target, Guid.NewGuid(), "XXX", rows)!;
        }

        for (var old = 0; old < 16; old++)
        for (var active = 0; active < 16; active++)
        {
            var rates = new TariffSource([PlanFor(old)], archiveCapacity: 3);
            Assert.True(rates.TryPublish(Target, 1, PlanFor(active)));
            var shared = new VenueTariffEditor(Target, rates, sessions, audit);
            Assert.True(shared.TryRefresh(access));
            var result = shared.PreviewFromHistory(owner, shared.InspectPublished(owner)!, 1, Minutes(4, 56));
            if (old == active) { Assert.Null(result); continue; }
            var plan = Assert.IsType<TariffHistoryPreview>(result).Preview.After.Active!;
            for (var minute = 0; minute < 60; minute++)
            {
                var price = TariffCalculator.Calculate(Target, plan, Minutes(minute, minute + 1)).Amount!;
                Assert.Equal(Rate(minute is >= 4 and < 56 ? old : active, minute), Assert.Single(price.Slices).MinorUnitsPerHour);
            }
            Assert.Equal(2, rates.Read(Target)!.Revision);
        }
        Assert.Empty(Rows(A));
    }

    [Fact]
    public void ReapplyOnlyTheFutureSelectionFromHistoryAfterExplicitConfirmation()
    {
        var (shared, rates, log) = WithHistory();
        var published = shared.Publish(admin, shared.PreviewRates(admin, [Later(), change])!)!;
        var displayed = shared.InspectPublished(owner)!;
        var archive = rates.Capture(Target)!;
        var window = new ScheduleWindow(Spring.Start.AddMinutes(15), Spring.End.AddMinutes(-15));
        var review = Assert.IsType<TariffHistoryPreview>(shared.PreviewFromHistory(owner, displayed, 1, window));
        Assert.Equal(1, review.FromRevision);
        Assert.Equal(975, review.Current.MinorUnits);
        Assert.Equal(600, review.Historical.MinorUnits);
        Assert.Equal(600, review.Proposed.MinorUnits);
        Assert.NotEqual(review.Proposed.VersionId, review.Historical.VersionId);
        Assert.NotEqual(review.Proposed.VersionId, review.Current.VersionId);
        var draft = review.Preview;
        Assert.Same(published, draft.Before);
        var local = Assert.Single(draft.LocalWindows);
        Assert.True(local.Start.EqualsExact(window.Start) && local.End.EqualsExact(window.End));
        Assert.Equal(archive.Contents, rates.Capture(Target)!.Contents);
        Assert.Null(shared.Publish(anotherSession, draft));
        Assert.Null(shared.Publish(admin, draft));
        using (rates.TryPin(published.Active!)!) Assert.Null(shared.Publish(owner, draft));
        Assert.Single(Rows(A, log));
        Assert.Same(draft.After, shared.Publish(owner, draft));
        Assert.Same(draft.After, shared.Publish(owner, draft));
        var latest = rates.Read(Target)!;
        Assert.Equal(3, latest.Revision);
        Assert.Equal([1950L, 1200L, 1950L], TariffCalculator.Calculate(Target, latest.Active, Spring)
            .Amount!.Slices.Select(x => x.MinorUnitsPerHour).ToArray());
        Assert.Equal(900, TariffCalculator.Calculate(Target, latest.Active, Later().Replacement.Window).Amount!.MinorUnits);
        Assert.Equal(2, Rows(A, log).Length);
        Assert.Null(shared.PreviewFromHistory(owner, displayed, 1, window));
        Assert.Null(shared.PreviewFromHistory(owner, shared.InspectPublished(owner)!, 1, window));
        var saved = rates.Capture(Target)!;
        var history = TariffArchive.Restore(Target, saved.Manifest, saved.Contents)!;
        Assert.Equal(1950, TariffCalculator.Calculate(Target, history.Publications[1].Active, Spring).Amount!.MinorUnits);
        Assert.Equal(1575, TariffCalculator.Calculate(Target, history.Publications[2].Active, Spring).Amount!.MinorUnits);
        Assert.Equal(1, rates.Read(Other)!.Revision);
        Assert.Empty(Rows(B, log));
    }

    [Fact]
    public void MatchingTotalCanHideFreeAndPaidIntervalsAcrossTheRepeatedLocalHour()
    {
        var (shared, rates, log) = WithHistory();
        var first = new DateTimeOffset(2024, 10, 27, 2, 0, 0, TimeSpan.FromHours(2));
        var second = first.AddHours(1).ToOffset(TimeSpan.FromHours(1));
        var end = second.AddHours(1);
        var window = new ScheduleWindow(first, end);
        var original = shared.PreviewRates(owner, [
            change with { Replacement = new(new(first, second), 0) },
            change with { Replacement = new(new(second, end), 2400) }])!;
        var secondEdition = shared.Publish(owner, original)!;
        var flat = change with { Revision = 2, VersionId = secondEdition.Active!.Id, Replacement = new(window, 1200) };
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, flat)!));
        var displayed = shared.InspectPublished(admin)!;
        var comparison = shared.PreviewFromHistory(admin, displayed, 2, window)!;
        Assert.Equal(2400, comparison.Current.MinorUnits);
        Assert.Equal(comparison.Historical.MinorUnits, comparison.Proposed.MinorUnits);
        Assert.Equal(2400, comparison.Proposed.MinorUnits);
        Assert.Equal([0L, 2400L], comparison.Proposed.Slices.Select(x => x.MinorUnitsPerHour).ToArray());
        Assert.True(comparison.Preview.LocalWindows[0].Start.EqualsExact(first));
        Assert.True(comparison.Preview.LocalWindows[0].End.EqualsExact(second));
        Assert.True(comparison.Preview.LocalWindows[1].Start.EqualsExact(second));
        Assert.Null(shared.PreviewFromHistory(admin, displayed, 2, new(first.ToUniversalTime(), end)));
        Assert.NotNull(shared.Publish(admin, comparison.Preview));
        Assert.Equal(4, rates.Read(Target)!.Revision);
        Assert.Equal(3, Rows(A, log).Length);
    }

    [Fact]
    public void PreserveIdenticalStretchesAndCombineDifferentAdjacentPricesOnlyWithinTheOldRate()
    {
        var (shared, rates, log) = WithHistory();
        var start = Spring.Start;
        var parts = new long[] { 2000, 3000, 1200, 1200, 0, 300 };
        var version = TariffVersion.Create(Target, Guid.NewGuid(), "XXX", parts.Select((price, i) =>
            new HourlyRate(new(start.AddMinutes(10 * i), start.AddMinutes(10 * (i + 1))), price)).ToArray());
        Assert.True(rates.TryPublish(Target, 1, version));
        var view = shared.InspectPublished(owner)!;
        var result = shared.PreviewFromHistory(owner, view, 1, Spring)!;
        var edits = result.Preview.LocalWindows;
        Assert.Equal(2, edits.Count);
        Assert.Equal(start.AddMinutes(20), edits[0].End);
        Assert.Equal(start.AddMinutes(40), edits[1].Start);
        Assert.True(edits[1].Start.EqualsExact(Spring.End.AddMinutes(-20)));
        Assert.Equal(1200, result.Proposed.MinorUnits);
        Assert.Equal(4, result.Proposed.Slices.Count);
        Assert.Equal(result.Current.Slices[2], result.Proposed.Slices[1]);
        Assert.Equal(result.Current.Slices[3], result.Proposed.Slices[2]);
        Assert.Equal(2, rates.Read(Target)!.Revision);
        Assert.Empty(Rows(A, log));
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("pause")]
    [InlineData("currency")]
    [InlineData("old gap")]
    [InlineData("overflow")]
    public void DoNotCopyPartialOrDiscontinuousHistory(string reason)
    {
        var (shared, rates, log) = WithHistory();
        TariffVersion Version(string currency, ScheduleWindow window, long amount) =>
            TariffVersion.Create(Target, Guid.NewGuid(), currency, [new(window, amount)])!;
        var half = new ScheduleWindow(Spring.Start, Spring.Start.AddMinutes(30));
        var extended = new ScheduleWindow(Spring.Start, Spring.End.AddHours(1));
        var middle = reason switch
        {
            "pause" => null,
            "currency" => Version("YYY", extended, 700),
            "old gap" => Version("XXX", half, 700),
            _ => Version("XXX", extended, 700)
        };
        Assert.True(rates.TryPublish(Target, 1, middle));
        Assert.True(rates.TryPublish(Target, 2, Version("XXX", reason == "gap" ? half : extended,
            reason == "overflow" ? long.MaxValue : 800)));
        var displayed = shared.InspectPublished(owner)!;
        Assert.Null(shared.PreviewFromHistory(owner, displayed, reason == "old gap" ? 2 : 1, extended));
        Assert.Equal(3, rates.Read(Target)!.Revision);
        Assert.Empty(Rows(A, log));
    }

    [Fact]
    public void CheckTheDisplayedJournalAndCurrentEditorGrantBeforeAndAfterPreview()
    {
        var (shared, rates, log) = WithHistory();
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, change)!));
        var displayed = shared.InspectPublished(owner)!;
        foreach (var revision in new long[] { long.MinValue, 0, 2, 3, long.MaxValue })
            Assert.Null(shared.PreviewFromHistory(owner, displayed, revision, Spring));
        foreach (var other in new[] { displayed with { Scope = Other }, displayed with { PolicyRevision = 42 },
            displayed with { Entries = displayed.Entries.ToArray() }, displayed with { ZoneId = "UTC" } })
            Assert.Null(shared.PreviewFromHistory(owner, other, 1, Spring));
        Assert.Null(shared.PreviewFromHistory(otherOwner, displayed, 1, Spring));
        Assert.Null(shared.PreviewFromHistory(owner with { SelectedVenue = default }, displayed, 1, Spring));
        Assert.ThrowsAny<OperationCanceledException>(() => shared.PreviewFromHistory(owner, displayed, 1, Spring, new(true)));
        var initial = shared.PreviewFromHistory(admin, displayed, 1, Spring)!;
        Assert.True(shared.TryRefresh(access with { Revision = 2 }));
        Assert.Null(shared.Publish(admin, initial.Preview));
        Assert.Null(shared.PreviewFromHistory(owner, displayed, 1, Spring));
        var latest = shared.InspectPublished(owner)!;
        Assert.Null(shared.PreviewFromHistory(admin, latest, 1, Spring));
        Assert.NotNull(shared.PreviewFromHistory(owner, latest, 1, Spring));
        sessions.RevokeSession(owner.Session.SessionId);
        Assert.Null(shared.PreviewFromHistory(owner, latest, 1, Spring));
        Assert.Equal(2, rates.Read(Target)!.Revision);
        Assert.Single(Rows(A, log));
        Assert.Empty(Rows(B, log));
    }

    [Fact]
    public void TheWholeRangeMustStillBeFutureEvenAfterAnUnrelatedPublicationAndReview()
    {
        var (shared, rates, log) = WithHistory();
        var current = shared.Publish(admin, shared.Preview(admin, change)!)!;
        var range = new ScheduleWindow(Spring.Start.AddDays(-1), Spring.End);
        var initial = shared.PreviewFromHistory(owner, shared.InspectPublished(owner)!, 1, range)!;
        Assert.Equal(Spring, Assert.Single(initial.Preview.LocalWindows));
        var later = Later() with { Revision = 2, VersionId = current.Active!.Id };
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, later)!));
        Assert.Null(shared.Publish(owner, initial.Preview));
        var reviewed = shared.ReviewChanges(owner, initial.Preview)!.Preview!;
        Assert.NotNull(shared.InspectDraft(owner, reviewed));
        clock.Now = range.Start;
        Assert.Null(shared.InspectDraft(owner, reviewed));
        Assert.Null(shared.Publish(owner, reviewed));
        Assert.Null(shared.PreviewFromHistory(owner, shared.InspectPublished(owner)!, 1, range));
        Assert.Equal(3, rates.Read(Target)!.Revision);
        Assert.Equal(2, Rows(A, log).Length);
    }
}

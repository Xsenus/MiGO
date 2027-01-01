using MiGO.Api.Modules.Operations;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class VenueTariffEditorTests
{
    private (VenueTariffEditor Editor, TariffSource Rates, StandAuditJournal Log) WithHistory()
    {
        var rates = new TariffSource([source.Read(Target)!.Active!, source.Read(Other)!.Active!], archiveCapacity: 8);
        var log = new StandAuditJournal([A, B], clock, 8, 4096);
        var shared = new VenueTariffEditor(Target, rates, sessions, log);
        Assert.True(shared.TryRefresh(access with { AdminEdit = true }));
        return (shared, rates, log);
    }

    [Fact]
    public void AdjacentChangesRequireANewPreviewAndExactlyOneExplicitPublication()
    {
        var (shared, rates, log) = WithHistory();
        var next = change with { Replacement = new(new(Spring.End, Spring.End.AddMinutes(30)), 3000) };
        var draft = shared.PreviewRates(admin, [Later(0), change])!;
        Assert.Null(shared.ReviewChanges(admin, draft));
        var winning = shared.Preview(colleague, next)!;
        Assert.NotNull(shared.Publish(colleague, winning));
        Assert.Null(shared.ReviewChanges(colleague, winning));
        Assert.Null(shared.Publish(admin, draft));
        var snapshot = rates.Capture(Target)!;
        var review = Assert.IsType<TariffDraftReview>(shared.ReviewChanges(admin, draft));
        Assert.Equal(1, review.OriginalRevision);
        Assert.Equal(2, review.CurrentRevision);
        Assert.Empty(review.Conflicts);
        var preview = Assert.IsType<VenueTariffEditor.Draft>(review.Preview);
        Assert.Same(winning.After, preview.Before);
        Assert.NotEqual(draft.After.Active!.Id, preview.After.Active!.Id);
        Assert.True(preview.LocalWindows[0].Start.EqualsExact(Spring.Start));
        Assert.True(preview.LocalWindows[0].End.EqualsExact(Spring.End));
        Assert.Equal(snapshot.Contents, rates.Capture(Target)!.Contents);
        Assert.Single(Rows(A, log));
        Assert.Null(shared.Publish(owner, preview));
        Assert.Same(preview.After, shared.Publish(admin, preview));
        Assert.Same(preview.After, shared.Publish(admin, preview));
        Assert.Null(shared.Publish(admin, draft));
        var current = rates.Read(Target)!;
        Assert.Equal(3, current.Revision);
        long Total(ScheduleWindow window) => TariffCalculator.Calculate(Target, current.Active, window).Amount!.MinorUnits;
        Assert.Equal(1950, Total(Spring));
        Assert.Equal(1500, Total(next.Replacement.Window));
        Assert.Equal(0, Total(Later().Replacement.Window));
        Assert.Equal(2, Rows(A, log).Length);
        Assert.Empty(Rows(B, log));
        Assert.Equal(1, rates.Read(Other)!.Revision);
    }

    [Fact]
    public void ChangingAndRestoringTheRateStillBlocksTheWholeBatch()
    {
        var (shared, rates, log) = WithHistory();
        var draft = shared.PreviewRates(owner, [Later(), change])!;
        var saved = shared.Publish(admin, shared.Preview(admin, change)!)!;
        var restore = change with { Revision = 2, VersionId = saved.Active!.Id, Replacement = new(Spring, 1200) };
        var back = shared.Publish(admin, shared.Preview(admin, restore)!)!;
        var review = shared.ReviewChanges(owner, draft)!;
        Assert.Null(review.Preview);
        var conflict = Assert.Single(review.Conflicts);
        Assert.Equal(2, conflict.FirstChangedRevision);
        Assert.True(conflict.Requested.Window.Start.EqualsExact(Spring.Start));
        Assert.Equal(1200, conflict.Original.Amount!.MinorUnits);
        Assert.Equal(1200, conflict.Current.Amount!.MinorUnits);
        Assert.Equal(change.Replacement.MinorUnitsPerHour, conflict.Requested.MinorUnitsPerHour);
        var last = Later() with { Revision = 3, VersionId = back.Active!.Id };
        Assert.NotNull(shared.Publish(colleague, shared.Preview(colleague, last)!));
        var both = shared.ReviewChanges(owner, draft)!;
        Assert.Null(both.Preview);
        Assert.Equal([2L, 4L], both.Conflicts.Select(row => row.FirstChangedRevision).ToArray());
        Assert.Equal(4, rates.Read(Target)!.Revision);
        Assert.Equal(3, Rows(A, log).Length);
    }

    [Theory]
    [InlineData("boundary")]
    [InlineData("equal total")]
    [InlineData("gap")]
    public void CompareExactIntervalsEvenWhenTheTotalIsTheSameOrARateIsMissing(string variant)
    {
        var (shared, rates, log) = WithHistory();
        var draft = shared.Preview(owner, change)!;
        var middle = Spring.Start.AddMinutes(30);
        var first = new HourlyRate(new(Spring.Start, middle), variant == "equal total" ? 600 : 1200);
        var second = new HourlyRate(new(middle, Spring.End), variant == "equal total" ? 1800 : 1200);
        var version = TariffVersion.Create(Target, Guid.NewGuid(), "XXX",
            variant == "gap" ? [first] : [first, second]);
        Assert.True(rates.TryPublish(Target, 1, version));
        var review = shared.ReviewChanges(owner, draft)!;
        Assert.Null(review.Preview);
        var row = Assert.Single(review.Conflicts);
        if (variant == "gap") Assert.Equal(TariffStatus.MissingRate, row.Current.Status);
        else
        {
            Assert.Equal(row.Original.Amount!.MinorUnits, row.Current.Amount!.MinorUnits);
            Assert.Equal(2, row.Current.Amount.Slices.Count);
        }
        Assert.Empty(Rows(A, log));
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("currency")]
    public void CannotContinueAcrossSuspensionOrCurrencyChangeEvenAfterResumption(string variant)
    {
        var (shared, rates, log) = WithHistory();
        var draft = shared.Preview(owner, change)!;
        var original = draft.Before.Active!.Rates;
        Assert.True(rates.TryPublish(Target, 1, variant == "pause" ? null :
            TariffVersion.Create(Target, Guid.NewGuid(), "EUR", original)));
        Assert.Null(shared.ReviewChanges(owner, draft));
        Assert.True(rates.TryPublish(Target, 2, TariffVersion.Create(Target, Guid.NewGuid(), "XXX", original)));
        Assert.Null(shared.ReviewChanges(owner, draft));
        Assert.Empty(Rows(A, log));
    }

    [Fact]
    public void OnlyTheOriginalSessionCanReviewAndTheOriginalPolicyMustStillApply()
    {
        var (shared, rates, log) = WithHistory();
        var draft = shared.Preview(owner, change)!;
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, Later())!));
        foreach (var actor in new[] { colleague, otherOwner, anotherSession, admin, owner with { SelectedVenue = default } })
            Assert.Null(shared.ReviewChanges(actor, draft));
        Assert.ThrowsAny<OperationCanceledException>(() => shared.ReviewChanges(owner, draft, new(true)));
        Assert.NotNull(shared.ReviewChanges(owner, draft));
        Assert.True(shared.TryRefresh(access with { Revision = 2, Editors = [] }));
        Assert.True(shared.TryRefresh(access with { Revision = 3, AdminEdit = true }));
        Assert.Null(shared.ReviewChanges(owner, draft));
        Assert.Equal(2, rates.Read(Target)!.Revision);
        Assert.Single(Rows(A, log));
        Assert.Empty(Rows(B, log));
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("midnight")]
    [InlineData("another price")]
    public void CheckAgainBeforeReturningConflictsOrANewPreview(string variant)
    {
        var (shared, rates, log) = WithHistory();
        var draft = shared.Preview(owner, change)!;
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, variant == "another price" ? Later() : change)!));
        var calls = 0;
        clock.Sample = () =>
        {
            if (++calls != 2) return;
            if (variant == "revoked") sessions.RevokeSession(owner.Session.SessionId);
            if (variant == "midnight") clock.Now = Spring.Start.AddMinutes(-90).ToUniversalTime();
            if (variant == "another price") Assert.True(rates.TryPublish(Target, 2, null));
        };
        try { Assert.Null(shared.ReviewChanges(owner, draft)); }
        finally { clock.Sample = null; }
        Assert.True(calls >= 2);
        Assert.Single(Rows(A, log));
    }

    [Fact]
    public void WithoutAnUnbrokenJournalTheEditorWillNotGuess()
    {
        Assert.True(editor.TryRefresh(access));
        var draft = editor.Preview(owner, change)!;
        Assert.NotNull(editor.Publish(colleague, editor.Preview(colleague, Later())!));
        Assert.Null(editor.ReviewChanges(owner, draft));
        Assert.Single(Rows(A));
    }

    [Fact]
    public void BothAutumnHoursKeepTheirOffsetsAndOnlyTheSecondConflicts()
    {
        var (shared, _, _) = WithHistory();
        var start = new DateTimeOffset(2024, 10, 27, 2, 10, 0, TimeSpan.FromHours(2));
        var later = start.AddHours(1).ToOffset(TimeSpan.FromHours(1));
        var first = change with { Replacement = new(new(start, start.AddMinutes(30)), 2000) };
        var second = change with { Replacement = new(new(later, later.AddMinutes(30)), 800) };
        var onlyFirst = shared.Preview(owner, first)!;
        var group = shared.PreviewRates(owner, [second, first])!;
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, second)!));
        var preview = shared.ReviewChanges(owner, onlyFirst)!.Preview!;
        Assert.True(preview.LocalWindows[0].Start.EqualsExact(start));
        var result = shared.ReviewChanges(owner, group)!;
        Assert.Null(result.Preview);
        Assert.True(Assert.Single(result.Conflicts).Requested.Window.Start.EqualsExact(later));
    }
}

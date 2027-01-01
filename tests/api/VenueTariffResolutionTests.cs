using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;
using static MiGO.Api.Modules.Pricing.TariffConflictChoice;

namespace MiGO.Api.Tests;

public sealed partial class VenueTariffEditorTests
{
    private RateChange Tail() => change with
    {
        Replacement = new(new(Spring.End.AddHours(7), Spring.End.AddHours(8)), 0)
    };

    private TariffDraftReview TwoConflicts(VenueTariffEditor shared)
    {
        // Only the first half of the first row changed. The new boundary crosses the Berlin clock jump.
        var middle = Spring.Start.AddMinutes(30).ToOffset(Spring.End.Offset);
        var half = change with { Replacement = new(new(Spring.Start, middle), 1500) };
        var original = shared.PreviewRates(owner, [Tail(), Later(), change])!;
        var competing = shared.PreviewRates(admin, [Later(2400), half])!;
        Assert.Same(competing.After, shared.Publish(admin, competing));
        var review = shared.ReviewChanges(owner, original)!;
        Assert.Null(review.Preview);
        Assert.Equal([1, 2], review.Conflicts.Select(c => c.Row).ToArray());
        Assert.Equal(1350, review.Conflicts[0].Current.Amount!.MinorUnits);
        return review;
    }

    [Fact]
    public void KeepOneIntervalWithBothSlicesAndReapplyAnotherOnlyAfterConfirmation()
    {
        var (shared, rates, log) = WithHistory();
        var review = TwoConflicts(shared);
        var before = rates.Capture(Target)!;
        TariffConflictDecision[] answers = [new(review.Conflicts[1], UseRequested), new(review.Conflicts[0], KeepPublished)];
        var resolved = Assert.IsType<TariffDraftResolution>(shared.ResolveChanges(owner, review, answers));
        answers[0] = default;
        Assert.Equal(2, resolved.CurrentRevision);
        Assert.Equal(1, resolved.KeptPublished);
        var preview = Assert.IsType<VenueTariffEditor.Draft>(resolved.Preview);
        Assert.Equal([900L, 0L], preview.Replacements.Select(x => x.MinorUnitsPerHour).ToArray());
        Assert.Equal(before.Contents, rates.Capture(Target)!.Contents);
        Assert.Single(Rows(A, log));
        Assert.Null(shared.Publish(owner, review.Original));
        Assert.Null(shared.Publish(admin, preview));
        using (rates.TryPin(preview.Before.Active!)!)
        {
            Assert.Null(shared.Publish(owner, preview));
            Assert.Equal(before.Contents, rates.Capture(Target)!.Contents);
            Assert.Single(Rows(A, log));
        }
        Assert.Same(preview.After, shared.Publish(owner, preview));
        Assert.Same(preview.After, shared.Publish(owner, preview));
        var latest = rates.Read(Target)!;
        Assert.Equal(3, latest.Revision);
        TariffAmount Price(ScheduleWindow window) => TariffCalculator.Calculate(Target, latest.Active, window).Amount!;
        Assert.Equal(1350, Price(Spring).MinorUnits);
        Assert.Equal([1500L, 1200L], Price(Spring).Slices.Select(x => x.MinorUnitsPerHour).ToArray());
        Assert.Equal(900, Price(Later().Replacement.Window).MinorUnits);
        Assert.Equal(0, Price(Tail().Replacement.Window).MinorUnits);
        Assert.Equal(2, Rows(A, log).Length);
        Assert.Equal(1, rates.Read(Other)!.Revision);
        Assert.Empty(Rows(B, log));
    }

    [Fact]
    public void RequireAnExplicitAnswerFromThisReviewForEveryConflict()
    {
        var (shared, rates, log) = WithHistory();
        var review = TwoConflicts(shared);
        var other = shared.ReviewChanges(owner, review.Original)!;
        var one = new TariffConflictDecision(review.Conflicts[0], UseRequested);
        var two = new TariffConflictDecision(review.Conflicts[1], KeepPublished);
        foreach (var bad in new TariffConflictDecision[][] {
            [], [one], [one, one], [one, two, two], [default, two],
            [one with { Choice = 0 }, two], [one, two with { Choice = (TariffConflictChoice)45 }],
            [one with { Conflict = one.Conflict with { } }, two],
            [one, new(other.Conflicts[1], KeepPublished)]
        })
            Assert.Null(shared.ResolveChanges(owner, review, bad));
        foreach (var actor in new[] { colleague, otherOwner, anotherSession, admin, owner with { SelectedVenue = default } })
            Assert.Null(shared.ResolveChanges(actor, review, [one, two]));
        Assert.ThrowsAny<OperationCanceledException>(() => shared.ResolveChanges(owner, review, [one, two], new(true)));
        Assert.NotNull(shared.ResolveChanges(owner, review, [one, two])?.Preview);
        Assert.True(shared.TryRefresh(access with { Revision = 2, Editors = [] }));
        Assert.True(shared.TryRefresh(access with { Revision = 3, AdminEdit = true }));
        Assert.Null(shared.ResolveChanges(owner, review, [one, two]));
        Assert.Equal(2, rates.Read(Target)!.Revision);
        Assert.Single(Rows(A, log));
        Assert.Empty(Rows(B, log));
    }

    [Fact]
    public void RetainingEveryPublishedRowIsSuccessfulWithoutAnEmptyWrite()
    {
        var (shared, rates, log) = WithHistory();
        var draft = shared.Preview(owner, change)!;
        var pending = shared.Preview(owner, Later())!;
        Assert.NotNull(shared.Publish(admin, shared.Preview(admin, change)!));
        var review = shared.ReviewChanges(owner, draft)!;
        var row = Assert.Single(review.Conflicts);
        Assert.Null(shared.ResolveChanges(owner, review, [new(row, UseRequested)]));
        Assert.Equal(new TariffDraftResolution(2, 1, null), shared.ResolveChanges(owner, review, [new(row, KeepPublished)]));
        var clean = shared.ReviewChanges(owner, pending)!;
        Assert.NotNull(clean.Preview);
        Assert.Null(shared.ResolveChanges(owner, clean, []));
        Assert.Equal(2, rates.Read(Target)!.Revision);
        Assert.Single(Rows(A, log));
    }

    [Fact]
    public void AnySubsequentPublicationInvalidatesBothTheAnswersAndTheReviewedPreview()
    {
        var (shared, rates, log) = WithHistory();
        var review = TwoConflicts(shared);
        TariffConflictDecision[] answers = [new(review.Conflicts[0], KeepPublished), new(review.Conflicts[1], UseRequested)];
        var first = shared.ResolveChanges(owner, review, answers)!.Preview!;
        var second = shared.ResolveChanges(owner, review,
            [new(review.Conflicts[0], UseRequested), new(review.Conflicts[1], KeepPublished)])!.Preview!;
        Assert.True(second.LocalWindows[0].Start.EqualsExact(Spring.Start));
        Assert.True(second.LocalWindows[0].End.EqualsExact(Spring.End));
        Assert.NotNull(shared.Publish(owner, first));
        Assert.Null(shared.Publish(owner, second));
        Assert.Null(shared.ResolveChanges(owner, review, answers));
        var renewed = shared.ReviewChanges(owner, review.Original)!;
        Assert.Equal(3, renewed.Conflicts.Count);
        Assert.Null(shared.ResolveChanges(owner, renewed, [.. answers, new(renewed.Conflicts[2], KeepPublished)]));
        Assert.Equal(3, rates.Read(Target)!.Revision);
        Assert.Equal(2, Rows(A, log).Length);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("policy")]
    [InlineData("date")]
    [InlineData("rates")]
    public void RepeatAuthorizationAndVersionChecksEvenWhenAllEditsAreDropped(string mutation)
    {
        var (shared, rates, log) = WithHistory();
        var draft = shared.Preview(admin, change)!;
        Assert.NotNull(shared.Publish(owner, shared.Preview(owner, change)!));
        var review = shared.ReviewChanges(admin, draft)!;
        var calls = 0;
        clock.Sample = () =>
        {
            if (++calls != 2) return;
            if (mutation == "revoke") sessions.RevokeSession(admin.Session.SessionId);
            if (mutation == "policy") Assert.True(shared.TryRefresh(access with { Revision = 2 }));
            if (mutation == "date") clock.Now = Spring.Start.AddMinutes(-60).ToUniversalTime();
            if (mutation == "rates") Assert.True(rates.TryPublish(Target, 2, null));
        };
        try { Assert.Null(shared.ResolveChanges(admin, review, [new(review.Conflicts[0], KeepPublished)])); }
        finally { clock.Sample = null; }
        Assert.True(calls >= 2);
        Assert.Single(Rows(A, log));
    }

    [Fact]
    public void MissingCoverageCannotBeFilledByDroppingOnlyTheInvalidEdit()
    {
        var (shared, rates, log) = WithHistory();
        var draft = shared.PreviewRates(owner, [change, Later()])!;
        // The current publication no longer sells the last half of the disputed hour.
        var middle = Spring.Start.AddMinutes(30).ToUniversalTime();
        var partial = TariffVersion.Create(Target, Guid.NewGuid(), "XXX",
            [new(new(Spring.Start, middle), 1500), new(Later().Replacement.Window, 1200)])!;
        Assert.True(rates.TryPublish(Target, 1, partial));
        var review = shared.ReviewChanges(owner, draft)!;
        var row = Assert.Single(review.Conflicts);
        Assert.Equal(TariffStatus.MissingRate, row.Current.Status);
        Assert.Null(shared.ResolveChanges(owner, review, [new(row, UseRequested)]));
        Assert.Empty(Rows(A, log));
        Assert.Equal(2, rates.Read(Target)!.Revision);
        var preview = shared.ResolveChanges(owner, review, [new(row, KeepPublished)])!.Preview!;
        Assert.Equal(Later().Replacement.Window.Start, Assert.Single(preview.LocalWindows).Start);
        Assert.NotNull(shared.Publish(owner, preview));
        var version = rates.Read(Target)!.Active;
        Assert.Equal(TariffStatus.MissingRate, TariffCalculator.Calculate(Target, version, Spring).Status);
        Assert.Equal(900, TariffCalculator.Calculate(Target, version, Later().Replacement.Window).Amount!.MinorUnits);
        Assert.Single(Rows(A, log));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangesWhilePreparingTheResolvedPreviewInvalidateEveryRow(bool revoke)
    {
        var (shared, rates, log) = WithHistory();
        var review = TwoConflicts(shared);
        var calls = 0;
        clock.Sample = () =>
        {
            if (++calls != 3) return;
            if (revoke) sessions.RevokeSession(owner.Session.SessionId);
            else Assert.True(rates.TryPublish(Target, 2, null));
        };
        try
        {
            Assert.Null(shared.ResolveChanges(owner, review,
                [new(review.Conflicts[0], KeepPublished), new(review.Conflicts[1], UseRequested)]));
        }
        finally { clock.Sample = null; }
        Assert.True(calls >= 3);
        Assert.Equal(revoke ? 2 : 3, rates.Read(Target)!.Revision);
        Assert.Single(Rows(A, log));
        Assert.Empty(Rows(B, log));
    }

    [Fact]
    public void ARepeatedLocalHourKeepsItsOwnOffsetWhenTheOtherOccurrenceIsDropped()
    {
        var (shared, rates, log) = WithHistory();
        var start = new DateTimeOffset(2024, 10, 27, 2, 10, 0, TimeSpan.FromHours(2));
        var later = start.AddHours(1).ToOffset(TimeSpan.FromHours(1));
        var first = change with { Replacement = new(new(start, start.AddMinutes(30)), 1900) };
        var second = change with { Replacement = new(new(later, later.AddMinutes(30)), 900) };
        var draft = shared.PreviewRates(admin, [second, first])!;
        var winner = shared.PreviewRates(owner, [
            first with { Replacement = first.Replacement with { MinorUnitsPerHour = 2000 } },
            second with { Replacement = second.Replacement with { MinorUnitsPerHour = 2400 } }])!;
        Assert.NotNull(shared.Publish(owner, winner));
        var review = shared.ReviewChanges(admin, draft)!;
        var result = shared.ResolveChanges(admin, review,
            [new(review.Conflicts[1], UseRequested), new(review.Conflicts[0], KeepPublished)])!;
        Assert.True(Assert.Single(result.Preview!.LocalWindows).Start.EqualsExact(later));
        Assert.NotNull(shared.Publish(admin, result.Preview));
        var latest = rates.Read(Target)!.Active;
        Assert.Equal(1000, TariffCalculator.Calculate(Target, latest, first.Replacement.Window).Amount!.MinorUnits);
        Assert.Equal(450, TariffCalculator.Calculate(Target, latest, second.Replacement.Window).Amount!.MinorUnits);
        Assert.Equal(2, Rows(A, log).Length);
    }
}

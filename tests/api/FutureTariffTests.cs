using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    // A replacement plan may deliberately leave gaps. A rate change needs its own operation.
    [Fact]
    public void FullTariffReplacementIsNotAnIntervalEdit()
    {
        var original = Terms().Version;
        var scope = original.Scope;
        var rates = new TariffSource([original]);
        var interval = new ScheduleWindow(Start.AddMinutes(15), Start.AddMinutes(45));
        var only = TariffVersion.Create(scope, Guid.NewGuid(), original.Currency, [new(interval, 2400)]);
        Assert.NotNull(only);
        Assert.True(rates.TryPublish(scope, 1, only));
        var hour = new ScheduleWindow(Start, Start.AddHours(1));
        Assert.Equal(1500L, TariffCalculator.Calculate(scope, original, hour).Amount!.MinorUnits);
        Assert.Equal(TariffStatus.MissingRate, TariffCalculator.Calculate(scope, rates.Read(scope)!.Active, hour).Status);
    }

    private static HourlyRate Segment(int from, int to, long perHour) =>
        new(new(Start.AddMinutes(from), Start.AddMinutes(to)), perHour);

    private static RateChange ChangeRate(TariffVersion version, HourlyRate rate) =>
        new(version.Scope, 1, version.Id, version.Currency, rate);

    [Fact]
    public void AdjacentChangesAcrossBandsAreOnePublicationWithExactCoverage()
    {
        var original = Terms().Version;
        var scope = original.Scope;
        var source = new TariffSource([original]);
        var first = ChangeRate(original, Segment(5, 15, 0));
        var across = ChangeRate(original, Segment(15, 45, 2400));
        var last = ChangeRate(original, Segment(50, 55, 300));
        var draft = source.PreviewRates(scope, [last, first, across], clock);
        Assert.NotNull(draft);
        var revision = draft.After;
        var next = revision.Active!;
        Assert.Equal([Segment(0, 5, 1200), first.Replacement, across.Replacement, Segment(45, 50, 1800),
            last.Replacement, Segment(55, 120, 1800)], next.Rates);
        Assert.Equal(1625L, TariffCalculator.Calculate(scope, next, Segment(0, 60, 0).Window).Amount!.MinorUnits);
        var decoded = TariffPublication.Decode(scope, 2, next.Id, revision.Encode());
        Assert.NotNull(decoded);
        var replica = TariffSource.FromHistory([draft.Before], [])!;
        Assert.Null(replica.PreviewRates(scope, [first, across], clock));
        Assert.False(replica.TryApplyRate(scope, draft));
        Assert.True(source.TryApplyRate(scope, draft));
        Assert.True(replica.TrySynchronize(decoded));
        Assert.True(next.SameDefinition(replica.Read(scope)!.Active));
        Assert.Equal(1500L, TariffCalculator.Calculate(scope, original, Segment(0, 60, 0).Window).Amount!.MinorUnits);
    }

    [Fact]
    public void AnyGapInvalidatesTheChangeButNotSeparateWindowsEitherSide()
    {
        var template = Terms().Version;
        var scope = template.Scope;
        var plan = TariffVersion.Create(scope, template.Id, "XXX",
            [Segment(0, 15, 1200), Segment(16, 60, 1200)])!;
        var source = new TariffSource([plan]);
        var left = ChangeRate(plan, Segment(5, 10, 0));
        var gap = ChangeRate(plan, Segment(14, 17, 1000));
        var right = ChangeRate(plan, Segment(16, 60, 1500));
        Assert.Null(source.PreviewRates(scope, [left, gap], clock));
        Assert.Null(source.PreviewRates(scope, [left, right with { Replacement = Segment(59, 61, 800) }], clock));
        Assert.Same(plan, source.Read(scope)!.Active);
        var edit = source.PreviewRates(scope, [right, left], clock);
        Assert.NotNull(edit);
        Assert.Equal(TariffStatus.MissingRate, TariffCalculator.Calculate(scope, edit.After.Active,
            Segment(15, 16, 0).Window).Status);
        Assert.Equal([Segment(0, 5, 1200), left.Replacement, Segment(10, 15, 1200), right.Replacement],
            edit.After.Active!.Rates);
    }

    [Fact]
    public void RateLimitAppliesToTheCompletedPlanAndNeverSuspendsAnExistingPlan()
    {
        var template = Terms().Version;
        var scope = template.Scope;
        var full = TariffVersion.Create(scope, template.Id, "XXX", Enumerable.Range(0, TariffVersion.MaxRates)
            .Select(i => Segment(3 * i, 3 * i + 3, i + 1)).ToArray())!;
        var source = new TariffSource([full]);
        var split = ChangeRate(full, Segment(1, 2, 800));
        var join = ChangeRate(full, Segment(3, 12, 900));
        Assert.Null(source.PreviewRates(scope, [split, join with { Replacement = Segment(3, 9, 900) }], clock));
        Assert.Null(source.PreviewRates(scope, Enumerable.Repeat(split, TariffVersion.MaxRates + 1).ToArray(), clock));
        Assert.Same(full, source.Read(scope)!.Active);
        var draft = source.PreviewRates(scope, [split, join], clock);
        Assert.NotNull(draft);
        Assert.Equal(TariffVersion.MaxRates, draft.After.Active!.Rates.Count);
        Assert.Equal(join.Replacement, draft.After.Active.Rates[3]);
        Assert.True(source.TryApplyRate(scope, draft));
    }

    [Fact]
    public void FutureRateKeepsBothEdgesAcrossARateBoundaryAndRoundTrips()
    {
        var original = Terms().Version;
        var scope = original.Scope;
        var source = new TariffSource([original]);
        var interval = new ScheduleWindow(Start.AddMinutes(15).ToOffset(TimeSpan.FromHours(5.5)),
            Start.AddMinutes(45).ToOffset(TimeSpan.FromHours(-4)));
        var edit = source.PreviewRate(scope, ChangeRate(original, new(interval, 2400)), clock);
        Assert.NotNull(edit);
        Assert.Same(source.Read(scope), edit.Before);
        Assert.Same(original, edit.Before.Active);
        var replacement = Assert.Single(edit.Replacements);
        Assert.Equal(Segment(15, 45, 2400), replacement);
        Assert.Equal(TimeSpan.Zero, replacement.Window.Start.Offset);
        Assert.Equal(2, edit.After.Revision);
        var next = edit.After.Active!;
        Assert.NotEqual(original.Id, next.Id);
        Assert.Equal([Segment(0, 15, 1200), Segment(15, 45, 2400), Segment(45, 120, 1800)], next.Rates);
        var hour = new ScheduleWindow(Start, Start.AddHours(1));
        Assert.Equal(1950L, TariffCalculator.Calculate(scope, next, hour).Amount!.MinorUnits);
        Assert.True(source.TryApplyRate(scope, edit));
        Assert.Same(edit.After, source.Read(scope));
        Assert.False(source.TryApplyRate(scope, edit));
        Assert.Equal(1500L, TariffCalculator.Calculate(scope, original, hour).Amount!.MinorUnits);
        var received = TariffPublication.Decode(scope, 2, next.Id, edit.After.Encode());
        Assert.NotNull(received);
        Assert.True(next.SameDefinition(TariffSource.FromHistory([received], [edit.Before])!.Read(scope)!.Active));
    }

    [Fact]
    public void FutureRateCannotCreateCoverageInGapsOrDisableAFullPlan()
    {
        var template = Terms().Version;
        var scope = template.Scope;
        var broken = TariffVersion.Create(scope, template.Id, "XXX",
            [Segment(0, 15, 1200), Segment(16, 60, 1200), Segment(60, 90, 0)])!;
        var source = new TariffSource([broken]);
        foreach (var interval in new[] { Segment(-1, 15, 1), Segment(15, 16, 1), Segment(10, 20, 1),
                     Segment(89, 91, 1), Segment(30, 30, 1), Segment(30, 29, 1), Segment(20, 40, -1),
                     Segment(30, 45, 1200), Segment(60, 90, 0) })
            Assert.Null(source.PreviewRate(scope, ChangeRate(broken, interval), clock));
        Assert.Same(broken, source.Read(scope)!.Active);
        var edit = source.PreviewRate(scope, ChangeRate(broken, Segment(16, 60, 0)), clock);
        Assert.NotNull(edit);
        Assert.True(source.TryApplyRate(scope, edit));
        Assert.Equal(TariffStatus.MissingRate, TariffCalculator.Calculate(scope, edit.After.Active,
            Segment(15, 16, 0).Window).Status);
        Assert.Equal(0L, TariffCalculator.Calculate(scope, edit.After.Active, Segment(16, 90, 0).Window).Amount!.MinorUnits);

        var full = TariffVersion.Create(scope, template.Id, "XXX", Enumerable.Range(0, TariffVersion.MaxRates)
            .Select(i => Segment(3 * i, 3 * i + 3, i + 1)).ToArray())!;
        var crowded = new TariffSource([full]);
        Assert.Null(crowded.PreviewRate(scope, ChangeRate(full, Segment(1, 2, 800)), clock));
        Assert.Same(full, crowded.Read(scope)!.Active);
        Assert.NotNull(crowded.PreviewRate(scope, ChangeRate(full, Segment(0, 3, 800)), clock));
    }

    [Fact]
    public void FutureRateRequiresTheSameAuthorizedScopeSourceAndVersionAtBothSteps()
    {
        var version = Terms().Version;
        var scope = version.Scope;
        var request = ChangeRate(version, Segment(20, 40, 1000));
        var origin = new TariffSource([version]);
        Assert.Null(origin.PreviewRate(null, request, clock));
        Assert.Null(origin.PreviewRate(scope, request with { Revision = 2 }, clock));
        Assert.Null(origin.PreviewRate(scope, request with { VersionId = Guid.NewGuid() }, clock));
        Assert.Null(origin.PreviewRate(scope, request with { Currency = "RUB" }, clock));
        var draft = origin.PreviewRate(scope, request, clock)!;
        Assert.False(origin.TryApplyRate(null, draft));
        Assert.False(new TariffSource([version]).TryApplyRate(scope, draft));
        foreach (var other in new[] { scope with { TenantId = Guid.NewGuid() }, scope with { VenueId = Guid.NewGuid() },
                     scope with { PlanId = Guid.NewGuid() } })
        {
            var copy = TariffVersion.Create(other, version.Id, version.Currency, version.Rates)!;
            var both = new TariffSource([version, copy]);
            var own = both.PreviewRate(scope, request, clock)!;
            Assert.Null(both.PreviewRate(other, request, clock));
            Assert.Null(both.PreviewRate(scope, request with { Scope = other }, clock));
            Assert.False(both.TryApplyRate(other, own));
            Assert.True(both.TryApplyRate(scope, own));
            Assert.Same(copy, both.Read(other)!.Active);
        }
        foreach (var replica in new[] { TariffSource.FromHistory([draft.Before], [])!,
                     TariffSource.FromPublications([draft.Before])! })
        {
            Assert.Null(replica.PreviewRate(scope, request, clock));
            Assert.False(replica.TryApplyRate(scope, draft));
        }
        Assert.True(origin.TryPublish(scope, 1, null));
        Assert.False(origin.TryApplyRate(scope, draft));
        Assert.Null(origin.PreviewRate(scope, request with { Revision = 2 }, clock));
    }

    [Fact]
    public void FutureRateRequiresAnExplicitServerTime()
    {
        var version = Terms().Version;
        var source = new TariffSource([version]);
        clock.Now = default(DateTimeOffset).ToOffset(TimeSpan.FromHours(2));
        Assert.Null(source.PreviewRate(version.Scope, ChangeRate(version, Segment(20, 40, 1000)), clock));
    }

    [Fact]
    public void FutureRateRejectsATimeEarlierThanItsPreview()
    {
        var version = Terms().Version;
        var source = new TariffSource([version]);
        var edit = source.PreviewRate(version.Scope, ChangeRate(version, Segment(20, 40, 1000)), clock)!;
        clock.Now = clock.Now.AddTicks(-1);
        Assert.False(source.TryApplyRate(version.Scope, edit));
        Assert.Same(version, source.Read(version.Scope)!.Active);
    }

    [Fact]
    public void FutureRateChecksTheClockAgainAtAcceptanceAndRejectsAConflictingDraft()
    {
        var version = Terms().Version;
        var scope = version.Scope;
        var source = new TariffSource([version]);
        var request = ChangeRate(version, Segment(10, 40, 1500));
        var draft = source.PreviewRate(scope, request, clock)!;
        clock.Now = Start.AddMinutes(10);
        Assert.False(source.TryApplyRate(scope, draft));
        Assert.Null(source.PreviewRate(scope, request, clock));
        Assert.Same(version, source.Read(scope)!.Active);

        var later = ChangeRate(version, Segment(11, 40, 2100));
        var first = source.PreviewRate(scope, later, clock)!;
        var second = source.PreviewRate(scope, ChangeRate(version, Segment(20, 70, 1900)), clock)!;
        clock.Now = Start.AddMinutes(11).AddTicks(-1);
        Assert.True(source.TryApplyRate(scope, first));
        Assert.False(source.TryApplyRate(scope, second));
        Assert.Same(first.After, source.Read(scope));
    }

    [Fact]
    public async Task FutureRatePreservesConfirmedAmountsAndRejectsOldOffersEvenAtTheSameTotal()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var stream = new TariffSource([terms.Version]);
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, stream);
        var (_, request, prepared) = await ReadyAsync(terms, book);
        var edit = stream.PreviewRate(scope, ChangeRate(terms.Version, Segment(15, 45, 1500)), clock)!;
        var lookup = new ServiceConfirmationLookup(calendar, new FirstIntent());
        ValueTask<HistoricalServicePrice?> ReceiptPrice() =>
            lookup.ReadPriceAsync(Context, First, PriceKey, new(Receipt, prepared.Checksum), prepared.Payload, default);
        var saved = await ReceiptPrice();
        Assert.NotNull(saved);
        using (var attempt = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, prepared))
        {
            Assert.NotNull(attempt);
            Assert.True(attempt.Seal());
            Assert.False(stream.TryApplyRate(scope, edit));
        }
        Assert.True(stream.TryApplyRate(scope, edit));
        Assert.Null(ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source, Context, request, PriceKey, prepared));
        var after = await ReceiptPrice();
        Assert.NotNull(after);
        Assert.Equal(terms.Version.Id, after.TariffVersionId);
        Assert.Equal(saved.Slices.ToArray(), after.Slices);
        Assert.Equal(1400L, after.MinorUnits);
        var page = await book.SearchAsync(Context, First, 3, 30,
            terms with { Version = edit.After.Active! }, Deadline, default);
        Assert.NotNull(page);
        Assert.Equal(after.MinorUnits, page[0].MinorUnits);
        Assert.NotEqual(saved.QuoteId, page[0].QuoteId);
    }
}

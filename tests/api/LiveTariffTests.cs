using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnePublicationInvalidatesTheOtherBookEvenWithoutASecondDelivery(bool suspend)
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var initial = TariffPublication.Create(scope, 1, terms.Version)!;
        var rates = TariffSource.FromPublications([initial])!;
        ServiceOfferBook Open() => ServiceOfferBook.FromSource(calendar, source, source, clock, rates);
        var first = Open();
        var second = Open();
        var (_, request, prepared) = await ReadyAsync(terms, second);
        using var waiting = ServiceOfferBook.PriceConfirmation.Begin(second, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(waiting);
        Assert.True(waiting.Current());
        var next = suspend ? null : TariffVersion.Create(scope, Guid.NewGuid(), "XXX", terms.Version.Rates);
        var update = TariffPublication.Create(scope, 2, next)!;
        Assert.False(first.TrySynchronize(update));
        Assert.False(second.TryPublishTariff(scope, 1, next));
        Assert.True(rates.TrySynchronize(update));
        Assert.Same(update, rates.Read(scope));
        Assert.Null(await first.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.False(waiting.Current());
        Assert.False(waiting.Seal());
        Assert.Null(ServiceOfferBook.PriceConfirmation.Begin(second, calendar, source,
            Context, request, PriceKey, prepared));
        Assert.Null(await second.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
    }

    [Fact]
    public async Task ASealedPriceKeepsTheSharedPlanOnItsRevisionUntilCommitReturns()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var initial = TariffPublication.Create(scope, 1, terms.Version)!;
        var rates = TariffSource.FromPublications([initial])!;
        ServiceOfferBook Open() => ServiceOfferBook.FromSource(calendar, source, source, clock, rates);
        var first = Open();
        var second = Open();
        var (_, request, prepared) = await ReadyAsync(terms, second);
        using var attempt = ServiceOfferBook.PriceConfirmation.Begin(second, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(attempt);
        Assert.True(attempt.Seal());
        var pause = TariffPublication.Create(scope, 2, null)!;
        Assert.False(first.TrySynchronize(pause));
        Assert.False(rates.TrySynchronize(pause));
        Assert.True(rates.TrySynchronize(initial));
        attempt.Dispose();
        Assert.True(rates.TrySynchronize(pause));
        Assert.Null(await first.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
    }

    [Fact]
    public async Task SharedSourceCountsBothCommitsAndLeavesOtherBranchesAndClubsWritable()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        TariffVersion Copy(TariffScope other) =>
            TariffVersion.Create(other, terms.Version.Id, "XXX", terms.Version.Rates)!;
        var venue = scope with { VenueId = Guid.NewGuid() };
        var tenant = scope with { TenantId = Guid.NewGuid() };
        var neighbor = scope with { PlanId = Guid.NewGuid() };
        var rates = new TariffSource([terms.Version, Copy(venue), Copy(tenant), Copy(neighbor)]);
        ServiceOfferBook Open() => ServiceOfferBook.FromSource(calendar, source, source, clock, rates);
        var (left, request, price) = await ReadyAsync(terms, Open());
        var (right, second, another) = await ReadyAsync(terms, Open());
        Assert.Null(ServiceOfferBook.PriceConfirmation.Begin(right, calendar, source,
            Context, request, PriceKey, price));
        using var a = ServiceOfferBook.PriceConfirmation.Begin(left, calendar, source,
            Context, request, PriceKey, price);
        using var b = ServiceOfferBook.PriceConfirmation.Begin(right, calendar, source,
            Context, second, PriceKey, another);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.True(a.Seal());
        Assert.True(b.Seal());
        foreach (var other in new[] { venue, tenant, neighbor })
        {
            Assert.True(rates.TryPublish(other, 1, null));
            Assert.True(rates.Read(other) is { Revision: 2, Active: null });
        }
        var replacement = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", terms.Version.Rates)!;
        Assert.False(rates.TryPublish(scope, 1, replacement));
        await Task.Run(a.Dispose);
        a.Dispose();
        Assert.False(rates.TryPublish(scope, 1, replacement));
        b.Dispose();
        Assert.True(rates.TryPublish(scope, 1, replacement));
        Assert.False(rates.TryPublish(scope, 2, terms.Version));
        Assert.False(rates.TryPublish(scope, 1, null));
        Assert.Null(ServiceOfferBook.PriceConfirmation.Begin(left, calendar, source,
            Context, request, PriceKey, price));
        var revised = terms with { Version = replacement };
        foreach (var book in new[] { left, right, Open() })
        {
            var (_, _, reissued) = await ReadyAsync(revised, book);
            Assert.Equal(price.Source.Offer.Price.MinorUnits, reissued.Source.Offer.Price.MinorUnits);
            Assert.NotEqual(price.Source.Offer.Price.Id, reissued.Source.Offer.Price.Id);
        }
    }

    [Theory]
    [InlineData("search")]
    [InlineData("empty")]
    [InlineData("verify")]
    public async Task SharedRevisionDuringAnAvailabilityWaitCannotReturnAnOldAnswer(string operation)
    {
        var terms = Terms();
        var rates = new TariffSource([terms.Version]);
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, rates);
        var offered = await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default);
        var view = offered![0];
        if (operation == "empty") source.Indices = [];
        var changed = false;
        source.Wait = () =>
        {
            source.Wait = null;
            changed = rates.TryPublish(terms.Scope.Tariff, 1, null);
        };
        if (operation == "verify")
            Assert.Null(await book.CheckAsync(Context, First with { Start = view.Start }, terms, Claim(view), default));
        else
            Assert.Null(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.True(changed);
    }

    [Fact]
    public async Task ASharedPublicationFreesCapacityWithoutEvictingAnotherPlan()
    {
        var first = Terms(minutes: 150);
        var other = Terms(minutes: 150);
        var rates = new TariffSource([first.Version, other.Version]);
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, rates);
        source.Indices = Enumerable.Range(0, 64).ToArray();
        ValueTask<ServiceStartView[]?> Page(ServicePriceTerms terms) =>
            book.SearchAsync(Context, First, 64, 1, terms, Deadline, default);
        var control = (await Page(other))![0];
        for (var i = 0; i < 5; ++i)
            Assert.Equal(64, (await Page(first))!.Length);
        Assert.Null(await Page(other));
        Assert.True(rates.TryPublish(first.Scope.Tariff, 1, null));
        Assert.Equal(64, (await Page(other))!.Length);
        Assert.NotNull(await book.CheckAsync(Context, First with { Start = control.Start },
            other, Claim(control), default));
    }

    [Fact]
    public async Task ExpiryWhilePinningSharedRateReleasesItImmediately()
    {
        var terms = Terms();
        var rates = new TariffSource([terms.Version]);
        var (book, request, prepared) = await ReadyAsync(terms,
            ServiceOfferBook.FromSource(calendar, source, source, clock, rates));
        using var attempt = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(attempt);
        clock.Now = Deadline.AddTicks(-2);
        clock.Step = TimeSpan.FromTicks(1);
        Assert.False(attempt.Seal());
        Assert.True(rates.TryPublish(terms.Scope.Tariff, 1, null));
    }

    [Fact]
    public async Task SourcePublicationAndCommitCannotBothWinWithoutNotifyingTheBook()
    {
        for (var i = 0; i < 32; ++i)
        {
            var terms = Terms();
            var rates = new TariffSource([terms.Version]);
            var (book, request, prepared) = await ReadyAsync(terms,
                ServiceOfferBook.FromSource(calendar, source, source, clock, rates));
            using var attempt = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
                Context, request, PriceKey, prepared);
            Assert.NotNull(attempt);
            var results = await Task.WhenAll(Task.Run(attempt.Seal),
                Task.Run(() => rates.TryPublish(terms.Scope.Tariff, 1, null)));
            Assert.NotEqual(results[0], results[1]);
            attempt.Dispose();
            Assert.Equal(results[0], rates.TryPublish(terms.Scope.Tariff, 1, null));
        }
    }
}

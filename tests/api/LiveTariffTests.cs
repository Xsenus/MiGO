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
        ServiceOfferBook Open() => ServiceOfferBook.FromPublications(calendar, source, source, clock, [initial])!;
        var first = Open();
        var second = Open();
        var (_, request, prepared) = await ReadyAsync(terms, second);
        using var waiting = ServiceOfferBook.PriceConfirmation.Begin(second, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(waiting);
        Assert.True(waiting.Current());
        var next = suspend ? null : TariffVersion.Create(scope, Guid.NewGuid(), "XXX", terms.Version.Rates);
        Assert.True(first.TrySynchronize(TariffPublication.Create(scope, 2, next)!));
        Assert.False(waiting.Current());
        Assert.False(waiting.Seal());
        Assert.Null(ServiceOfferBook.PriceConfirmation.Begin(second, calendar, source,
            Context, request, PriceKey, prepared));
        Assert.Null(await second.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
    }

    [Fact]
    public async Task ASealedPriceKeepsTheWholeSourceOnItsRevisionUntilCommitReturns()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var initial = TariffPublication.Create(scope, 1, terms.Version)!;
        ServiceOfferBook Open() => ServiceOfferBook.FromPublications(calendar, source, source, clock, [initial])!;
        var first = Open();
        var second = Open();
        var (_, request, prepared) = await ReadyAsync(terms, second);
        using var attempt = ServiceOfferBook.PriceConfirmation.Begin(second, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(attempt);
        Assert.True(attempt.Seal());
        var pause = TariffPublication.Create(scope, 2, null)!;
        Assert.False(first.TrySynchronize(pause));
        attempt.Dispose();
        Assert.True(first.TrySynchronize(pause));
    }
}

using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public async Task UndeliveredPublicationLeavesAPreparedSelectionOnTheOldPrice()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var writer = new TariffSource([terms.Version], 2);
        var original = writer.Capture(scope)!;
        var replica = TariffSource.Replica.Create([scope])!;
        Assert.True(replica.Announce(scope, original.Manifest));
        Assert.True(replica.Install(scope, original.Contents));
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, replica.Reader);
        var (_, request, prepared) = await ReadyAsync(terms, book);
        using var waiting = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(waiting);
        var replacement = TariffVersion.Create(scope, Guid.NewGuid(), terms.Version.Currency, terms.Version.Rates)!;
        Assert.True(writer.TryPublish(scope, 1, replacement));
        // No announcement, same amount and different version. The writer has moved on.
        Assert.Equal(2, writer.Read(scope)!.Revision);
        Assert.True(waiting.Current());
        Assert.True(waiting.Seal());
    }
}

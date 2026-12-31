using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public async Task RestartWithoutTheOriginalEditionLosesTheCatalogLookupEvenWithAnExactReceipt()
    {
        var (reader, accepted, price) = await StoredAsync();
        var retired = BookingServiceTimes.Parse(Manifest.Replace(Version.ToString(), Guid.NewGuid().ToString()));
        Assert.NotNull(retired);
        var selected = First with { Start = accepted.Window.Start };
        var original = new ServiceConfirmationLookup(calendar, reader);
        var before = await original.LookupPricedAsync(Context, selected, PriceKey, accepted, default);
        Assert.Equal(Receipt, before.Receipt);
        Assert.Same(price, before.Price);
        var restarted = new ServiceConfirmationLookup(retired, reader);
        AssertNoPair(await restarted.LookupPricedAsync(Context, selected, PriceKey, accepted, default),
            ConfirmationLookupStatus.Unavailable);
        Assert.Equal(1, reader.Calls);
    }
}

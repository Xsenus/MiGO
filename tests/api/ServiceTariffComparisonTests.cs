using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public async Task SameVersionAndBaseTotalDoNotProveTheBookingUsedTheseRates()
    {
        var (reader, claim, price) = await StoredAsync();
        var scope = new TariffScope(Tenant, Venue, price.PlanId);
        var other = TariffVersion.Create(scope, price.TariffVersionId, price.Currency,
            [new(new(price.Start, price.End), 1500)])!;
        var snapshot = new TariffSource([other], 1).Capture(scope)!;
        var history = TariffArchive.Restore(scope, snapshot.Manifest, snapshot.Contents)!;
        var gross = TariffCalculator.Calculate(scope, history.Publications[0].Active, claim.Window).Amount!;
        Assert.Equal(price.TariffVersionId, gross.VersionId);
        Assert.Equal(price.BaseMinorUnits, gross.MinorUnits);
        Assert.Single(gross.Slices);
        Assert.Equal(2, price.Slices.Count);
        Assert.False(price.Slices.SequenceEqual(gross.Slices));

        var recovery = new ServiceConfirmationLookup(calendar, reader);
        var receipt = await recovery.LookupPricedAsync(Context, First, PriceKey, claim, default);
        Assert.Equal(ConfirmationLookupStatus.Confirmed, receipt.Status);
        Assert.Same(price, receipt.Price);
    }
}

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
        Assert.Null(await ServiceTariffComparison.ReadAsync(recovery, Context, First, PriceKey, claim,
            snapshot.Manifest, snapshot.Contents, default));
        var receipt = await recovery.LookupPricedAsync(Context, First, PriceKey, claim, default);
        Assert.Equal(ConfirmationLookupStatus.Confirmed, receipt.Status);
        Assert.Same(price, receipt.Price);
    }

    [Fact]
    public async Task CompareBookedRevisionAfterAPauseWithoutTransferringTheDiscount()
    {
        var (reader, claim, price) = await StoredAsync();
        var scope = new TariffScope(Tenant, Venue, price.PlanId);
        var initial = TariffVersion.Create(scope, Guid.NewGuid(), price.Currency, price.Slices)!;
        var booked = TariffVersion.Create(scope, price.TariffVersionId, price.Currency,
            [price.Slices[0], new(new(Start.AddMinutes(30), Start.AddHours(2)), 1800)])!;
        var issuer = new TariffSource([initial], 7);
        var recovery = new ServiceConfirmationLookup(calendar, reader);
        ValueTask<ServiceTariffComparison?> Read(TariffArchive data) =>
            ServiceTariffComparison.ReadAsync(recovery, Context, First, PriceKey, claim,
                data.Manifest, data.Contents, default);

        Assert.Null(await Read(issuer.Capture(scope)!)); // Same parts and total, different version.
        Assert.True(issuer.TryPublish(scope, 1, null));
        Assert.True(issuer.TryPublish(scope, 2, booked));
        var exact = issuer.Capture(scope)!;
        Assert.Equal(1, price.Publication);
        Assert.True(await Read(exact) is { BookedRevision: 3, Later.Count: 0 });
        Assert.True(issuer.TryPublish(scope, 3,
            TariffVersion.Create(scope, Guid.NewGuid(), "XXX", [new(claim.Window, 2300)])));
        Assert.True(issuer.TryPublish(scope, 4, null));
        Assert.True(issuer.TryPublish(scope, 5,
            TariffVersion.Create(scope, Guid.NewGuid(), "XXX", [price.Slices[0]])));
        Assert.True(issuer.TryPublish(scope, 6,
            TariffVersion.Create(scope, Guid.NewGuid(), "TST", [new(claim.Window, 0)])));
        clock.Now = Deadline.AddDays(1);
        var pausedThenResumed = issuer.Capture(scope)!;
        var result = await Read(pausedThenResumed);
        Assert.NotNull(result);
        Assert.Equal(3, result.BookedRevision);
        Assert.Equal("XXX", result.Currency);
        Assert.Equal(1500, result.BaseMinorUnits);
        Assert.Equal(100, result.DiscountMinorUnits);
        Assert.Equal(1400, result.BookedMinorUnits);
        Assert.Equal(new LaterRate[] {
            new(4, LaterRateState.Priced, "XXX", 2300),
            new(5, LaterRateState.Paused, null, null),
            new(6, LaterRateState.MissingRate, "XXX", null),
            new(7, LaterRateState.Priced, "TST", 0)
        }, result.Later);
        Assert.Equal(price, (await recovery.LookupPricedAsync(Context, First, PriceKey, claim, default)).Price);
    }

    [Fact]
    public async Task OverflowInALaterNinetyMinuteRateCannotReplaceTheReceiptOrHideTheNextPrice()
    {
        var times = BookingServiceTimes.Parse(Manifest.Replace("[60]", "[90]"))!;
        var request = First with { Minutes = 90 };
        source.Indices = [0];
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var book = new ServiceOfferBook(times, source, source, clock, [terms.Version]);
        var view = Assert.Single((await book.SearchAsync(Context, request, 1, 1, terms, Deadline, default))!);
        var claim = Claim(view);
        var stored = await book.PreparePriceAsync(Context, request with { Start = view.Start }, terms,
            claim, PriceKey, default);
        Assert.NotNull(stored);
        var command = ServiceBooking.Command(stored.Source.Offer.Window, request.Service, PriceKey);
        var fingerprint = (command with { PriceChecksum = stored.Checksum }).Fingerprint();
        var price = PreparedServicePrice.FromReceipt(Context, command, fingerprint, stored.Checksum, stored.Payload);
        Assert.NotNull(price);
        var recovery = new ServiceConfirmationLookup(times, new RecoveryReader(Context, command, price));
        var issuer = new TariffSource([terms.Version], 3);
        Assert.True(issuer.TryPublish(scope, 1,
            TariffVersion.Create(scope, Guid.NewGuid(), "XXX", [new(claim.Window, long.MaxValue)])));
        Assert.True(issuer.TryPublish(scope, 2,
            TariffVersion.Create(scope, Guid.NewGuid(), "XXX", [new(claim.Window, 1111)])));
        var archive = issuer.Capture(scope)!;
        var compare = await ServiceTariffComparison.ReadAsync(recovery, Context, request, PriceKey, claim,
            archive.Manifest, archive.Contents, default);
        Assert.NotNull(compare);
        Assert.Equal(2300, compare.BookedMinorUnits);
        Assert.Equal(new LaterRate[] {
            new(2, LaterRateState.AmountOverflow, "XXX", null),
            new(3, LaterRateState.Priced, "XXX", 1667)
        }, compare.Later);
    }

    [Fact]
    public async Task ComparisonRequiresAuthorizedReceiptAndMatchingPlanInEveryClub()
    {
        var (reader, claim, price) = await StoredAsync();
        var scope = new TariffScope(Tenant, Venue, price.PlanId);
        TariffArchive Capture(TariffScope key, string currency = "XXX")
        {
            var tariff = TariffVersion.Create(key, price.TariffVersionId, currency, price.Slices)!;
            return new TariffSource([tariff], 1).Capture(key)!;
        }
        var recovery = new ServiceConfirmationLookup(calendar, reader);
        var valid = Capture(scope);
        var neighbor = Capture(scope with { TenantId = Guid.NewGuid() });
        var foreign = Context with { Session = Context.Session with { Scope = new(neighbor.Manifest.Scope.TenantId, Account) } };
        var revoked = Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } };
        foreach (var other in new[] { neighbor, Capture(scope with { VenueId = Guid.NewGuid() }),
                     Capture(scope with { PlanId = Guid.NewGuid() }), Capture(scope, "TST"),
                     valid with { Contents = neighbor.Contents } })
            Assert.Null(await ServiceTariffComparison.ReadAsync(recovery, Context, First, PriceKey, claim,
                other.Manifest, other.Contents, default));
        Assert.Null(await ServiceTariffComparison.ReadAsync(recovery, foreign, First, PriceKey, claim,
            neighbor.Manifest, neighbor.Contents, default));
        Assert.Null(await ServiceTariffComparison.ReadAsync(recovery, revoked, First, PriceKey, claim,
            valid.Manifest, valid.Contents, default));
        Assert.Null(await ServiceTariffComparison.ReadAsync(recovery, Context, First, "different", claim,
            valid.Manifest, valid.Contents, default));
        Assert.Null(await ServiceTariffComparison.ReadAsync(recovery, Context, First, PriceKey,
            claim with { QuoteId = Guid.NewGuid() }, valid.Manifest, valid.Contents, default));
        using var stop = new CancellationTokenSource();
        reader.Wait = stop.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ServiceTariffComparison.ReadAsync(
            recovery, Context, First, PriceKey, claim, valid.Manifest, valid.Contents, stop.Token).AsTask());
    }
}

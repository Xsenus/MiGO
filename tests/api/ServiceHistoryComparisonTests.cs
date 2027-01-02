using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private static ServiceTariffComparison.Inspection Inspect(DraftDesk desk) =>
        Assert.IsType<ServiceTariffComparison.Inspection>(
            ServiceTariffComparison.Inspection.Begin(Context, Venue, desk.Editor, desk.Owner));

    [Fact]
    public async Task PublishedRatesSurviveLossOfTheTabAndPauseWithoutReusingTheOriginalDiscount()
    {
        var history = await OpenHistoryAsync("no receipt");
        var desk = history.Desk;
        var scope = desk.Policy.Scope;
        var initial = Inspect(desk);
        var byId = new ServiceHistoryMatch(Context, history.ById);
        Assert.True(history.Add(byId, Receipt.Booking));
        Assert.Empty(byId.Compare(initial, default)!.Rates.Later);
        var edit = desk.Prepare();
        Assert.NotNull(desk.Editor.Publish(desk.Owner, edit));
        Assert.Null(byId.Compare(initial, default));
        Assert.True(desk.Rates.TryPublish(scope, 2, null));
        clock.Now = Deadline.AddMinutes(1);
        var journal = desk.Audit.Capture(Tenant)!;
        var inspection = Inspect(desk);
        foreach (var query in new[] { history.ByTime, history.ById })
        {
            var match = new ServiceHistoryMatch(Context, query);
            Assert.True(history.Add(match, Receipt.Booking));
            var result = Assert.IsType<ServiceReceiptComparison>(match.Compare(inspection, default));
            Assert.Same(match.Result, result.Receipt);
            Assert.Equal(1400, result.Receipt.MinorUnits);
            Assert.Equal(1, result.Rates.BookedRevision);
            Assert.Equal(1500, result.Rates.BaseMinorUnits);
            Assert.Equal(100, result.Rates.DiscountMinorUnits);
            Assert.Equal(1400, result.Rates.BookedMinorUnits);
            Assert.Equal(new LaterRate[] { new(2, LaterRateState.Priced, "XXX", 1950),
                new(3, LaterRateState.Paused, null, null) }, result.Rates.Later);
        }
        Assert.Equal(0, desk.Reader.Calls);
        Assert.Equal(3, desk.Rates.Read(scope)!.Revision);
        Assert.Equal(journal.Contents, desk.Audit.Capture(Tenant)!.Contents);
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("version")]
    [InlineData("slices")]
    [InlineData("session")]
    [InlineData("policy")]
    [InlineData("route")]
    [InlineData("zone")]
    public async Task ComparisonRequiresTheSameAssignmentAndExactSourceThroughoutTheRead(string variant)
    {
        var history = await OpenHistoryAsync(variant);
        var desk = history.Desk;
        if (variant == "zone")
            Assert.True(desk.Editor.TryRefresh(desk.Policy with { Revision = 2, Zone = TimeZoneInfo.Utc }));
        var inspection = Inspect(desk);
        var actor = variant == "route" ? Context with { RegisteredPublicId = "fixture-other" } : Context;
        var match = new ServiceHistoryMatch(actor, history.ById);
        Assert.True(history.Add(match, Receipt.Booking));
        if (variant == "policy")
        {
            Assert.True(desk.Editor.TryRefresh(desk.Policy with { Revision = 2, Editors = [] }));
            Assert.Null(ServiceTariffComparison.Inspection.Begin(Context, Venue, desk.Editor, desk.Owner));
            Assert.True(desk.Editor.TryRefresh(desk.Policy with { Revision = 3 }));
            Assert.NotNull(match.Compare(Inspect(desk), default));
        }
        if (variant == "session") desk.Sessions.RevokeSession(Context.Session.SessionId);
        Assert.Null(match.Compare(inspection, default));
        Assert.NotNull(match.Result);
    }

    [Fact]
    public async Task PublishedComparisonRejectsForeignScopeMissingHistoryCancellationAndAmbiguity()
    {
        var history = await OpenHistoryAsync();
        var desk = history.Desk;
        var other = Context with { Session = Context.Session with { Scope = new(Guid.NewGuid(), Account) } };
        Assert.Null(ServiceTariffComparison.Inspection.Begin(other, Venue, desk.Editor, desk.Owner));
        Assert.Null(ServiceTariffComparison.Inspection.Begin(other, Venue, desk.Editor,
            desk.Owner with { Session = other.Session }));
        Assert.Null(ServiceTariffComparison.Inspection.Begin(Context, Guid.NewGuid(), desk.Editor, desk.Owner));
        var missing = (await OpenHistoryAsync("no journal")).Desk;
        Assert.Null(ServiceTariffComparison.Inspection.Begin(Context, Venue, missing.Editor, missing.Owner));
        var inspection = Inspect(desk);
        var match = new ServiceHistoryMatch(Context, history.ByTime);
        Assert.Null(match.Compare(inspection, default));
        Assert.True(history.Add(match, Receipt.Booking));
        Assert.ThrowsAny<OperationCanceledException>(() => match.Compare(inspection, new(true)));
        Assert.NotNull(match.Compare(inspection, default));
        Assert.False(history.Add(match, Guid.NewGuid()));
        Assert.Null(match.Compare(inspection, default));
    }
}

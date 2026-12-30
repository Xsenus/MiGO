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
}

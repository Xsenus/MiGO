using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class StandBookingBoundaryTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly StandBookingRequest Fixture = new("stand-club-a", "stand-slot-1");

    [Theory]
    [InlineData("Web")]
    [InlineData("Crm")]
    [InlineData("Telegram")]
    [InlineData("Max")]
    public void EachChannelCanSubmitThroughTheSameModuleAndCannotOverwrite(string channelName)
    {
        var channel = Enum.Parse<StandBookingChannel>(channelName);
        using var app = InEnvironment("InternalStand");

        using var firstScope = app.Services.CreateScope();
        var entry = firstScope.ServiceProvider.GetRequiredKeyedService<IStandBookingEntry>(channel);
        var accepted = entry.Submit(Fixture);
        Assert.Equal(StandBookingStatus.Accepted, accepted.Status);
        Assert.Equal(new StandBookingReceipt("stand-booking-1", channel), accepted.Receipt);

        using var secondScope = app.Services.CreateScope();
        foreach (var other in Enum.GetValues<StandBookingChannel>())
        {
            var later = secondScope.ServiceProvider.GetRequiredKeyedService<IStandBookingEntry>(other).Submit(Fixture);
            Assert.Equal(new StandBookingOutcome(StandBookingStatus.SlotTaken), later);
        }
    }

    [Fact]
    public async Task SimultaneousEntriesCannotAcceptIndependently()
    {
        using var app = InEnvironment("InternalStand");
        var entries = Enum.GetValues<StandBookingChannel>()
            .Select(channel => (Channel: channel, Entry: app.Services.GetRequiredKeyedService<IStandBookingEntry>(channel)))
            .ToArray();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = entries.Select(async item =>
        {
            await ready.Task;
            return (item.Channel, Outcome: item.Entry.Submit(Fixture));
        }).ToArray();

        ready.SetResult();
        var outcomes = await Task.WhenAll(writes);
        var winner = Assert.Single(outcomes, item => item.Outcome.Status == StandBookingStatus.Accepted);
        Assert.Equal(new StandBookingReceipt("stand-booking-1", winner.Channel), winner.Outcome.Receipt);
        Assert.All(outcomes.Where(item => item.Channel != winner.Channel),
            item => Assert.Equal(new StandBookingOutcome(StandBookingStatus.SlotTaken), item.Outcome));
    }

    [Fact]
    public void UnknownChannelAndNeighborFixtureCannotWriteOrConsumeTheSlot()
    {
        using var app = InEnvironment("InternalStand");
        var services = app.Services;
        Assert.Null(services.GetService<IStandBookingEntry>());
        Assert.Null(services.GetKeyedService<IStandBookingEntry>(default(StandBookingChannel)));
        Assert.Null(services.GetKeyedService<IStandBookingEntry>((StandBookingChannel)(-1)));
        var crm = services.GetRequiredKeyedService<IStandBookingEntry>(StandBookingChannel.Crm);
        Assert.Equal(new StandBookingOutcome(StandBookingStatus.OutsideFixture),
            crm.Submit(new("stand-club-b", Fixture.Slot)));
        Assert.Equal(new StandBookingOutcome(StandBookingStatus.OutsideFixture),
            crm.Submit(new(Fixture.Organization, "stand-slot-2")));
        Assert.Equal(new StandBookingOutcome(StandBookingStatus.OutsideFixture),
            crm.Submit(new("", Fixture.Slot)));
        Assert.Equal(StandBookingStatus.Accepted,
            services.GetRequiredKeyedService<IStandBookingEntry>(StandBookingChannel.Web).Submit(Fixture).Status);
        Assert.Equal(new StandBookingOutcome(StandBookingStatus.OutsideFixture),
            crm.Submit(new("stand-club-b", Fixture.Slot)));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Staging")]
    [InlineData("Production")]
    [InlineData("Preview")]
    public void NoBookingEntryIsRegisteredOutsideInternalStand(string environment)
    {
        using var app = InEnvironment(environment);
        Assert.Null(app.Services.GetService<IStandBookingEntry>());
        Assert.All(Enum.GetValues<StandBookingChannel>(),
            channel => Assert.Null(app.Services.GetKeyedService<IStandBookingEntry>(channel)));
    }

    private WebApplicationFactory<Program> InEnvironment(string environment) =>
        factory.WithWebHostBuilder(builder => builder.UseEnvironment(environment));
}

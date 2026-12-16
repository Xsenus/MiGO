using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class StandBookingBoundaryTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly StandBookingRequest Fixture = new("stand-slot-1");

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
        var entry = Entry(firstScope.ServiceProvider, channel, StandBookingScope.ClubA);
        var accepted = entry.Submit(Fixture);
        Assert.Equal(StandBookingStatus.Accepted, accepted.Status);
        Assert.Equal(new StandBookingReceipt("stand-booking-1", channel), accepted.Receipt);

        using var secondScope = app.Services.CreateScope();
        foreach (var other in Enum.GetValues<StandBookingChannel>())
        {
            var later = Entry(secondScope.ServiceProvider, other, StandBookingScope.ClubA).Submit(Fixture);
            Assert.Equal(new StandBookingOutcome(StandBookingStatus.SlotTaken), later);
        }
    }

    [Fact]
    public async Task SimultaneousEntriesCannotAcceptIndependently()
    {
        using var app = InEnvironment("InternalStand");
        var entries = Enum.GetValues<StandBookingChannel>()
            .Select(channel => (Channel: channel, Entry: Entry(app.Services, channel, StandBookingScope.ClubA)))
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
    public void UnknownOrUnscopedEntryCannotReachTheWriter()
    {
        using var app = InEnvironment("InternalStand");
        var services = app.Services;
        Assert.Null(services.GetService<IStandBookingEntry>());
        Assert.Null(services.GetKeyedService<IStandBookingEntry>(
            new StandBookingEntryKey(default, StandBookingScope.ClubA)));
        Assert.Null(services.GetKeyedService<IStandBookingEntry>(
            new StandBookingEntryKey(StandBookingChannel.Web, StandBookingScope.None)));
        Assert.Null(services.GetKeyedService<IStandBookingEntry>(
            new StandBookingEntryKey(StandBookingChannel.Web, (StandBookingScope)(-1))));
    }

    [Fact]
    public void BoundNeighborScopeCannotTakeSlotOrSeeReceiptBeforeOrAfterClubABooks()
    {
        using var app = InEnvironment("InternalStand");
        var outside = new StandBookingOutcome(StandBookingStatus.OutsideFixture);
        var neighboring = Enum.GetValues<StandBookingChannel>()
            .Select(channel => Entry(app.Services, channel, StandBookingScope.ClubB))
            .ToArray();

        // Тот же локальный ID, который принимает клуб А, не может поменять серверный scope B.
        Assert.All(neighboring, entry => Assert.Equal(outside, entry.Submit(Fixture)));

        var web = Entry(app.Services, StandBookingChannel.Web, StandBookingScope.ClubA);
        Assert.Equal(outside, web.Submit(new("stand-slot-2")));
        Assert.Equal(StandBookingStatus.Accepted, web.Submit(Fixture).Status);

        Assert.All(neighboring, entry => Assert.Equal(outside, entry.Submit(Fixture)));
        Assert.Equal(new StandBookingOutcome(StandBookingStatus.SlotTaken), web.Submit(Fixture));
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
        Assert.All(Enum.GetValues<StandBookingChannel>(), channel =>
        {
            Assert.Null(app.Services.GetKeyedService<IStandBookingEntry>(
                new StandBookingEntryKey(channel, StandBookingScope.ClubA)));
            Assert.Null(app.Services.GetKeyedService<IStandBookingEntry>(
                new StandBookingEntryKey(channel, StandBookingScope.ClubB)));
        });
    }

    private static IStandBookingEntry Entry(IServiceProvider services, StandBookingChannel channel, StandBookingScope scope) =>
        services.GetRequiredKeyedService<IStandBookingEntry>(new StandBookingEntryKey(channel, scope));

    private WebApplicationFactory<Program> InEnvironment(string environment) =>
        factory.WithWebHostBuilder(builder => builder.UseEnvironment(environment));
}

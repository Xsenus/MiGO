using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class QueueLookupTests
{
    private static PlayCommand Seat(string action, string? provider, long fee = 100050) =>
        new(Guid.NewGuid(), action, Guid.NewGuid(), 2, null, null, null, null, null,
            action == "accept" ? Guid.NewGuid() : null, null, fee, null, provider);

    [Theory]
    [InlineData("accept", "tbank")]
    [InlineData("accept", "yookassa")]
    [InlineData("join", "local")]
    [InlineData("join", null)]
    public void TheOriginalSeatChargeIsBoundToTheCommandWithoutRequiringCurrentPaymentOptions(
        string action, string? provider)
    {
        var cmd = Seat(action, provider);
        cmd.Validate("player");
        var seat = Guid.NewGuid();
        var method = provider ?? "local";
        var charge = SeatCharge.Read(cmd, action, 3, seat, 100050, method);
        Assert.Equal(new SeatCharge("RUB", 100050, method), charge);
        var json = JsonSerializer.SerializeToElement(charge, JsonSerializerOptions.Web);
        Assert.Equal(3, json.EnumerateObject().Count());
        Assert.Equal(method, json.GetProperty("provider").GetString());
        Assert.Equal(100050, json.GetProperty("amount").GetInt64());
        Assert.Equal("RUB", json.GetProperty("currency").GetString());
        foreach (var bad in new (string Action, int Version, Guid? Seat, long? Amount, string? Method)[] {
            ("leave", 3, seat, 100050, method), (action, 2, seat, 100050, method),
            (action, 3, null, 100050, method), (action, 3, Guid.Empty, 100050, method),
            (action, 3, seat, null, method), (action, 3, seat, 100000, method),
            (action, 3, seat, 100050, null), (action, 3, seat, 100050, method == "local" ? "tbank" : "local")
        })
            Assert.Equal("inconsistent", Assert.Throws<ClubFailure>(() =>
                SeatCharge.Read(cmd, bad.Action, bad.Version, bad.Seat, bad.Amount, bad.Method)).Code);
    }

    [Fact]
    public void FreeSeatsAndOtherCommandsHaveNoCharge()
    {
        var free = Seat("accept", null, 0);
        var waiting = free with { Action = "wait", Fee = null, Offer = null };
        var id = Guid.NewGuid();
        Assert.Null(SeatCharge.Read(free, "accept", 3, id, 0, null));
        Assert.Null(SeatCharge.Read(waiting, "wait", 3, null, null, null));
        Assert.Throws<ClubFailure>(() => SeatCharge.Read(free, "accept", 3, id, 0, "local"));
        Assert.Throws<ClubFailure>(() => SeatCharge.Read(waiting, "wait", 3, id, 0, null));
        Assert.Throws<ClubFailure>(() => SeatCharge.Read(Seat("join", "unknown"), "join", 3, id, 100050, "unknown"));
    }

    [Theory]
    [InlineData("guest")]
    [InlineData("player")]
    public void AStoredWaitCanBeSubmittedForVerificationWithoutSettingTheWriteField(string actor)
    {
        var run = Guid.NewGuid();
        var wait = new { key = Guid.NewGuid(), action = "wait", id = Guid.NewGuid(), revision = 2 };
        var body = JsonSerializer.SerializeToElement(new { actor, run, requireClient = true, lookup = wait });
        var play = body.Deserialize<PlayRequest>(JsonSerializerOptions.Web)!;
        var line = body.Deserialize<LineRequest>(JsonSerializerOptions.Web)!;
        Assert.Null(play.Command);
        Assert.Null(line.Command);
        Assert.True(play.RequireClient && line.RequireClient);
        Assert.Equal(wait.key, play.Lookup!.Key);
        Assert.Equal(wait.key, line.Lookup!.Key);
        play.ValidateLookup(run);
        line.ValidateLookup(run);

        foreach (var request in new[] { play with { Command = play.Lookup }, play with { RequireClient = false },
                     play with { From = wait.id }, play with { Actor = "admin" }, play with { RequirePublic = true },
                     play with { Lookup = play.Lookup with { Revision = 0 } } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => request.ValidateLookup(run)).Code);
        foreach (var request in new[] { line with { Command = line.Lookup }, line with { RequireClient = false },
                     line with { Actor = "admin" }, line with { RequirePublic = true },
                     line with { Lookup = line.Lookup with { Id = Guid.Empty } } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => request.ValidateLookup(run)).Code);
        Assert.Equal("reset", Assert.Throws<ClubFailure>(() => play.ValidateLookup(Guid.NewGuid())).Code);
        Assert.Equal("reset", Assert.Throws<ClubFailure>(() => line.ValidateLookup(Guid.NewGuid())).Code);
    }

    [Fact]
    public void AnAcceptanceWithAFeeCannotBecomeACourtRequestOrAnAdministratorAction()
    {
        var run = Guid.NewGuid();
        var accept = new { key = Guid.NewGuid(), action = "accept", id = Guid.NewGuid(), revision = 2,
            fee = 10000, offer = Guid.NewGuid(), provider = "local" };
        var body = JsonSerializer.SerializeToElement(new { actor = "player", run, requireClient = true, lookup = accept });
        var play = body.Deserialize<PlayRequest>(JsonSerializerOptions.Web)!;
        play.ValidateLookup(run);
        Assert.Throws<JsonException>(() => body.Deserialize<LineRequest>(JsonSerializerOptions.Web));
        var forged = play with { Lookup = play.Lookup! with { Action = "hold", Fee = null, Offer = null, Provider = null } };
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() => forged.ValidateLookup(run)).Code);
    }
}

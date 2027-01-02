using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class QueueLookupTests
{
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

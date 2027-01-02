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
        Assert.Equal(wait.key, JsonSerializer.SerializeToElement(play, JsonSerializerOptions.Web)
            .GetProperty("lookup").GetProperty("key").GetGuid());
        Assert.Equal(wait.key, JsonSerializer.SerializeToElement(line, JsonSerializerOptions.Web)
            .GetProperty("lookup").GetProperty("key").GetGuid());
    }
}

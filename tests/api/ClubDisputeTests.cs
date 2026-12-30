using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ClubDisputeTests
{
    private static DisputeRequest Close => new("owner", "close", Guid.NewGuid(), 0, null,
        "2044-01-15", "10:00", "MG-0001", new string('a', 64), "reconciled", null);

    [Fact]
    public void OnlyOwnerCanRequestPolicyChanges()
    {
        var save = new DisputeRequest("owner","save",Guid.NewGuid(),0,true,null,null,null,null,null,null);
        save.Validate();
        foreach (var actor in new[] { "admin", "coach", "finance", "player" })
            Assert.Equal("denied", Assert.Throws<ClubFailure>(() => (save with { Actor = actor }).Validate()).Code);
        Assert.Throws<ClubFailure>(() => (save with { Finance = null }).Validate());
        Assert.Throws<ClubFailure>(() => (save with { Action = "options" }).Validate());
    }

    [Fact]
    public void ClosingRequiresAnExactReviewAndAControlledReason()
    {
        var close = Close;
        close.Validate();
        (close with { Actor = "finance", Decision = "duplicate" }).Validate();
        (close with { Decision = "corrected" }).Validate();
        foreach (var bad in new[] { close with { Revision = null }, close with { Run = null },
            close with { Before = 2 }, close with { Revision = -1 }, close with { Stamp = new string('A', 64) },
            close with { Stamp = null }, close with { Stamp = "abc" }, close with { Decision = "free text" },
            close with { Finance = true }, close with { Number = "" }, close with { Actor = "admin" },
            close with { Action = "history" }, close with { Action = "inspect" }, close with { Action = "delete" } })
            Assert.Throws<ClubFailure>(bad.Validate);
    }

    [Fact]
    public void CallersCannotSpecifyAnotherScopeOrAuthor()
    {
        foreach (var field in new[] { "tenant", "venue", "accountId", "sessionId", "staffId", "permitted" })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DisputeRequest>(
                "{\"actor\":\"owner\",\"action\":\"options\",\"" + field + "\":1}", JsonSerializerOptions.Web));
    }
}

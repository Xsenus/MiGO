using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class NoticeReviewTests
{
    private static NoticeReviewRequest Retry => new("owner","retry",Guid.NewGuid(),0,null,new string('d',64),null);

    [Fact]
    public void OnlyTheOwnerCanChangeTheClubRule()
    {
        var save = Retry with { Action = "save", Admin = true, Handle = null };
        save.Validate();
        foreach (var actor in new[] { "admin", "finance", "coach", "guest" })
            Assert.Equal("denied",Assert.Throws<ClubFailure>(() => (save with { Actor = actor }).Validate()).Code);
        Assert.Throws<ClubFailure>(() => (save with { Admin = null }).Validate());
        Assert.Throws<ClubFailure>(() => (save with { Revision = -1 }).Validate());
    }

    [Fact]
    public void ARepeatNeverAcceptsAMessageOrRecipient()
    {
        var retry = Retry;
        retry.Validate();
        (retry with { Actor = "admin" }).Validate();
        (retry with { Action = "list", Before = retry.Handle, Handle = null }).Validate();
        foreach (var bad in new[] { retry with { Admin = false }, retry with { Run = null },
            retry with { Revision = null }, retry with { Handle = null }, retry with { Handle = "event" },
            retry with { Handle = new string('A',64) }, retry with { Before = retry.Handle },
            retry with { Action = "send" }, retry with { Action = "list", Handle = null, Before = "" },
            retry with { Actor = "finance" } })
            Assert.Throws<ClubFailure>(bad.Validate);
        var json = JsonSerializer.Serialize(retry);
        foreach (var field in new[] { "Recipient", "Body", "Venue", "State", "Attempts", "Channel" })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<NoticeReviewRequest>(
                json[..^1] + ",\"" + field + "\":true}"));
    }
}

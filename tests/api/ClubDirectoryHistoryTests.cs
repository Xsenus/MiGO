using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ClubDirectoryHistoryTests
{
    [Fact]
    public void CardLookupRequiresTheOriginalAssignmentAndOnlyAnOpaqueKey()
    {
        var run = Guid.NewGuid();
        var partition = Guid.NewGuid();
        var key = Guid.NewGuid();
        var request = new DirectoryRequest("admin", "lookup", run, null, null, null, key, CardPartition: partition);
        Assert.Equal(key, ClubStore.DirectoryLookup(request, run, partition));
        Assert.Throws<ClubFailure>(() => ClubStore.DirectoryLookup(request, run, null));
        Assert.Throws<ClubFailure>(() => ClubStore.DirectoryLookup(request, run, Guid.NewGuid()));
        Assert.Throws<ClubFailure>(() => ClubStore.DirectoryLookup(request, Guid.NewGuid(), partition));
        foreach (var invalid in new[] { request with { Subject = "guest" }, request with { Key = Guid.Empty },
            request with { Reason = "request" }, request with { Revision = 1 }, request with { Before = "old" },
            request with { Actor = "coach" }, request with { Action = "archive" }, request with { Track = true } })
            Assert.Throws<ClubFailure>(() => ClubStore.DirectoryLookup(invalid, run, partition));
    }

    [Fact]
    public void EarlierVisitsAcceptAStablePositionWithoutAnArchiveCommand()
    {
        var request = new { actor = "admin", action = "visits", run = Guid.NewGuid(), subject = "guest",
            revision = 9, before = "guest/9/visits/2044-01-15T10:00/MG-0007" };
        var body = JsonSerializer.Deserialize<DirectoryRequest>(JsonSerializer.Serialize(request), JsonSerializerOptions.Web);
        Assert.Equal("guest", body?.Subject);
        Assert.Null(body?.Key);
        Assert.Equal((new DateTime(2044,1,15,3,0,0,DateTimeKind.Utc), 7L), ClubStore.DirectoryPosition(body!));
    }

    [Fact]
    public void VisitPagesKeepTheExactLastNumberAtTheSameHourAndDoNotExposeLookahead()
    {
        var records = Enumerable.Range(0, 6).Select(i => new { number = long.MaxValue-i, court = 1,
            starts = "2044-01-15T03:00:00+00:00", game = i == 2, status = "cancelled", payment = "private" });
        var page = ClubStore.DirectorySlice("player", 7, "visits", JsonSerializer.Serialize(records));
        Assert.Equal(5, page.Entries.Length);
        Assert.Equal("player/7/visits/2044-01-15T10:00/MG-9223372036854775803", page.Earlier);
        var json = JsonSerializer.Serialize(page.Entries);
        Assert.Contains("\"9223372036854775803\"", json);
        Assert.DoesNotContain("9223372036854775802", json);
        Assert.DoesNotContain("payment", json);
        Assert.Null(ClubStore.DirectorySlice("guest", 1, "visits", JsonSerializer.Serialize(records.Take(5))).Earlier);
    }

    [Fact]
    public void ArchivedCustomerUsesTheRevisionBoundaryAndOnlyThePublicReason()
    {
        var events = Enumerable.Range(2, 7).Reverse().Select(i => new { revision = i, actor = "admin", staff_id = i,
            at = "2044-01-15T03:00:00+00:00", reason = i%2 == 0 ? "request" : "restore" });
        var page = ClubStore.DirectorySlice("guest", 8, "events", JsonSerializer.Serialize(events));
        Assert.Equal(6, page.Entries.Length);
        Assert.Equal("guest/8/events/3", page.Earlier);
        Assert.DoesNotContain("staff_id", JsonSerializer.Serialize(page.Entries));
        var cmd = new DirectoryRequest("owner", "events", Guid.NewGuid(), "guest", 8, null, null, page.Earlier);
        Assert.Equal(3L, ClubStore.DirectoryPosition(cmd).Number);
        foreach (var bad in new[] { cmd with { Before = "guest/8/events/9" }, cmd with { Before = "guest/8/events/02" },
            cmd with { Before = "guest/8/events/2" }, cmd with { Subject = "player" }, cmd with { Revision = 7 },
            cmd with { Action = "visits" }, cmd with { Subject = "coach" }, cmd with { Reason = "request" },
            cmd with { Key = Guid.NewGuid() }, cmd with { Run = null }, cmd with { Actor = "finance" },
            cmd with { Action = "visits", Before = "guest/8/visits/2044-01-15T10:00/OP-0001-2" },
            cmd with { Action = "visits", Before = "guest/8/visits/" } })
            Assert.Throws<ClubFailure>(() => ClubStore.DirectoryPosition(bad));
    }
}

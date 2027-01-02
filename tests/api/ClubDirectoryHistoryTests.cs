using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ClubDirectoryHistoryTests
{
    [Fact]
    public void EarlierVisitsAcceptAStablePositionWithoutAnArchiveCommand()
    {
        var request = new { actor = "admin", action = "visits", run = Guid.NewGuid(), subject = "guest",
            revision = 9, before = "guest/9/visits/2044-01-15T10:00/MG-0007" };
        var body = JsonSerializer.Deserialize<DirectoryRequest>(JsonSerializer.Serialize(request), JsonSerializerOptions.Web);
        Assert.Equal("guest", body?.Subject);
        Assert.Null(body?.Key);
    }
}

using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class CoachPayReceiptTests
{
    private const string Key = "abc12345-0000-0000-0000-000000000001";
    private const string Run = "abc12345-0000-0000-0000-000000000002";

    [Fact]
    public void OwnerCanAskForAnOperationWithoutResendingTheWrite()
    {
        var request = new { actor = "owner", action = "lookup", run = Run, key = Key, lookup = "correct", sequence = 1 };
        var cmd = JsonSerializer.Deserialize<CoachPayRequest>(JsonSerializer.Serialize(request), JsonSerializerOptions.Web)!;
        Assert.Equal("lookup", cmd.Action);
        Assert.Equal(Guid.Parse(Key), cmd.Key);
        Assert.Null(cmd.Amount);
        Assert.Null(cmd.Terms);
        Assert.Null(cmd.Entry);
    }

    [Fact]
    public void ExistingFingerprintsKeepTheExactPreLookupBytes()
    {
        var original = new { actor = "owner", action = "stop", run = Run, key = Key, revision = 2,
            from = "2044-02-01", coachId = 7 };
        var cmd = JsonSerializer.Deserialize<CoachPayRequest>(JsonSerializer.Serialize(original), JsonSerializerOptions.Web)!;
        Assert.Equal("""
            {"Actor":"owner","Action":"stop","Run":null,"Day":null,"Key":"abc12345-0000-0000-0000-000000000001","Revision":2,"From":"2044-02-01","CoachId":7,"Terms":null,"Before":null,"Entry":null,"Version":null,"Sequence":null,"Amount":null,"Reason":null}
            """, JsonSerializer.Serialize(cmd with { Run = null }));
    }
}

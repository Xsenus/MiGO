using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class CoachPayReceiptTests
{
    private const string Key = "abc12345-0000-0000-0000-000000000001";
    private const string Run = "abc12345-0000-0000-0000-000000000002";

    private static CoachPayRequest Reference(string operation, int? revision, int? sequence) =>
        new("owner", "lookup", Guid.Parse(Run), null, Guid.Parse(Key), revision,
            null, null, null, null, null, null, sequence, null, null) { Lookup = operation };

    [Theory]
    [InlineData("set", 0, null, 1, "set")]
    [InlineData("stop", 7, null, 8, "stop")]
    [InlineData("record", null, 0, 1, "lesson")]
    [InlineData("record", null, 0, 1, "cancelled")]
    [InlineData("record_no_show", null, 0, 1, "no_show")]
    [InlineData("correct", null, 1, 2, "rate_error")]
    [InlineData("correct", null, 2, 3, "attendance_error")]
    [InlineData("void", null, 2, 3, "void")]
    public void OnlyTheRequestedOperationAndNextVersionMatch(string operation, int? revision,
        int? sequence, int expected, string evidence)
    {
        var lookup = CoachPayReceipt.Parse(Reference(operation, revision, sequence));
        Assert.Equal(revision.HasValue, lookup.Policy);
        Assert.Equal(expected, lookup.Verify(expected, evidence));
        Assert.Throws<ClubFailure>(() => lookup.Verify(expected + 1, evidence));
        var other = operation switch {
            "set" => "stop", "stop" => "set", "record" => "no_show", "record_no_show" => "lesson",
            "correct" => "void", _ => "rate_error"
        };
        Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => lookup.Verify(expected, other)).Code);
    }

    [Fact]
    public void AWriteOrMixedReferenceCannotBecomeAnInquiry()
    {
        var valid = Reference("stop", 1, null);
        CoachPayRequest[] invalid = [
            valid with { Action = "stop" }, valid with { Actor = "admin" }, valid with { Run = null },
            valid with { Key = Guid.Empty }, valid with { Revision = -1 }, valid with { Revision = int.MaxValue },
            valid with { Day = DateOnly.MinValue }, valid with { CoachId = 1 }, valid with { Amount = 0 },
            valid with { Entry = Guid.NewGuid() }, valid with { Reason = "void" }, valid with { Sequence = 0 },
            Reference("other", 0, null), Reference("set", null, 0), Reference("record", 0, null),
            Reference("record_no_show", null, 1), Reference("void", null, 0), Reference("correct", null, int.MaxValue)
        ];
        foreach (var request in invalid)
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => CoachPayReceipt.Parse(request)).Code);
    }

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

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
    public void TheCaseListRequiresAnExplicitFilterAndNeverAcceptsADecision()
    {
        var list = Close with { Action = "cases", Number = null, Start = null, Stamp = null,
            Decision = null, Filter = "waiting", After = "" };
        list.Validate();
        foreach (var filter in new[] { "new", "reopened", "closed" })
            (list with { Filter = filter, Date = null, After = "2044-01-15T10:00/MG-0001" }).Validate();
        foreach (var invalid in new[] { list with { Filter = "all" }, list with { Filter = null },
            list with { Start = "10:00" }, list with { Number = "MG-0001" }, list with { After = null },
            list with { Before = 1 }, list with { After = new string('a',60) }, list with { Finance = true },
            list with { Stamp = Close.Stamp }, list with { Decision = "duplicate" }, list with { Run = null },
            list with { Revision = null }, Close with { Filter = "closed" }, Close with { After = "" } })
            Assert.Equal("invalid",Assert.Throws<ClubFailure>(invalid.Validate).Code);
        foreach (var actor in new[] { "admin", "finance", "coach", "player" })
            Assert.Equal("denied",Assert.Throws<ClubFailure>(() => (list with { Actor = actor }).Validate()).Code);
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
    public void OwnDecisionLookupUsesItsOriginalPositionWithoutResubmittingTheClose()
    {
        var input = new { actor = "owner", action = "lookup", run = Guid.NewGuid(), revision = 4,
            number = "OP-0001-2", sequence = 1, proof = new string('a', 64) };
        var lookup = JsonSerializer.Deserialize<DisputeRequest>(JsonSerializer.Serialize(input), JsonSerializerOptions.Web)!;
        lookup.Validate();
        (lookup with { Actor = "finance" }).Validate();
        foreach (var bad in new[] { lookup with { Decision = "duplicate" }, lookup with { Stamp = Close.Stamp },
            lookup with { Date = Close.Date }, lookup with { Start = Close.Start }, lookup with { Finance = true },
            lookup with { Revision = null }, lookup with { Number = null }, lookup with { Actor = "admin" },
            lookup with { Run = null }, lookup with { Before = 2 }, lookup with { Action = "close" } })
            Assert.Throws<ClubFailure>(bad.Validate);
    }

    [Fact]
    public void TrackingDoesNotGrantExtraActions()
    {
        var close = Close with { Sequence = 1, Proof = new string('b', 64) };
        var lookup = close with { Action = "lookup", Date = null, Start = null, Decision = null, Stamp = null };
        var inspect = Close with { Action = "inspect", Track = true, Decision = null, Stamp = null };
        close.Validate();
        inspect.Validate();
        (lookup with { Sequence = int.MaxValue }).Validate();
        foreach (var bad in new[] { close with { Track = true }, close with { Sequence = null },
            close with { Proof = null }, lookup with { Track = true }, lookup with { Sequence = -1 },
            lookup with { Sequence = 0 }, lookup with { Proof = "bad" }, lookup with { Proof = new string('A', 64) },
            inspect with { Track = false }, inspect with { Sequence = 1 }, inspect with { Action = "history" } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(bad.Validate).Code);
    }

    [Fact]
    public void CorrelationIncludesTheOriginalAssignmentEvidenceVersionAndDecision()
    {
        var partition = Guid.NewGuid();
        var stamp = new string('f', 64);
        var proof = ClubStore.DecisionProof(partition, "MG-0001", 1, 0, stamp, "corrected");
        Assert.Equal(proof, ClubStore.DecisionProof(partition, "MG-0001", 1, 0, stamp, "corrected"));
        Assert.NotEqual(proof, ClubStore.DecisionProof(Guid.NewGuid(), "MG-0001", 1, 0, stamp, "corrected"));
        Assert.NotEqual(proof, ClubStore.DecisionProof(partition, "OP-0001-1", 1, 0, stamp, "corrected"));
        Assert.NotEqual(proof, ClubStore.DecisionProof(partition, "MG-0001", 2, 0, stamp, "corrected"));
        Assert.NotEqual(proof, ClubStore.DecisionProof(partition, "MG-0001", 1, 1, stamp, "corrected"));
        Assert.NotEqual(proof, ClubStore.DecisionProof(partition, "MG-0001", 1, 0, Close.Stamp!, "corrected"));
        Assert.NotEqual(proof, ClubStore.DecisionProof(partition, "MG-0001", 1, 0, stamp, "duplicate"));
    }

    [Fact]
    public void CallersCannotSpecifyAnotherScopeOrAuthor()
    {
        foreach (var field in new[] { "tenant", "venue", "accountId", "sessionId", "staffId", "permitted" })
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DisputeRequest>(
                "{\"actor\":\"owner\",\"action\":\"options\",\"" + field + "\":1}", JsonSerializerOptions.Web));
    }
}

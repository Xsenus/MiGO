using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ClubChannelSignInTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1800000000);

    private static ClubChannelSignIn.Proof Approval(DateTimeOffset now)
    {
        var tenant = Guid.NewGuid();
        var profile = new BookingSelection(new(tenant,RoleScopeKind.Venue,Guid.NewGuid()),Guid.NewGuid());
        var signed = new StandVerifiedSignIn(tenant,Guid.NewGuid(),
            new(StandIdentityProvider.Max,Guid.NewGuid(),Guid.NewGuid()),now,now.AddMinutes(1));
        return new(profile,new(1,1,Guid.NewGuid()),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),
            new("coach",1,profile.SubjectId),Guid.NewGuid(),signed,now.AddMilliseconds(250));
    }

    [Fact]
    public void SettingsAreExplicitPerClubProviderAndRole()
    {
        var a = new ClubChannelSignIn("""["Max/coach/code","Telegram/coach/linked","Max/finance/linked"]""");
        var b = new ClubChannelSignIn("""["Telegram/admin/code"]""");
        Assert.Equal(ClubChannelSignIn.Mode.Code,a.Policy("Max","coach"));
        Assert.Equal(ClubChannelSignIn.Mode.Linked,a.Policy("Telegram","coach"));
        Assert.Equal(ClubChannelSignIn.Mode.Linked,a.Policy("Max","finance"));
        Assert.Equal(ClubChannelSignIn.Mode.Disabled,a.Policy("Max","owner"));
        Assert.Equal(ClubChannelSignIn.Mode.Disabled,a.Policy("Telegram","finance"));
        Assert.Equal(ClubChannelSignIn.Mode.Disabled,b.Policy("Max","coach"));
        Assert.Equal(ClubChannelSignIn.Mode.Disabled,b.Policy("Telegram","coach"));
        Assert.Equal(ClubChannelSignIn.Mode.Code,b.Policy("Telegram","admin"));
        foreach (var invalid in new[] { "null", "[]", "[null]", """["Max/coach"]""",
                """["Max/coach/linked","Max/coach/code"]""", """["Telegram/owner/linked","Telegram/owner/linked"]""",
                """["Max/*/linked"]""", """["Other/coach/code"]""", """["Max/coach/other"]""" })
            Assert.Throws<JsonException>(() => new ClubChannelSignIn(invalid));
    }

    [Fact]
    public void ProofExpiresAtTheSignedBoundaryAndCannotCrossClubs()
    {
        var p = Approval(Start);
        Assert.False(p.Current(Start));
        Assert.False(p.Current(p.Created.AddTicks(-1)));
        Assert.True(p.Current(p.Created));
        Assert.True(p.Current(Start.AddMinutes(1).AddTicks(-1)));
        Assert.False(p.Current(Start.AddMinutes(1)));
        Assert.False((p with { Created=Start.AddSeconds(1) }).Current(Start.AddSeconds(1)));
        Assert.False((p with { Launch=p.Launch with { OccurredAt=Start.AddSeconds(1) } }).Current(Start.AddSeconds(2)));
        var a = new ClubChannelSignIn("""["Max/coach/linked"]""");
        var b = new ClubChannelSignIn("""["Max/coach/linked"]""");
        Assert.Throws<ClubFailure>(() => a.Publish(p with { Launch=p.Launch with { Tenant=Guid.NewGuid() } }));
        Assert.Throws<ClubFailure>(() => a.Publish(p with { Target=p.Target with { Actor="admin" } }));
        var handle = a.Publish(p);
        Assert.Throws<ClubFailure>(() => b.Take(handle));
        Assert.Same(p,a.Take(handle));
        Assert.Throws<ClubFailure>(() => a.Take(handle));
        Assert.Equal("Proof",p.ToString());
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void OnlyTheRequestingBrowserCanRedeemItsOwnApprovedNumber()
    {
        var clock = new Clock();
        var pairs = new ClubChannelPairs(clock);
        var a = pairs.Open("coach","Max",Guid.Empty);
        var b = pairs.Open("coach","Max",Guid.Empty);
        var p = Approval(Start);
        clock.Now = p.Created;
        Assert.Equal("waiting",Assert.Throws<ClubFailure>(() => pairs.Take(a.Number,a.Device)).Code);
        Assert.Throws<ClubFailure>(() => pairs.Challenge(a.Number,"coach","Telegram"));
        Assert.Throws<ClubFailure>(() => pairs.Challenge(a.Number,"finance","Max"));
        Assert.Throws<ClubFailure>(() => pairs.Approve(a.Number,p));
        var challenge = pairs.Challenge(a.Number,"coach","Max");
        var signed = p with { Launch=p.Launch with { Challenge=challenge } };
        Assert.Throws<ClubFailure>(() => pairs.Approve(b.Number,signed));
        pairs.Approve(a.Number,signed);
        Assert.Throws<ClubFailure>(() => pairs.Approve(a.Number,signed));
        Assert.Throws<ClubFailure>(() => pairs.Take(a.Number,b.Device));
        Assert.Throws<ClubFailure>(() => pairs.Take(b.Number,a.Device));
        pairs.Cancel(a.Number,b.Device);
        Assert.Equal(signed,pairs.Take(a.Number,a.Device));
        Assert.Throws<ClubFailure>(() => pairs.Take(a.Number,a.Device));
        pairs.Cancel(b.Number,b.Device);
        Assert.Throws<ClubFailure>(() => pairs.Challenge(b.Number,"coach","Max"));
    }

    [Fact]
    public void IndependentSignInNeedsAnActiveNumberAndFreshApprovalByTheSameClient()
    {
        var clock = new Clock();
        var pairs = new ClubChannelPairs(clock);
        var pair = pairs.Open("coach","Max",Guid.Empty);
        var preview = pairs.Preview(pair.Number,"coach","Max");
        Assert.Equal(Start,preview.NotBefore);
        Assert.Equal(pair.Expires,preview.Expires);
        var p = Approval(Start.AddSeconds(3));
        var signed = p.Launch with { Challenge=preview.Request };
        var accepted = Start.AddSeconds(8);
        var proof = new ClubChannelSignIn.ClientProof(p.Profile,p.Stamp,p.Target,p.Version,signed,accepted,
            preview.NotBefore,Guid.NewGuid());
        Assert.Equal("ClientProof",proof.ToString());
        Assert.False(proof.Current(accepted.AddTicks(-1)));
        Assert.True(proof.Current(accepted));
        Assert.False(proof.Current(signed.ExpiresAt));
        Assert.False((proof with { NotBefore=signed.OccurredAt.AddTicks(1) }).Current(accepted));
        clock.Now=accepted;
        Assert.Throws<ClubFailure>(()=>pairs.Approve(pair.Number,proof with { NotBefore=Start.AddSeconds(-1) }));
        Assert.Throws<ClubFailure>(()=>pairs.Approve(pair.Number,proof with { Launch=signed with { Challenge=Guid.NewGuid() } }));
        pairs.Approve(pair.Number,proof);
        Assert.Throws<ClubFailure>(()=>pairs.Preview(pair.Number,"coach","Max"));
        Assert.Throws<ClubFailure>(()=>pairs.Take(pair.Number,Guid.NewGuid()));
        Assert.Equal(proof,Assert.IsType<ClubChannelSignIn.ClientProof>(pairs.Take(pair.Number,pair.Device)));
        Assert.Throws<ClubFailure>(()=>pairs.Take(pair.Number,pair.Device));
    }

    [Fact]
    public void PairReplacementAndDeadlinesAreFinal()
    {
        var clock = new Clock();
        var pairs = new ClubChannelPairs(clock);
        var a = pairs.Open("coach","Max",Guid.Empty);
        var b = pairs.Open("coach","Max",a.Device);
        Assert.Throws<ClubFailure>(() => pairs.Take(a.Number,a.Device));
        clock.Now = Start.AddSeconds(90);
        var p = Approval(clock.Now);
        clock.Now = p.Created;
        pairs.Approve(b.Number,p with { Launch=p.Launch with { Challenge=pairs.Challenge(b.Number,"coach","Max") } });
        var proof = pairs.Take(b.Number,b.Device);
        Assert.True(proof.Current(b.Expires.AddTicks(-1)));
        Assert.False(proof.Current(b.Expires));
        var c = pairs.Open("coach","Max",Guid.Empty);
        clock.Now = c.Expires;
        Assert.Throws<ClubFailure>(() => pairs.Challenge(c.Number,"coach","Max"));
        for (int i=0;i<64;i++) pairs.Open("coach","Max",Guid.Empty);
        Assert.Equal("limit",Assert.Throws<ClubFailure>(() => pairs.Open("coach","Max",Guid.Empty)).Code);
        clock.Now = clock.Now.AddMinutes(2);
        Assert.NotEqual(Guid.Empty,pairs.Open("coach","Max",Guid.Empty).Device);
    }

    [Fact]
    public void QueueIsBoundedAndExpiredAttemptsReleaseCapacity()
    {
        var a = new ClubChannelSignIn("""["Max/coach/code"]""");
        var handles = Enumerable.Range(0,64).Select(_ => a.Publish(Approval(Start))).ToArray();
        Assert.Equal("limit",Assert.Throws<ClubFailure>(() => a.Publish(Approval(Start))).Code);
        var fresh = Approval(Start.AddMinutes(1));
        var current = a.Publish(fresh);
        foreach (var handle in handles) Assert.Throws<ClubFailure>(() => a.Take(handle));
        Assert.Same(fresh,a.Take(current));
    }
}

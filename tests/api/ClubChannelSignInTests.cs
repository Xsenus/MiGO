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

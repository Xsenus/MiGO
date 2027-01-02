using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class CalendarPartitionTests
{
    [Theory]
    [InlineData("guest")]
    [InlineData("player")]
    public void BothBoardsUseTheCalendarAdmissionBeforeCommandReplay(string actor)
    {
        var binding = new BookingSelection(new(Guid.NewGuid(), RoleScopeKind.Venue, Guid.NewGuid()), Guid.NewGuid());
        var play = new PlayRequest(actor, null, null);
        var line = new LineRequest(actor, null, null);
        Assert.Equal(default, play.Mode);
        Assert.Equal(default, line.Mode);
        foreach (var mode in new[] { (play with { RequireClient = true }).Mode, (line with { RequireClient = true }).Mode })
        {
            mode.Check(actor, binding);
            Assert.False(mode.ValidFor("admin"));
            Assert.Equal("denied", Assert.Throws<ClubFailure>(() => mode.Check(actor, null)).Code);
        }
        foreach (var mode in new[] { (play with { RequirePublic = true }).Mode, (line with { RequirePublic = true }).Mode })
        {
            mode.Check(actor, null);
            Assert.False(mode.ValidFor("admin"));
            Assert.Equal("denied", Assert.Throws<ClubFailure>(() => mode.Check(actor, binding)).Code);
        }
    }

    [Theory]
    [InlineData("player")]
    [InlineData("guest")]
    public void PublicCalendarCannotFollowALoginInEitherClub(string actor)
    {
        var first = new BookingSelection(new(Guid.NewGuid(), RoleScopeKind.Venue, Guid.NewGuid()), Guid.NewGuid());
        var branch = first with { Scope = first.Scope with { VenueId = Guid.NewGuid() } };
        var second = first with { Scope = first.Scope with { TenantId = Guid.NewGuid() } };
        var read = new ClubRequest(actor, null, null, null);
        var signed = read with { RequireClient = true };
        var demo = read with { RequirePublic = true };
        foreach (var binding in new[] { first, branch, second })
        {
            read.Mode.Check(actor, binding);
            signed.Mode.Check(actor, binding);
            Assert.Equal("denied", Assert.Throws<ClubFailure>(() => demo.Mode.Check(actor, binding)).Code);
        }
        read.Mode.Check(actor, null);
        demo.Mode.Check(actor, null);
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() => signed.Mode.Check(actor, null)).Code);
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() => signed.Mode.Check(actor, default(BookingSelection))).Code);
        Assert.Equal("denied", Assert.Throws<ClubFailure>(() => demo.Mode.Check(actor, default(BookingSelection))).Code);
        foreach (var malformed in new[] { signed with { RequirePublic = true },
                     demo with { Actor = "admin" }, demo with { Actor = "coach" } })
            Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => malformed.Mode.Check(malformed.Actor, null)).Code);
    }

    [Fact]
    public void TheSameAssignmentRetainsItsSlotAcrossSessionsWithoutSharingItWithOtherClubsOrStaff()
    {
        var tenant = Guid.NewGuid();
        var venue = Guid.NewGuid();
        var account = Guid.NewGuid();
        var original = new BookingSelection(new(tenant, RoleScopeKind.Venue, venue), account);
        var key = CalendarPartition.For(original);
        Assert.Equal(key, CalendarPartition.For(new(new(tenant, RoleScopeKind.Venue, venue), account)));
        Guid[] keys = [
            key, CalendarPartition.For(original with { SubjectId = Guid.NewGuid() }),
            CalendarPartition.For(original with { Scope = original.Scope with { TenantId = Guid.NewGuid() } }),
            CalendarPartition.For(original with { Scope = original.Scope with { VenueId = Guid.NewGuid() } })
        ];
        Assert.Distinct(keys);
        Assert.Empty(keys.Intersect([tenant, venue, account, Guid.Empty]));
    }

    [Fact]
    public void NeverUseASharedFallbackForIncompleteAssignments()
    {
        var tenant = Guid.NewGuid();
        var account = Guid.NewGuid();
        BookingSelection[] invalid = [
            default, new(new(tenant, RoleScopeKind.Tenant), account),
            new(new(tenant, RoleScopeKind.Venue), account),
            new(new(Guid.Empty, RoleScopeKind.Venue, Guid.NewGuid()), account),
            new(new(tenant, RoleScopeKind.Venue, Guid.NewGuid()), Guid.Empty)
        ];
        foreach (var selection in invalid)
            Assert.Throws<ArgumentException>(() => CalendarPartition.For(selection));
    }
}

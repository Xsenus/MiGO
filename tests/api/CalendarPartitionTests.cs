using MiGO.Api.Modules.Access;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class CalendarPartitionTests
{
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

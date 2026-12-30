using MiGO.Api.Modules.Access;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class StandRolePolicyTests
{
    private static readonly Guid TenantA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Venue1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid Venue2 = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Actor = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly RoleScope A = new(TenantA, RoleScopeKind.Tenant);
    private static readonly RoleScope A1 = new(TenantA, RoleScopeKind.Venue, Venue1);
    private static readonly RoleScope A2 = new(TenantA, RoleScopeKind.Venue, Venue2);
    private static readonly RoleScope B1 = new(TenantB, RoleScopeKind.Venue, Venue1); // Совпадающий локальный ID.
    private static readonly RoleContext Person = new(A1, Actor, true);
    private static readonly RoleContext Public = new(A1, null, true);

    [Fact]
    public void SixRolesAreComparedWithEveryActionOfTheClosedFixtureMatrix()
    {
        var matrix = new (RoleContext Context, RoleAssignment Assignment, StandAction[] Allowed)[]
        {
            (Public, Viewer(), [StandAction.ReadPublishedCatalog, StandAction.ReadPublishedAvailability]),
            (Person, Grant(StandRole.Client, A), [StandAction.ReadOwnBooking, StandAction.ReadOwnOrder]),
            (Person, Grant(StandRole.Coach, A1), [StandAction.ReadCoachSchedule, StandAction.ReadApprovedRoster]),
            (Person, Grant(StandRole.VenueAdmin, A1, StandPermit.MoveVenueBooking), [StandAction.ReadVenueCalendar, StandAction.MoveVenueBooking]),
            (Person, Grant(StandRole.Finance, A1), [StandAction.ReadReconciliation]),
            (Person, Grant(StandRole.ClubOwner, A), [StandAction.ReadClubVenues, StandAction.ReadOwnClubRoleSummary]),
        };

        foreach (var (context, assignment, allowed) in matrix)
        foreach (var action in Enum.GetValues<StandAction>())
        {
            var result = StandRolePolicy.Allows(context, assignment, action, TargetFor(action));
            Assert.True(result == allowed.Contains(action), $"Роль {assignment.Role}, действие {action}: {result}");
        }
    }

    [Fact]
    public void SeparateTariffPermitOnlyCoversTheSelectedVenueAndAction()
    {
        foreach (var role in Enum.GetValues<StandRole>())
        foreach (var scope in new[] { A, A1, A2, B1 })
        {
            var ordinary = Grant(role, scope);
            Assert.False(StandRolePolicy.Allows(Person, ordinary, StandAction.ChangeTariff, new(A1)));
            var limited = ordinary with { Permit = StandPermit.ChangeTariff };
            foreach (var action in Enum.GetValues<StandAction>())
            {
                var expected = action == StandAction.ChangeTariff &&
                    (role == StandRole.ClubOwner && scope == A || role == StandRole.VenueAdmin && scope == A1);
                Assert.Equal(expected, StandRolePolicy.Allows(Person, limited, action, TargetFor(action)));
            }
        }

        var editor = Grant(StandRole.ClubOwner, A, StandPermit.ChangeTariff);
        foreach (var target in new RoleTarget[] { new(A), new(A2), new(B1), new(A1, Other),
                     new(A1, Evidence: TargetEvidence.Published), new(A1, Destination: A1) })
            Assert.False(StandRolePolicy.Allows(Person, editor, StandAction.ChangeTariff, target));
        Assert.False(StandRolePolicy.Allows(Person with { Scope = A }, editor, StandAction.ChangeTariff, new(A1)));
        Assert.False(StandRolePolicy.Allows(Person with { TenantActive = false }, editor, StandAction.ChangeTariff, new(A1)));
        Assert.False(StandRolePolicy.Allows(Person, editor with { Active = false }, StandAction.ChangeTariff, new(A1)));
        Assert.False(StandRolePolicy.Allows(Person, editor with { SubjectId = Other }, StandAction.ChangeTariff, new(A1)));
    }

    [Fact]
    public void CrossTenantBlocksAllPositiveRolesEvenWithSameLocalVenueAndSubject()
    {
        var cases = new (RoleContext Context, RoleAssignment Assignment, StandAction ValidAction)[]
        {
            (Public, Viewer(), StandAction.ReadPublishedAvailability),
            (Person, Grant(StandRole.Client, A), StandAction.ReadOwnBooking),
            (Person, Grant(StandRole.Coach, A1), StandAction.ReadCoachSchedule),
            (Person, Grant(StandRole.VenueAdmin, A1), StandAction.ReadVenueCalendar),
            (Person, Grant(StandRole.Finance, A), StandAction.ReadReconciliation),
            (Person, Grant(StandRole.ClubOwner, A), StandAction.ReadClubVenues)
        };
        foreach (var (ctx, grant, action) in cases)
        {
            var target = TargetFor(action);
            Assert.True(StandRolePolicy.Allows(ctx, grant, action, target));
            Assert.False(StandRolePolicy.Allows(ctx, grant, action, target with { Scope = B1 }));
            Assert.False(StandRolePolicy.Allows(ctx with { Scope = B1 }, grant, action, target with { Scope = B1 }));
        }

        var independent = Grant(StandRole.Client, new(TenantB, RoleScopeKind.Tenant));
        Assert.True(StandRolePolicy.Allows(Person with { Scope = B1 }, independent,
            StandAction.ReadOwnBooking, new(B1, Actor)));
    }

    [Fact]
    public void VenueGrantCannotBePromotedToWholeClubOrAnotherVenue()
    {
        var admin = Grant(StandRole.VenueAdmin, A1);
        Assert.True(StandRolePolicy.Allows(Person, admin, StandAction.ReadVenueCalendar, new(A1)));
        Assert.False(StandRolePolicy.Allows(Person, admin, StandAction.ReadVenueCalendar, new(A2)));
        Assert.False(StandRolePolicy.Allows(Person with { Scope = A }, admin, StandAction.ReadVenueCalendar, new(A1)));
        Assert.False(StandRolePolicy.Allows(Person with { Scope = A2 }, admin, StandAction.ReadVenueCalendar, new(A2)));
        Assert.False(StandRolePolicy.Allows(Person with { Scope = A }, admin with { Scope = A }, StandAction.ReadVenueCalendar, new(A2)));

        var coach = Grant(StandRole.Coach, A1);
        Assert.False(StandRolePolicy.Allows(Person with { Scope = A }, coach with { Scope = A },
            StandAction.ReadCoachSchedule, new(A1, Actor)));
    }

    [Fact]
    public void FinanceRequiresExplicitScopeAndDoesNotInheritExportsOrContactRights()
    {
        var finance = Grant(StandRole.Finance, A1);
        var clubContext = Person with { Scope = A };
        Assert.True(StandRolePolicy.Allows(Person, finance, StandAction.ReadReconciliation, new(A1)));
        Assert.False(StandRolePolicy.Allows(clubContext, finance, StandAction.ReadReconciliation, new(A)));
        Assert.False(StandRolePolicy.Allows(Person, finance, StandAction.ReadReconciliation, new(A)));
        Assert.True(StandRolePolicy.Allows(clubContext, finance with { Scope = A }, StandAction.ReadReconciliation, new(A)));
        Assert.True(StandRolePolicy.Allows(Person with { Scope = A2 }, finance with { Scope = A },
            StandAction.ReadReconciliation, new(A2)));
        Assert.False(StandRolePolicy.Allows(clubContext, finance with { Scope = A }, StandAction.ExportContacts, new(A)));
        Assert.False(StandRolePolicy.Allows(Person, finance, StandAction.ReadContacts, new(A1, Actor)));
        Assert.False(StandRolePolicy.Allows(Person, finance, StandAction.ConfirmRefund, new(A1)));
    }

    [Fact]
    public void BookingOrderAndApprovedRosterRemainBoundToTheRelatedSubject()
    {
        var player = Grant(StandRole.Client, A);
        foreach (var action in new[] { StandAction.ReadOwnOrder, StandAction.ReadOwnBooking })
        {
            Assert.True(StandRolePolicy.Allows(Person, player, action, new(A1, Actor)));
            Assert.False(StandRolePolicy.Allows(Person, player, action, new(A1, Other)));
            Assert.False(StandRolePolicy.Allows(Person, player, action, new(A1)));
        }

        var coach = Grant(StandRole.Coach, A1);
        Assert.True(StandRolePolicy.Allows(Person, coach, StandAction.ReadCoachSchedule, new(A1, Actor)));
        Assert.False(StandRolePolicy.Allows(Person, coach, StandAction.ReadCoachSchedule, new(A1, Other)));
        Assert.False(StandRolePolicy.Allows(Person, coach, StandAction.ReadApprovedRoster, new(A1, Actor)));
        Assert.True(StandRolePolicy.Allows(Person, coach, StandAction.ReadApprovedRoster, new(A1, Actor, TargetEvidence.ApprovedLimitedRoster)));
        Assert.False(StandRolePolicy.Allows(Person, coach, StandAction.ReadApprovedRoster, new(A1, Other, TargetEvidence.ApprovedLimitedRoster)));
        Assert.False(StandRolePolicy.Allows(Person, coach, StandAction.ReadContacts, new(A1, Actor, TargetEvidence.ApprovedLimitedRoster)));
    }

    [Fact]
    public void ExplicitMovePermitStillRequiresBothEndsOfTheSameAuthorizedVenue()
    {
        var limitedAdmin = Grant(StandRole.VenueAdmin, A1);
        var allowedAdmin = limitedAdmin with { Permit = StandPermit.MoveVenueBooking };
        Assert.False(StandRolePolicy.Allows(Person, limitedAdmin, StandAction.MoveVenueBooking, new(A1, Destination: A1)));
        Assert.True(StandRolePolicy.Allows(Person, allowedAdmin, StandAction.MoveVenueBooking, new(A1, Destination: A1)));
        Assert.False(StandRolePolicy.Allows(Person, allowedAdmin, StandAction.MoveVenueBooking, new(A1)));
        Assert.False(StandRolePolicy.Allows(Person, allowedAdmin, StandAction.MoveVenueBooking, new(A1, Destination: A2)));
        Assert.False(StandRolePolicy.Allows(Person, allowedAdmin, StandAction.MoveVenueBooking, new(A1, Destination: B1)));
        Assert.False(StandRolePolicy.Allows(Person, allowedAdmin, StandAction.MoveVenueBooking, new(A2, Destination: A1)));
        Assert.False(StandRolePolicy.Allows(Person, allowedAdmin, StandAction.CancelBooking, new(A1)));
    }

    [Fact]
    public void ViewerHasOnlyPublishedProjectionsAndOwnerIsNotAPlatformAdministrator()
    {
        Assert.True(StandRolePolicy.Allows(Public with { Scope = A }, Viewer(), StandAction.ReadPublishedCatalog,
            new(A, Evidence: TargetEvidence.Published)));
        Assert.False(StandRolePolicy.Allows(Public, Viewer(), StandAction.ReadPublishedCatalog, new(A1)));
        Assert.False(StandRolePolicy.Allows(Public, null, StandAction.ReadPublishedCatalog,
            new(A1, Evidence: TargetEvidence.Published)));
        Assert.False(StandRolePolicy.Allows(null, Viewer(), StandAction.ReadPublishedCatalog,
            new(A1, Evidence: TargetEvidence.Published)));
        Assert.False(StandRolePolicy.Allows(Public, Viewer(), StandAction.ReadPublishedAvailability,
            new(A1, Actor, TargetEvidence.Published)));
        Assert.False(StandRolePolicy.Allows(Public, Viewer(), StandAction.ReadOccupancyReason,
            new(A1, Evidence: TargetEvidence.Published)));

        var owner = Grant(StandRole.ClubOwner, A);
        var club = Person with { Scope = A };
        Assert.True(StandRolePolicy.Allows(club, owner, StandAction.ReadClubVenues, new(A)));
        Assert.True(StandRolePolicy.Allows(club, owner, StandAction.ReadOwnClubRoleSummary, new(A, Actor)));
        Assert.False(StandRolePolicy.Allows(club, owner, StandAction.ReadOwnClubRoleSummary, new(A, Other)));
        Assert.False(StandRolePolicy.Allows(club, owner, StandAction.ChangeRoles, new(A)));
        Assert.False(StandRolePolicy.Allows(club, owner, StandAction.AdministerPlatform, new(A)));
    }

    [Fact]
    public void MissingRevokedInactiveOrMalformedInputsFailClosed()
    {
        var client = Grant(StandRole.Client, A);
        var target = new RoleTarget(A1, Actor);
        Assert.False(StandRolePolicy.Allows(null, client, StandAction.ReadOwnBooking, target));
        Assert.False(StandRolePolicy.Allows(Person, null, StandAction.ReadOwnBooking, target));
        Assert.False(StandRolePolicy.Allows(Person with { TenantActive = false }, client, StandAction.ReadOwnBooking, target));
        Assert.False(StandRolePolicy.Allows(Person, client with { Active = false }, StandAction.ReadOwnBooking, target));
        Assert.False(StandRolePolicy.Allows(Person with { SubjectId = Other }, client, StandAction.ReadOwnBooking, target));
        Assert.False(StandRolePolicy.Allows(Person with { SubjectId = null }, client with { SubjectId = null }, StandAction.ReadOwnBooking, target));
        Assert.False(StandRolePolicy.Allows(Person with { SubjectId = Guid.Empty }, client with { SubjectId = Guid.Empty }, StandAction.ReadOwnBooking, target));
        Assert.False(StandRolePolicy.Allows(Person, client with { Role = (StandRole)99 }, StandAction.ReadOwnBooking, target));
        Assert.False(StandRolePolicy.Allows(Person, client, (StandAction)99, target));
        Assert.False(StandRolePolicy.Allows(Person, client, StandAction.ReadOwnBooking, target with { Evidence = (TargetEvidence)99 }));
        Assert.False(StandRolePolicy.Allows(Person, client with { Permit = (StandPermit)99 }, StandAction.ReadOwnBooking, target));
        Assert.False(StandRolePolicy.Allows(Person, client, StandAction.ReadOwnBooking, target with { Destination = A1 }));

        foreach (var invalid in new RoleScope[]
        {
            default, new(TenantA, RoleScopeKind.Venue), new(TenantA, RoleScopeKind.Tenant, Venue1),
            new(TenantA, RoleScopeKind.Venue, Guid.Empty), new(TenantA, (RoleScopeKind)99, Venue1),
            new(Guid.Empty, RoleScopeKind.Venue, Venue1)
        })
        {
            Assert.False(StandRolePolicy.Allows(Person with { Scope = invalid }, client, StandAction.ReadOwnBooking, target));
            Assert.False(StandRolePolicy.Allows(Person, client with { Scope = invalid }, StandAction.ReadOwnBooking, target));
            Assert.False(StandRolePolicy.Allows(Person, client, StandAction.ReadOwnBooking, target with { Scope = invalid }));
        }
    }

    private static RoleAssignment Viewer() => new(A, null, StandRole.Viewer, true);
    private static RoleAssignment Grant(StandRole role, RoleScope scope, StandPermit permit = StandPermit.None) =>
        new(scope, Actor, role, true, permit);

    private static RoleTarget TargetFor(StandAction action) => action switch
    {
        StandAction.ReadPublishedCatalog or StandAction.ReadPublishedAvailability or StandAction.ReadOccupancyReason =>
            new(A1, Evidence: TargetEvidence.Published),
        StandAction.ReadOwnBooking or StandAction.ReadOwnOrder or StandAction.ReadCoachSchedule or StandAction.ReadOwnClubRoleSummary =>
            new(A1, Actor),
        StandAction.ReadApprovedRoster => new(A1, Actor, TargetEvidence.ApprovedLimitedRoster),
        StandAction.MoveVenueBooking => new(A1, Destination: A1),
        _ => new(A1)
    };
}

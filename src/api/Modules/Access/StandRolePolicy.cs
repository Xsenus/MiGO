namespace MiGO.Api.Modules.Access;

internal enum RoleScopeKind { Unknown, Tenant, Venue }

internal readonly record struct RoleScope(Guid TenantId, RoleScopeKind Kind, Guid? VenueId = null)
{
    internal bool Valid => TenantId != Guid.Empty && (Kind switch
    {
        RoleScopeKind.Tenant => VenueId is null,
        RoleScopeKind.Venue => VenueId is Guid site && site != Guid.Empty,
        _ => false
    });

    internal bool Covers(RoleScope narrower) =>
        Valid && narrower.Valid && TenantId == narrower.TenantId &&
        (Kind == RoleScopeKind.Tenant || Kind == narrower.Kind && VenueId == narrower.VenueId);
}

internal enum StandRole
{
    Unknown, Viewer, Client, Coach, VenueAdmin, Finance, ClubOwner
}

internal enum StandPermit { None, MoveVenueBooking, ChangeTariff }

internal enum StandAction
{
    Unknown,
    ReadPublishedCatalog,
    ReadPublishedAvailability,
    ReadOwnBooking,
    ReadOwnOrder,
    ReadCoachSchedule,
    ReadApprovedRoster,
    ReadVenueCalendar,
    MoveVenueBooking,
    ReadReconciliation,
    ReadClubVenues,
    ReadOwnClubRoleSummary,
    ReadOccupancyReason,
    ReadContacts,
    ReadFullFinance,
    ExportContacts,
    CancelBooking,
    ChangeTariff,
    ConfirmRefund,
    ChangeRoles,
    AdministerPlatform
}

internal enum TargetEvidence { None, Published, ApprovedLimitedRoster }

// На входе факты доверенной серверной стороны. Эта функция не устанавливает tenant, членство или владение объектом.
internal readonly record struct RoleContext(RoleScope Scope, Guid? SubjectId, bool TenantActive);
internal readonly record struct RoleAssignment(
    RoleScope Scope, Guid? SubjectId, StandRole Role, bool Active, StandPermit Permit = StandPermit.None);
internal readonly record struct RoleTarget(
    RoleScope Scope, Guid? RelatedSubject = null, TargetEvidence Evidence = TargetEvidence.None, RoleScope? Destination = null);

internal static class StandRolePolicy
{
    internal static bool Allows(RoleContext? context, RoleAssignment? assignment, StandAction action, RoleTarget target)
    {
        if (context is not { TenantActive: true } ctx || assignment is not { Active: true } grant ||
            !grant.Scope.Covers(ctx.Scope) || !ctx.Scope.Covers(target.Scope) ||
            grant.SubjectId != ctx.SubjectId || !ValidAssignment(grant) ||
            target.RelatedSubject == Guid.Empty ||
            (action != StandAction.MoveVenueBooking && target.Destination is not null))
        {
            return false;
        }

        // Dedicated server assignment. It cannot also read calendars, move bookings or enumerate venues.
        if (grant.Permit == StandPermit.ChangeTariff)
            return action == StandAction.ChangeTariff && IsVenue(target) &&
                ctx.Scope == target.Scope && HasNoPersonalTarget(target);

        // Роли не наследуют возможности друг друга. Отсутствие allow означает отказ.
        return (grant.Role, action) switch
        {
            (StandRole.Viewer, StandAction.ReadPublishedCatalog) => IsPublished(target),
            (StandRole.Viewer, StandAction.ReadPublishedAvailability) => IsVenue(target) && IsPublished(target),

            (StandRole.Client, StandAction.ReadOwnBooking or StandAction.ReadOwnOrder) =>
                IsVenue(target) && IsRelated(grant, target, TargetEvidence.None),

            (StandRole.Coach, StandAction.ReadCoachSchedule) => IsVenue(target) && IsRelated(grant, target, TargetEvidence.None),
            (StandRole.Coach, StandAction.ReadApprovedRoster) =>
                IsVenue(target) && IsRelated(grant, target, TargetEvidence.ApprovedLimitedRoster),

            (StandRole.VenueAdmin, StandAction.ReadVenueCalendar) => IsVenue(target) && HasNoPersonalTarget(target),
            (StandRole.VenueAdmin, StandAction.MoveVenueBooking) =>
                grant.Permit == StandPermit.MoveVenueBooking && IsVenue(target) &&
                HasNoPersonalTarget(target) && target.Destination == target.Scope,

            (StandRole.Finance, StandAction.ReadReconciliation) => HasNoPersonalTarget(target),

            (StandRole.ClubOwner, StandAction.ReadClubVenues) => HasNoPersonalTarget(target),
            (StandRole.ClubOwner, StandAction.ReadOwnClubRoleSummary) => IsRelated(grant, target, TargetEvidence.None),
            _ => false
        };
    }

    private static bool ValidAssignment(RoleAssignment grant)
    {
        if (grant.Role == StandRole.Viewer)
            return grant.SubjectId is null && grant.Permit == StandPermit.None;

        if (grant.SubjectId is not Guid subject || subject == Guid.Empty)
            return false;

        return grant.Role switch
        {
            StandRole.Client or StandRole.Finance => grant.Permit == StandPermit.None,
            StandRole.Coach => grant.Scope.Kind == RoleScopeKind.Venue && grant.Permit == StandPermit.None,
            StandRole.VenueAdmin => grant.Scope.Kind == RoleScopeKind.Venue &&
                grant.Permit is StandPermit.None or StandPermit.MoveVenueBooking or StandPermit.ChangeTariff,
            StandRole.ClubOwner => grant.Scope.Kind == RoleScopeKind.Tenant &&
                grant.Permit is StandPermit.None or StandPermit.ChangeTariff,
            _ => false
        };
    }

    private static bool IsVenue(RoleTarget target) => target.Scope.Kind == RoleScopeKind.Venue;

    private static bool IsPublished(RoleTarget target) =>
        target.RelatedSubject is null && target.Evidence == TargetEvidence.Published;

    private static bool IsRelated(RoleAssignment grant, RoleTarget target, TargetEvidence expected) =>
        target.RelatedSubject is Guid subject && grant.SubjectId == subject && target.Evidence == expected;

    private static bool HasNoPersonalTarget(RoleTarget target) =>
        target.RelatedSubject is null && target.Evidence == TargetEvidence.None;
}

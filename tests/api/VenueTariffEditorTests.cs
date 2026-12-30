using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Operations;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class VenueTariffEditorTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), Venue = Guid.NewGuid(), Plan = Guid.NewGuid();
    private static readonly TariffScope Target = new(A, Venue, Plan);
    private static readonly TariffScope Other = new(B, Venue, Plan);
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly DateTimeOffset Day = new(2024, 3, 29, 22, 30, 0, TimeSpan.Zero); // March 29, 23:30
    private static readonly ScheduleWindow Spring = new(new(2024, 3, 31, 1, 30, 0, TimeSpan.FromHours(1)),
        new(2024, 3, 31, 3, 30, 0, TimeSpan.FromHours(2)));

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = Day;
        internal Action? Sample;
        public override DateTimeOffset GetUtcNow()
        {
            Sample?.Invoke();
            return Now;
        }
    }

    private static TariffOperator Staff(Guid club, StandRole role, Guid? account = null) =>
        new(new(Guid.NewGuid(), new(club, account ?? Guid.NewGuid())), role);

    private static RoleAssignment Permit(TariffOperator staff) => new(
        staff.Role == StandRole.ClubOwner ? new(staff.Session.Scope.TenantId, RoleScopeKind.Tenant)
            : new(staff.Session.Scope.TenantId, RoleScopeKind.Venue, Venue),
        staff.Session.Scope.AccountId, staff.Role, true, StandPermit.ChangeTariff);

    private readonly Clock clock = new();
    private readonly TariffOperator owner = Staff(A, StandRole.ClubOwner);
    private readonly TariffOperator admin = Staff(A, StandRole.VenueAdmin);
    private readonly TariffOperator colleague = Staff(A, StandRole.ClubOwner);
    private readonly TariffOperator anotherSession;
    private readonly TariffOperator otherOwner;
    private readonly VenueTariffEditor editor;
    private readonly VenueTariffAccess access;
    private readonly StandIdentityBoundary sessions;
    private readonly TariffSource source;
    private readonly StandAuditJournal audit;
    private readonly RateChange change;

    public VenueTariffEditorTests()
    {
        anotherSession = Staff(A, owner.Role, owner.Session.Scope.AccountId);
        otherOwner = Staff(B, owner.Role, owner.Session.Scope.AccountId);
        TariffOperator[] staff = [owner, admin, colleague, anotherSession, otherOwner];
        sessions = new(clock, staff.Select(s => new StandSessionFact(s.Session, Day.AddDays(-1), Day.AddYears(1))),
            staff.Select(s => s.Session.Scope), []);
        var id = Guid.NewGuid();
        TariffVersion Version(TariffScope scope) => TariffVersion.Create(scope, id, "XXX",
            [new(new(Day.AddDays(-1), Day.AddYears(1)), 1200)])!;
        source = new([Version(Target), Version(Other)]);
        audit = new([A, B], clock, 1, 4096);
        access = new(Target, 1, Berlin, true, [Permit(owner), Permit(admin), Permit(colleague)]);
        editor = new(Target, source, sessions, audit);
        change = new(Target, 1, id, "XXX", new(Spring, 1950));
    }

    private StandAuditRow[] Rows(Guid club) =>
        JsonSerializer.Deserialize<StandAuditSnapshot>(audit.Capture(club)!.Contents)!.Rows;

    [Fact]
    public void SameVenuePlanSubjectAndPriceIdsDoNotCrossTenantSessionOrRole()
    {
        Assert.Null(editor.Preview(owner, change));
        Assert.False(editor.TryRefresh(access with { Scope = Other }));
        Assert.True(editor.TryRefresh(access));
        Assert.False(editor.TryRefresh(access with { AdminEdit = true }));
        Assert.Null(editor.Preview(admin, change));
        Assert.Null(editor.Preview(otherOwner, change));
        Assert.Null(editor.Preview(owner, change with { Scope = Other }));
        Assert.Null(editor.Preview(owner, change with { Scope = Target with { PlanId = Guid.NewGuid() } }));
        Assert.Null(editor.Preview(owner, change with { Scope = Target with { VenueId = Guid.NewGuid() } }));
        var draft = editor.Preview(owner, change)!;
        Assert.NotNull(draft);
        foreach (var other in new[] { colleague, anotherSession, otherOwner, admin, owner with { Role = admin.Role } })
            Assert.Null(editor.Publish(other, draft));
        Assert.Empty(Rows(A));
        Assert.Same(draft.Before, source.Read(Target));
        Assert.Same(draft.After, editor.Publish(owner, draft));
        Assert.Same(draft.After, editor.Publish(owner, draft));
        Assert.Equal(new StandAuditRow(1, StandAuditKind.TariffVersionChanged, Day), Assert.Single(Rows(A)));
        Assert.Empty(Rows(B));
        Assert.Equal(1, source.Read(Other)!.Revision);
        sessions.RevokeMembership(owner.Session.Scope);
        Assert.Null(editor.Publish(owner, draft));
    }

    [Fact]
    public void ChangingRosterOrSettingsInvalidatesDraftsEvenAfterRestoringThePermission()
    {
        var granted = access with { AdminEdit = true };
        Assert.True(editor.TryRefresh(granted));
        var draft = editor.Preview(admin, change)!;
        Assert.NotNull(draft);
        Assert.True(editor.TryRefresh(access with { Revision = 2 }));
        Assert.Null(editor.Publish(admin, draft));
        Assert.Null(editor.Preview(admin, change));
        Assert.True(editor.TryRefresh(granted with { Revision = 3 }));
        Assert.Null(editor.Publish(admin, draft));
        Assert.True(editor.TryRefresh(granted with { Revision = 4, Editors = [Permit(colleague)] }));
        Assert.Null(editor.Preview(owner, change));
        Assert.Null(editor.Preview(admin, change));
        Assert.NotNull(editor.Preview(colleague, change));
        Assert.True(editor.TryRefresh(granted with { Revision = 5, TenantActive = false }));
        Assert.Null(editor.Preview(colleague, change));
        Assert.Null(editor.Preview(owner, change));
        Assert.Equal(1, source.Read(Target)!.Revision);
        Assert.Empty(Rows(A));
    }

    [Fact]
    public void NeitherExpiredNorRevokedAuthorityCanFinishADraft()
    {
        Assert.True(editor.TryRefresh(access));
        var first = editor.Preview(owner, change)!;
        var second = editor.Preview(colleague, change)!;
        sessions.RevokeMembership(colleague.Session.Scope);
        Assert.Null(editor.Publish(colleague, second));
        clock.Sample = () => sessions.RevokeSession(owner.Session.SessionId);
        Assert.Null(editor.Publish(owner, first));
        clock.Sample = null;
        Assert.Null(editor.Preview(owner, change));
        Assert.Null(editor.Publish(anotherSession, first));
        var shortSession = new StandIdentityBoundary(clock, [new(owner.Session, Day.AddMinutes(-1), Day.AddMinutes(1))],
            [owner.Session.Scope], []);
        var temporary = new VenueTariffEditor(Target, source, shortSession, audit);
        Assert.True(temporary.TryRefresh(access));
        var pending = temporary.Preview(owner, change)!;
        clock.Now = Day.AddMinutes(1);
        Assert.Null(temporary.Publish(owner, pending));
        Assert.Null(temporary.Preview(owner, change));
        Assert.Empty(Rows(A));
        Assert.Same(first.Before, source.Read(Target));
    }

    [Fact]
    public void MidnightUsesVenueDateAtBothStepsAndSameDayStillRequiresAFutureStart()
    {
        Assert.True(editor.TryRefresh(access));
        var start = new DateTimeOffset(2024, 3, 30, 0, 15, 0, TimeSpan.FromHours(1));
        var near = change with { Replacement = new(new(start, start.AddMinutes(15)), 1500) };
        var draft = editor.Preview(owner, near);
        Assert.NotNull(draft);
        clock.Now = start.AddMinutes(-15).ToUniversalTime();
        Assert.Null(editor.Publish(owner, draft));
        Assert.Null(editor.Preview(owner, near));
        Assert.True(editor.TryRefresh(access with { Revision = 2, SameDay = true }));
        var today = editor.Preview(owner, near);
        Assert.NotNull(today);
        clock.Now = start;
        Assert.Null(editor.Publish(owner, today));
        Assert.Null(editor.Preview(owner, near));
        Assert.Empty(Rows(A));
        Assert.NotNull(editor.Publish(owner, editor.Preview(owner, change)!));
    }

    [Fact]
    public void RejectsWrongLocalOffsetsAndPricesTheElapsedTimeAcrossBothClockChanges()
    {
        Assert.True(editor.TryRefresh(access));
        var skipped = Spring.Start.ToOffset(TimeSpan.FromHours(2));
        var invalidEnd = Spring.End.ToOffset(TimeSpan.FromHours(1));
        Assert.Null(editor.Preview(owner, change with { Replacement = new(new(skipped, Spring.End), 1950) }));
        Assert.Null(editor.Preview(owner, change with { Replacement = new(new(Spring.Start, invalidEnd), 1950) }));
        var first = new DateTimeOffset(2024, 10, 27, 2, 30, 0, TimeSpan.FromHours(2));
        var repeated = new ScheduleWindow(first, first.AddHours(1).ToOffset(TimeSpan.FromHours(1)));
        foreach (var period in new[] { Spring, repeated })
        {
            var draft = editor.Preview(owner, change with { Replacement = new(period, 1950) });
            Assert.NotNull(draft);
            Assert.Equal(1950L, TariffCalculator.Calculate(Target, draft.After.Active, period).Amount!.MinorUnits);
        }
    }

    [Fact]
    public void PricePinAuditLimitAndConflictingVersionCannotLeavePartialResults()
    {
        Assert.True(editor.TryRefresh(access));
        var first = editor.Preview(owner, change)!;
        var second = editor.Preview(colleague, change)!;
        using (var pin = source.TryPin(first.Before.Active!))
        {
            Assert.NotNull(pin);
            Assert.Null(editor.Publish(owner, first));
            Assert.Empty(Rows(A));
        }
        Assert.Same(first.After, editor.Publish(owner, first));
        Assert.Null(editor.Publish(colleague, second));
        var next = change with { Revision = 2, VersionId = first.After.Active!.Id, Replacement = new(Spring, 1600) };
        var later = editor.Preview(colleague, next);
        Assert.NotNull(later);
        Assert.Null(editor.Publish(colleague, later));
        Assert.Same(first.After, source.Read(Target));
        Assert.Single(Rows(A));
        Assert.Empty(Rows(B));
    }
}

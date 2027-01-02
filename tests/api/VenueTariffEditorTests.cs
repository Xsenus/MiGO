using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Operations;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class VenueTariffEditorTests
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
        new(new(Guid.NewGuid(), new(club, account ?? Guid.NewGuid())), new(club, RoleScopeKind.Venue, Venue), role);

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

    private StandAuditRow[] Rows(Guid club, StandAuditJournal? journal = null) =>
        JsonSerializer.Deserialize<StandAuditSnapshot>((journal ?? audit).Capture(club)!.Contents)!.Rows;

    private RateChange Later(long price = 900) => change with
    {
        Replacement = new(new(Spring.End.AddHours(6), Spring.End.AddHours(7)), price)
    };

    [Fact]
    public void RecordedStaffGroupIsInTheArchiveAndTheAuditExactlyOnce()
    {
        var log = new StandAuditJournal([A, B], clock, 4, 4096);
        var publisher = new TariffSource([source.Read(Target)!.Active!, source.Read(Other)!.Active!], archiveCapacity: 2);
        var writer = new VenueTariffEditor(Target, publisher, sessions, log);
        Assert.True(writer.TryRefresh(access));
        var saved = writer.PreviewRates(owner, [Later(0), change])!;
        var stale = writer.Preview(colleague, change)!;
        var initial = publisher.Capture(Target)!;
        var other = publisher.Capture(Other)!;
        using (publisher.TryPin(saved.Before.Active!)!)
        {
            Assert.Null(writer.Publish(owner, saved));
            Assert.Empty(Rows(A, log));
            Assert.Equal(initial.Contents, publisher.Capture(Target)!.Contents);
        }
        Assert.Same(saved.After, writer.Publish(owner, saved));
        Assert.Null(writer.Publish(colleague, stale));
        Assert.Same(saved.After, writer.Publish(owner, saved));
        var data = publisher.Capture(Target)!;
        var history = TariffArchive.Restore(Target, data.Manifest, data.Contents)!;
        var original = history.Publications[0].Active;
        var current = history.Reader.Read(Target)!.Active;
        Assert.Equal(2, history.Publications.Count);
        Assert.Equal(1200, TariffCalculator.Calculate(Target, original, Spring).Amount!.MinorUnits);
        Assert.Equal(1950, TariffCalculator.Calculate(Target, current, Spring).Amount!.MinorUnits);
        Assert.Equal(0, TariffCalculator.Calculate(Target, current, Later().Replacement.Window).Amount!.MinorUnits);
        var overflow = writer.Preview(owner, Later(300) with { Revision = 2, VersionId = current!.Id })!;
        Assert.Null(writer.Publish(owner, overflow));
        Assert.Single(Rows(A, log));
        Assert.Empty(Rows(B, log));
        Assert.Equal(data.Contents, publisher.Capture(Target)!.Contents);
        Assert.Equal(other.Contents, publisher.Capture(Other)!.Contents);
        Assert.True(publisher.TryPublish(Other, 1, null));
        Assert.Null(history.Reader.Read(Other));
        Assert.Null(history.Reader.PreviewRate(Target, change, clock));
    }

    [Fact]
    public void SeparateDraftsCannotChangeTwoWindowsFromTheSameRevision()
    {
        var log = new StandAuditJournal([A], clock, 4, 4096);
        var single = new VenueTariffEditor(Target, source, sessions, log);
        Assert.True(single.TryRefresh(access));
        var morning = single.Preview(owner, change)!;
        var evening = single.Preview(owner, Later())!;
        Assert.Same(morning.After, single.Publish(owner, morning));
        Assert.Null(single.Publish(owner, evening));
        var current = source.Read(Target)!.Active;
        Assert.Equal(1950L, TariffCalculator.Calculate(Target, current, Spring).Amount!.MinorUnits);
        Assert.Equal(1200L, TariffCalculator.Calculate(Target, current, Later().Replacement.Window).Amount!.MinorUnits);
        Assert.Single(Rows(A, log));
    }

    [Fact]
    public void OneStaffDraftPublishesBothPricesOnceAndOwnsItsInputs()
    {
        Assert.True(editor.TryRefresh(access));
        RateChange[] requests = [Later(0), change];
        var draft = editor.PreviewRates(owner, requests);
        Assert.NotNull(draft);
        Array.Clear(requests);
        Assert.Equal([change.Replacement, Later(0).Replacement], draft.Replacements);
        Assert.Same(draft.Before, source.Read(Target));
        Assert.Null(editor.Publish(anotherSession, draft));
        using (var pin = source.TryPin(draft.Before.Active!))
        {
            Assert.NotNull(pin);
            Assert.Null(editor.Publish(owner, draft));
            Assert.Same(draft.Before, source.Read(Target));
            Assert.Empty(Rows(A));
        }
        Assert.Same(draft.After, editor.Publish(owner, draft));
        Assert.Same(draft.After, editor.Publish(owner, draft));
        Assert.Equal(2, draft.After.Revision);
        var version = source.Read(Target)!.Active;
        Assert.Equal(1950L, TariffCalculator.Calculate(Target, version, Spring).Amount!.MinorUnits);
        Assert.Equal(0L, TariffCalculator.Calculate(Target, version, Later().Replacement.Window).Amount!.MinorUnits);
        Assert.Equal(1200L, TariffCalculator.Calculate(Target, version,
            new(Spring.End, Spring.End.AddHours(1))).Amount!.MinorUnits);
        Assert.Equal(new StandAuditRow(1, StandAuditKind.TariffVersionChanged, Day), Assert.Single(Rows(A)));
        Assert.Empty(Rows(B));
        Assert.Equal(1, source.Read(Other)!.Revision);
    }

    [Fact]
    public void EveryRowRequiresTheSamePlanEditionAndValidLocalTimes()
    {
        Assert.True(editor.TryRefresh(access));
        var later = Later();
        var window = later.Replacement.Window;
        var before = source.Read(Target);
        foreach (var invalid in new[]
        {
            later with { Scope = Other }, later with { Scope = Target with { VenueId = Guid.NewGuid() } },
            later with { Scope = Target with { PlanId = Guid.NewGuid() } },
            later with { Revision = 2 }, later with { Currency = "USD" }, later with { VersionId = Guid.NewGuid() },
            later with { Replacement = new(window with { Start = window.Start.ToUniversalTime() }, 900) },
            later with { Replacement = new(window with { End = window.End.ToUniversalTime() }, 900) },
            later with { Replacement = new(window with { Start = Spring.End.AddTicks(-1) }, 900) },
            Later(-1), Later(1200), change, default
        })
            Assert.Null(editor.PreviewRates(owner, [change, invalid]));
        Assert.Null(editor.PreviewRates(owner, []));
        Assert.Null(editor.PreviewRates(otherOwner, [change, later]));
        Assert.Same(before, source.Read(Target));
        Assert.Empty(Rows(A));
        Assert.Empty(Rows(B));
    }

    [Fact]
    public void FirstStartAndRevocationInvalidateTheEntireDraft()
    {
        Assert.True(editor.TryRefresh(access with { AdminEdit = true, SameDay = true }));
        var pending = editor.PreviewRates(admin, [Later(), change])!;
        var own = editor.PreviewRates(owner, [Later(), change])!;
        Assert.NotNull(pending);
        Assert.NotNull(own);
        sessions.RevokeSession(admin.Session.SessionId);
        Assert.Null(editor.Publish(admin, pending));
        clock.Now = Spring.Start.ToUniversalTime();
        Assert.Null(editor.Publish(owner, own));
        Assert.Null(editor.PreviewRates(owner, [Later(), change]));
        Assert.NotNull(editor.Preview(owner, Later()));
        Assert.Same(own.Before, source.Read(Target));
        Assert.Empty(Rows(A));
    }

    [Fact]
    public async Task CompetingBatchesNeverMixMorningAndEveningPrices()
    {
        var log = new StandAuditJournal([A], clock, 4, 4096);
        var shared = new VenueTariffEditor(Target, source, sessions, log);
        Assert.True(shared.TryRefresh(access with { AdminEdit = true }));
        var requests = new[] { owner, admin, colleague }.Select((staff, i) =>
            (Staff: staff, Draft: shared.PreviewRates(staff,
                [change with { Replacement = new(Spring, 1500 + i) }, Later(900 + i)])!)).ToArray();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = requests.Select(async entry =>
        {
            await gate.Task;
            return shared.Publish(entry.Staff, entry.Draft);
        }).ToArray();
        gate.SetResult();
        var winner = Assert.Single(await Task.WhenAll(tasks), item => item is not null);
        Assert.Same(winner, source.Read(Target));
        var prices = winner!.Active!.Rates;
        Assert.Equal(5, prices.Count);
        Assert.Equal(prices[1].MinorUnitsPerHour - 600, prices[3].MinorUnitsPerHour);
        Assert.Single(Rows(A, log));
    }

    [Fact]
    public void BothOccurrencesOfAnAutumnHourCanHaveDifferentRatesInOneDraft()
    {
        Assert.True(editor.TryRefresh(access));
        RateChange HalfHour(int offset, long rate)
        {
            var start = new DateTimeOffset(2024, 10, 27, 2, 10, 0, TimeSpan.FromHours(offset));
            return change with { Replacement = new(new(start, start.AddMinutes(30)), rate) };
        }
        var first = HalfHour(2, 2000);
        var second = HalfHour(1, 800);
        var draft = editor.PreviewRates(owner, [second, first]);
        Assert.NotNull(draft);
        Assert.Same(draft.After, editor.Publish(owner, draft));
        var active = source.Read(Target)!.Active;
        Assert.Equal(1000L, TariffCalculator.Calculate(Target, active, first.Replacement.Window).Amount!.MinorUnits);
        Assert.Equal(400L, TariffCalculator.Calculate(Target, active, second.Replacement.Window).Amount!.MinorUnits);
        Assert.Single(Rows(A));
    }

    [Fact]
    public void ClubOwnerMustExplicitlySelectTheTargetVenueBeforePreview()
    {
        Assert.True(editor.TryRefresh(access));
        var correct = editor.Preview(owner, change)!;
        foreach (var elsewhere in new RoleScope[] { default, new(A, RoleScopeKind.Tenant),
                     new(A, RoleScopeKind.Venue, Guid.NewGuid()), new(B, RoleScopeKind.Venue, Venue) })
        {
            var switched = owner with { SelectedVenue = elsewhere };
            Assert.Null(editor.Preview(switched, change));
            Assert.Null(editor.Publish(switched, correct));
        }
        Assert.Empty(Rows(A));
        Assert.Same(correct.Before, source.Read(Target));
    }

    [Fact]
    public async Task CompetingStaffObtainOneRevisionAndOnlyTheWinnerCanRepeat()
    {
        var log = new StandAuditJournal([A, B], clock, 8, 4096);
        var shared = new VenueTariffEditor(Target, source, sessions, log);
        Assert.True(shared.TryRefresh(access with { AdminEdit = true }));
        var pending = new[] { owner, admin, colleague }.Select((staff, index) =>
            (Staff: staff, Draft: shared.Preview(staff, change with { Replacement = new(Spring, 1500 + index) })!)).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = pending.Select(async item =>
        {
            await start.Task;
            return shared.Publish(item.Staff, item.Draft);
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(requests);
        var winner = Assert.Single(results, result => result is not null);
        Assert.Same(winner, source.Read(Target));
        Assert.Equal(2, winner!.Revision);
        foreach (var item in pending)
        {
            var replay = shared.Publish(item.Staff, item.Draft);
            if (item.Draft.After == winner) Assert.Same(winner, replay);
            else Assert.Null(replay);
        }
        Assert.Single(Rows(A, log));
        Assert.Empty(Rows(B, log));
    }

    [Fact]
    public void AdminCanApplyOnlyAnExplicitGrantToTheMatchingVenueWithRoomInTheJournal()
    {
        var config = access with { AdminEdit = true, Editors = [Permit(admin)] };
        Assert.True(editor.TryRefresh(config));
        config.Editors[0] = Permit(colleague);
        Assert.Null(editor.Preview(colleague, change));
        var draft = editor.Preview(admin, change);
        Assert.NotNull(draft);
        var elsewhere = Permit(admin) with { Scope = new(A, RoleScopeKind.Venue, Guid.NewGuid()) };
        Assert.True(editor.TryRefresh(config with { Revision = 2, Editors = [elsewhere] }));
        Assert.Null(editor.Preview(admin, change));
        Assert.Null(editor.Publish(admin, draft));
        foreach (var log in new[] { new StandAuditJournal([B], clock, 4, 4096),
                     new StandAuditJournal([A], clock, 4, 90) })
        {
            var isolated = new VenueTariffEditor(Target, source, sessions, log);
            Assert.True(isolated.TryRefresh(access with { AdminEdit = true }));
            Assert.Null(isolated.Publish(admin, isolated.Preview(admin, change)!));
            Assert.Same(draft.Before, source.Read(Target));
        }
        Assert.True(editor.TryRefresh(access with { Revision = 3, AdminEdit = true }));
        var fresh = editor.Preview(admin, change)!;
        Assert.Same(fresh.After, editor.Publish(admin, fresh));
        Assert.Single(Rows(A));
    }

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

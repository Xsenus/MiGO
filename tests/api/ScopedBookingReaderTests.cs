using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ScopedBookingReaderTests
{
    private static readonly Guid ClubA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid ClubB = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Venue1 = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly RoleScope A1 = new(ClubA, RoleScopeKind.Venue, Venue1);
    private static readonly RoleScope A2 = new(ClubA, RoleScopeKind.Venue, Guid.Parse("20000000-0000-0000-0000-000000000002"));
    private static readonly RoleScope B1 = new(ClubB, RoleScopeKind.Venue, Venue1);
    private static readonly Guid Actor = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("30000000-0000-0000-0000-000000000002");
    private static readonly BookingSelection Here = new(A1, Actor);
    private static readonly DateTimeOffset Day = new(2027, 1, 20, 0, 0, 0, TimeSpan.Zero);
    private const BookingReadView Own = BookingReadView.ClientOwn;

    [Fact]
    public async Task OwnListAndReopenUseTheSameScopeAndSanitizedProjection()
    {
        var source = new Fixture(Here, StandRole.Client,
            Row(A1, 30, 100, Actor), Row(A1, 20, 70, Other), Row(B1, 30, 80, Actor), Row(A1, 10, 100, Actor));
        var reader = new ScopedBookingReader(source);
        var page = Page(await reader.ReadListAsync(Here, Own, 10, null, null, default));
        Assert.Equal([Id(10), Id(30)], page.Rows.Select(row => row.Id));
        Assert.Null(page.Next);
        Assert.Equal(["authority", "bookings", "authority"], source.Trace);
        var listDemand = Assert.Single(source.Demands);
        Assert.Equal(Here, listDemand.Selection);
        Assert.Equal(257, listDemand.Take);
        Assert.Null(listDemand.BookingId);

        var opened = await reader.ReadObjectAsync(Here, Own, Id(30), default);
        Assert.Equal(ScopedReadStatus.Found, opened.Status);
        Assert.Equal(page.Rows[1], opened.Row);
        Missing(await reader.ReadObjectAsync(Here, Own, Id(20), default));
        var json = JsonSerializer.Serialize(page.Rows[0]);
        using var dto = JsonDocument.Parse(json);
        Assert.Equal(["Id", "Window", "State"], dto.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.DoesNotContain(Actor.ToString(), json);
        Assert.DoesNotContain(Other.ToString(), json);
    }

    [Fact]
    public async Task SerializedWholePageWithInternalCursorDoesNotExposeAuthorityFacts()
    {
        const long accessRevision = 739416;
        const long dataRevision = 941357;
        var source = new Fixture(Here, StandRole.Client, Row(A1, 10, 100, Actor), Row(A1, 20, 110, Actor));
        source.Set(Here, StandRole.Client, access: accessRevision, data: dataRevision);
        var reader = new ScopedBookingReader(source);
        var page = Page(await reader.ReadListAsync(Here, Own, 1, null, null, default));
        var cursor = Assert.IsType<BookingCursor>(page.Next);
        Assert.Equal(Here, cursor.Selection);
        Assert.Equal(accessRevision, cursor.AccessRevision);
        Assert.Equal(dataRevision, cursor.DataRevision);

        var json = JsonSerializer.Serialize(page);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(["Rows"], document.RootElement.EnumerateObject().Select(property => property.Name));
        var row = Assert.Single(document.RootElement.GetProperty("Rows").EnumerateArray());
        Assert.Equal(["Id", "Window", "State"], row.EnumerateObject().Select(property => property.Name));
        foreach (var fragment in new[]
        {
            ClubA.ToString(), Venue1.ToString(), Actor.ToString(), "739416", "941357",
            "Selection", "SubjectId", "AccessRevision", "DataRevision"
        })
            Assert.DoesNotContain(fragment, json);
    }

    [Fact]
    public async Task SyntheticSourceAppliesScopeBeforeItsLimitEvenWithForeignRowsAhead()
    {
        var source = new Fixture(Here, StandRole.Client);
        // Каждый вид чужих строк превышает Take; при фильтрации после .Take() свои строки потеряются.
        source.Rows.AddRange(Enumerable.Range(1, 260).Select(n => Row(A1, n, n, Other)));
        source.Rows.AddRange(Enumerable.Range(261, 260).Select(n => Row(B1, n, n, Actor)));
        source.Rows.Add(Row(A1, 601, 120, Actor));
        source.Rows.Add(Row(A1, 600, 90, Actor));

        var reader = new ScopedBookingReader(source);
        var page = Page(await reader.ReadListAsync(Here, Own, 2, null, null, default));
        Assert.Equal([Id(600), Id(601)], page.Rows.Select(row => row.Id));
        Assert.Null(page.Next);
        var demand = Assert.Single(source.Demands);
        Assert.Equal(Here, demand.Selection);
        Assert.Equal(257, demand.Take);
        Assert.Equal(["authority", "bookings", "authority"], source.Trace);
    }

    [Fact]
    public async Task OwnWindowPagesBelongToOneClientAndVenueEvenWhenLocalIdsMatch()
    {
        var window = new ScheduleWindow(Day.AddMinutes(100), Day.AddMinutes(110));
        var source = new Fixture(Here, StandRole.Client,
            Row(A1, 1, 95, Actor), Row(A1, 2, 105, Actor), Row(A1, 3, 100, Other, Actor),
            Row(A1, 4, 90, Actor), Row(A2, 1, 95, Actor), Row(B1, 1, 95, Actor));
        var reader = new ScopedBookingReader(source);
        var first = Page(await reader.ReadOwnWindowAsync(Here, window, 1, null, null, default));
        Assert.Equal(Id(1), Assert.Single(first.Rows).Id);
        var cursor = Assert.IsType<BookingCursor>(first.Next);
        Assert.Equal(Own, cursor.View);
        Assert.Equal(window, cursor.Window);
        var last = Page(await reader.ReadOwnWindowAsync(Here, window, 1, null, cursor, default));
        Assert.Equal(Id(2), Assert.Single(last.Rows).Id);
        Assert.Null(last.Next);

        var reads = source.Demands.Count;
        foreach (var selection in new BookingSelection[] { new(A1, Other), new(A2, Actor), new(B1, Actor) })
        {
            source.Set(selection, StandRole.Client);
            Missing(await reader.ReadOwnWindowAsync(selection, window, 1, null, cursor, default));
        }
        Missing(await reader.ReadOwnWindowAsync(Here, window with { Start = Day }, 1, null, cursor, default));
        source.Set(Here, StandRole.VenueAdmin);
        Missing(await reader.ReadOwnWindowAsync(Here, window, 1, null, null, default));
        Missing(await reader.ReadWindowAsync(Here, window, 1, null, cursor, default));
        Assert.Equal(reads, source.Demands.Count);
    }

    [Fact]
    public async Task OwnWindowRejectsForeignFactsEvenWhenTheFilterWouldHideThem()
    {
        var window = new ScheduleWindow(Day, Day.AddHours(1));
        var own = Row(A1, 1, 10, Actor);
        var source = new Fixture(Here, StandRole.Client, own, Row(A1, 3, 15, Actor, state: ReadBookingState.Held));
        var reader = new ScopedBookingReader(source);
        var page = Page(await reader.ReadOwnWindowAsync(Here, window, 1, ReadBookingState.Confirmed, null, default));
        Assert.Equal(own.Id, Assert.Single(page.Rows).Id);
        Assert.Null(page.Next);
        var other = Row(A1, 2, 20, Other, Actor, ReadBookingState.Held);
        foreach (var foreign in new[] { other, other with { Scope = B1, ClientId = Actor } })
        {
            source.Override = demand => Batch(demand, own, foreign);
            Missing(await reader.ReadOwnWindowAsync(Here, window, 1, ReadBookingState.Confirmed, null, default));
        }
    }

    [Fact]
    public async Task CoachWindowPagesFollowAssignmentsAndCannotContinueUnderAnotherRole()
    {
        var window = new ScheduleWindow(Day.AddMinutes(100), Day.AddMinutes(110));
        var source = new Fixture(Here, StandRole.Coach,
            Row(A1, 1, 95, Other, Actor), Row(A1, 2, 105, Other, Actor) with { ClientId = null },
            Row(A1, 3, 100, Actor, Other), Row(A1, 4, 100, Actor), Row(A1, 5, 110, Other, Actor),
            Row(A2, 1, 95, Other, Actor), Row(B1, 1, 95, Other, Actor));
        var reader = new ScopedBookingReader(source);
        var first = Page(await reader.ReadCoachWindowAsync(Here, window, 1, null, null, default));
        Assert.Equal(Id(1), Assert.Single(first.Rows).Id);
        var cursor = Assert.IsType<BookingCursor>(first.Next);
        Assert.Equal(BookingReadView.CoachOwn, cursor.View);
        Assert.Equal(window, cursor.Window);
        var last = Page(await reader.ReadCoachWindowAsync(Here, window, 1, null, cursor, default));
        Assert.Equal(Id(2), Assert.Single(last.Rows).Id);
        Assert.Null(last.Next);

        var reads = source.Demands.Count;
        source.Set(Here, StandRole.Client);
        Missing(await reader.ReadCoachWindowAsync(Here, window, 1, null, null, default));
        Missing(await reader.ReadOwnWindowAsync(Here, window, 1, null, cursor, default));
        source.Set(Here, StandRole.VenueAdmin);
        Missing(await reader.ReadWindowAsync(Here, window, 1, null, cursor, default));
        Assert.Equal(reads, source.Demands.Count);
    }

    [Fact]
    public async Task OnlyCoachProjectionMayOmitClientAndItStillRequiresTheExactCoachAndVenue()
    {
        var window = new ScheduleWindow(Day, Day.AddHours(1));
        var assigned = Row(A1, 1, 10, Other, Actor) with { ClientId = null };
        var source = new Fixture(Here, StandRole.Coach, assigned);
        var reader = new ScopedBookingReader(source);
        var clientOnly = Row(A1, 2, 20, Actor);
        foreach (var invalid in new[]
        {
            clientOnly, clientOnly with { CoachId = Other }, clientOnly with { CoachId = Guid.Empty },
            assigned with { Id = Id(2), Scope = A2 }, assigned with { Id = Id(2), Scope = B1 }
        })
        {
            source.Override = demand => Batch(demand, assigned, invalid);
            Missing(await reader.ReadCoachWindowAsync(Here, window, 1, null, null, default));
        }

        source.Override = demand => Batch(demand, assigned);
        source.Set(Here, StandRole.Client);
        Missing(await reader.ReadOwnWindowAsync(Here, window, 1, null, null, default));
        source.Set(Here, StandRole.VenueAdmin);
        Missing(await reader.ReadWindowAsync(Here, window, 1, null, null, default));
    }

    [Fact]
    public async Task VenueWindowKeepsFullOverlappingBookingsAndExcludesAdjacentRowsBeforeLimit()
    {
        var window = new ScheduleWindow(Day.AddMinutes(100), Day.AddMinutes(110));
        var source = new Fixture(Here, StandRole.VenueAdmin, Row(B1, 1, 95, Actor), Row(A2, 2, 105, Other));
        source.Rows.AddRange(Enumerable.Range(3, 260).Select(i => Row(A1, i, i % 2 == 0 ? 90 : 110, Actor)));
        var left = Row(A1, 1, 95, Actor);
        var right = Row(A1, 2, 105, Other);
        source.Rows.AddRange([right, left]);

        var page = Page(await new ScopedBookingReader(source).ReadWindowAsync(Here, window, 10, null, null, default));
        Assert.Equal([left.Window, right.Window], page.Rows.Select(row => row.Window));
        Assert.Null(page.Next);
        Assert.Equal(["authority", "bookings", "authority"], source.Trace);
        var demand = Assert.Single(source.Demands);
        Assert.Equal(BookingReadView.VenueCalendar, demand.View);
        Assert.Equal(window, demand.Window);
        Assert.Equal(257, demand.Take);
    }

    [Fact]
    public async Task VenueCursorRequiresBothWindowInstantsEvenWhenTheAnchorStillMatches()
    {
        var source = new Fixture(Here, StandRole.VenueAdmin, Row(A1, 1, 95, Actor), Row(A1, 2, 105, Other));
        var reader = new ScopedBookingReader(source);
        var window = new ScheduleWindow(Day.AddMinutes(100), Day.AddMinutes(110));
        var first = Page(await reader.ReadWindowAsync(Here, window, 1, null, null, default));
        var cursor = Assert.IsType<BookingCursor>(first.Next);
        Assert.Equal(window, cursor.Window);
        var offset = TimeSpan.FromHours(3);
        var same = new ScheduleWindow(window.Start.ToOffset(offset), window.End.ToOffset(offset));
        var second = Page(await reader.ReadWindowAsync(Here, same, 1, null, cursor, default));
        Assert.Equal(Id(2), Assert.Single(second.Rows).Id);
        Assert.Null(second.Next);

        var all = Page(await reader.ReadListAsync(Here, BookingReadView.VenueCalendar, 1, null, null, default));
        var unbounded = Assert.IsType<BookingCursor>(all.Next);
        Assert.Null(unbounded.Window);
        var reads = source.Demands.Count;
        Missing(await reader.ReadWindowAsync(Here, window with { Start = Day }, 1, null, cursor, default));
        Missing(await reader.ReadWindowAsync(Here, window with { End = Day.AddHours(2) }, 1, null, cursor, default));
        Missing(await reader.ReadWindowAsync(Here, window, 1, null, unbounded, default));
        Missing(await reader.ReadListAsync(Here, BookingReadView.VenueCalendar, 1, null, cursor, default));
        Assert.Equal(reads, source.Demands.Count);
    }

    [Fact]
    public async Task VenueWindowRejectsMismatchedDemandAndOutOfWindowRowsEvenBeforeStatusFilter()
    {
        var source = new Fixture(Here, StandRole.VenueAdmin);
        var reader = new ScopedBookingReader(source);
        var window = new ScheduleWindow(Day, Day.AddHours(1));
        var good = Row(A1, 1, 10, Actor);
        source.Override = demand => Batch(demand with { Window = null }, good);
        Missing(await reader.ReadWindowAsync(Here, window, 1, null, null, default));
        source.Override = demand => Batch(demand, good with { Scope = B1 });
        Missing(await reader.ReadWindowAsync(Here, window, 1, null, null, default));
        source.Override = demand => Batch(demand, good, Row(A1, 2, 60, Other, state: ReadBookingState.Held));
        Missing(await reader.ReadWindowAsync(Here, window, 1, ReadBookingState.Confirmed, null, default));
    }

    [Fact]
    public async Task InvalidVenueWindowsStopBeforeAuthorityLookup()
    {
        var source = new Fixture(Here, StandRole.VenueAdmin);
        var reader = new ScopedBookingReader(source);
        var end = Day + ScheduleReadLimits.WindowSpan;
        foreach (var invalid in new ScheduleWindow[]
        {
            new(Day, Day), new(end, Day), new(Day, end.AddMicroseconds(1)),
            new(Day.AddTicks(1), end), new(Day, end.AddTicks(-1)),
            new(DateTimeOffset.MinValue, DateTimeOffset.MinValue.AddMinutes(1))
        })
            Missing(await reader.ReadWindowAsync(Here, invalid, 1, null, null, default));
        Assert.Empty(source.Trace);
        Assert.Empty(Page(await reader.ReadWindowAsync(Here, new(Day, end), 1, null, null, default)).Rows);
    }

    [Fact]
    public async Task SwitchesScopeAndReadsSameLocalIdOnlyFromNewAuthorizedVenue()
    {
        var scopeA2 = new BookingSelection(A2, Actor);
        var scopeB1 = new BookingSelection(B1, Actor);
        var source = new Fixture(Here, StandRole.Client, Row(A1, 10, 100, Actor),
            Row(A2, 10, 200, Actor), Row(B1, 10, 300, Actor));
        var reader = new ScopedBookingReader(source);
        Assert.Equal(Day.AddMinutes(100), (await reader.ReadObjectAsync(Here, Own, Id(10), default)).Row?.Window.Start);
        Missing(await reader.ReadObjectAsync(scopeB1, Own, Id(10), default));
        Missing(await reader.ReadObjectAsync(scopeA2, Own, Id(10), default));

        source.Set(scopeA2, StandRole.Client);
        source.Set(scopeB1, StandRole.Client);
        Assert.Equal(Day.AddMinutes(200), (await reader.ReadObjectAsync(scopeA2, Own, Id(10), default)).Row?.Window.Start);
        Assert.Equal(Day.AddMinutes(300), (await reader.ReadObjectAsync(scopeB1, Own, Id(10), default)).Row?.Window.Start);
        Assert.Equal([Here, scopeA2, scopeB1], source.Demands.Select(item => item.Selection));

        // Ошибочный запрос источника вернул другую область при том же локальном ID и совпадающем клиенте.
        source.Override = demand => Batch(demand, Row(B1, 10, 300, Actor));
        Missing(await reader.ReadObjectAsync(Here, Own, Id(10), default));
    }

    [Fact]
    public async Task CoachAndVenueViewsCannotBeChosenToWidenClientScope()
    {
        var facts = new Fixture(Here, StandRole.Client,
            Row(A1, 10, 100, Actor, Other), Row(A1, 20, 200, Other, Actor), Row(A2, 30, 300, Other, Actor));
        var reader = new ScopedBookingReader(facts);
        Missing(await reader.ReadListAsync(Here, BookingReadView.CoachOwn, 10, null, null, default));
        Missing(await reader.ReadListAsync(Here, BookingReadView.VenueCalendar, 10, null, null, default));
        Missing(await reader.ReadWindowAsync(Here, new(Day, Day.AddDays(1)), 10, null, null, default));
        Assert.Empty(facts.Demands);

        facts.Set(Here, StandRole.Coach);
        var ownSchedule = Page(await reader.ReadListAsync(Here, BookingReadView.CoachOwn, 10, null, null, default));
        Assert.Equal(Id(20), Assert.Single(ownSchedule.Rows).Id);
        Assert.Equal(ownSchedule.Rows[0], (await reader.ReadObjectAsync(Here, BookingReadView.CoachOwn, Id(20), default)).Row);
        Missing(await reader.ReadObjectAsync(Here, BookingReadView.CoachOwn, Id(10), default));

        facts.Set(Here, StandRole.VenueAdmin);
        Assert.Equal([Id(10), Id(20)], Page(await reader.ReadListAsync(Here, BookingReadView.VenueCalendar,
            10, null, null, default)).Rows.Select(row => row.Id));
        Missing(await reader.ReadObjectAsync(new(A2, Actor), BookingReadView.VenueCalendar, Id(30), default));
    }

    [Fact]
    public async Task CursorIsTiedToActorScopeViewFiltersAndFreshRevisions()
    {
        var source = new Fixture(Here, StandRole.Client, Row(A1, 30, 100, Actor, state: ReadBookingState.Held),
            Row(A1, 20, 60, Other, state: ReadBookingState.Held), Row(A1, 12, 80, Actor),
            Row(A1, 11, 100, Actor, state: ReadBookingState.Held), Row(B1, 15, 70, Actor, state: ReadBookingState.Held));
        var secondSubject = new BookingSelection(A1, Other);
        var otherSite = new BookingSelection(B1, Actor);
        source.Set(secondSubject, StandRole.Client);
        source.Set(otherSite, StandRole.Client);
        var reader = new ScopedBookingReader(source);
        var page = Page(await reader.ReadListAsync(Here, Own, 1, ReadBookingState.Held, null, default));
        Assert.Equal(Id(11), Assert.Single(page.Rows).Id);
        var token = Assert.IsType<BookingCursor>(page.Next);
        var next = Page(await reader.ReadListAsync(Here, Own, 1, ReadBookingState.Held, token, default));
        Assert.Equal(Id(30), Assert.Single(next.Rows).Id);
        Assert.Equal(next.Rows[0], (await reader.ReadObjectAsync(Here, Own, Id(30), default)).Row);
        Assert.Null(next.Next);

        var reads = source.Demands.Count;
        Missing(await reader.ReadListAsync(secondSubject, Own, 1, ReadBookingState.Held, token, default));
        Missing(await reader.ReadListAsync(otherSite, Own, 1, ReadBookingState.Held, token, default));
        Missing(await reader.ReadListAsync(Here, Own, 1, null, token, default));
        Missing(await reader.ReadListAsync(Here, Own, 1, ReadBookingState.Held, token with { AfterId = Guid.Empty }, default));
        Assert.Equal(reads, source.Demands.Count);
        Missing(await reader.ReadListAsync(Here, Own, 1, ReadBookingState.Held, token with { AfterId = Id(20) }, default));

        source.Set(Here, StandRole.Client, access: 2);
        Missing(await reader.ReadListAsync(Here, Own, 1, ReadBookingState.Held, token, default));
        var fresh = Assert.IsType<BookingCursor>(Page(await reader.ReadListAsync(Here, Own, 1, ReadBookingState.Held, null, default)).Next);
        source.Set(Here, StandRole.Client, access: 2, data: 2);
        Missing(await reader.ReadListAsync(Here, Own, 1, ReadBookingState.Held, fresh, default));

        source.Set(Here, StandRole.VenueAdmin, access: 2, data: 2);
        Missing(await reader.ReadListAsync(Here, BookingReadView.VenueCalendar, 1, ReadBookingState.Held, fresh, default));
    }

    [Fact]
    public async Task AbsentStaleInactiveOrRevokedAuthorityStopsBeforeDataQuery()
    {
        var source = new Fixture(Here, StandRole.Client, Row(A1, 10, 100, Actor));
        var valid = source.Authorities[Here];
        var reader = new ScopedBookingReader(source);
        foreach (var invalid in new BookingReadAuthority?[]
        {
            null, valid with { Freshness = ReadFreshness.Stale }, valid with { AccessRevision = 0 },
            valid with { DataRevision = 0 }, valid with { Assignment = valid.Assignment with { Active = false } },
            valid with { Context = valid.Context with { TenantActive = false } },
            valid with { Context = valid.Context with { Scope = B1 } },
            valid with { Assignment = valid.Assignment with { SubjectId = Other } },
        })
        {
            source.AuthorityOverride = _ => invalid;
            Missing(await reader.ReadObjectAsync(Here, Own, Id(10), default));
            Missing(await reader.ReadListAsync(Here, Own, 3, null, null, default));
        }
        Assert.Empty(source.Demands);
    }

    [Fact]
    public async Task RecheckStopsRevocationAndDataChangesDuringReadEvenWithoutARevisionBumpForRevocation()
    {
        var source = new Fixture(Here, StandRole.Client, Row(A1, 10, 100, Actor));
        var reader = new ScopedBookingReader(source);
        Assert.Equal(ScopedReadStatus.Found, (await reader.ReadObjectAsync(Here, Own, Id(10), default)).Status);

        source.AfterDataRead = _ =>
        {
            var old = source.Authorities[Here];
            source.Authorities[Here] = old with { Assignment = old.Assignment with { Active = false } };
        };
        Missing(await reader.ReadObjectAsync(Here, Own, Id(10), default));
        Missing(await reader.ReadListAsync(Here, Own, 10, null, null, default));
        source.Set(Here, StandRole.Client, access: 2);
        source.AfterDataRead = _ => source.Set(Here, StandRole.Client, access: 2, data: 2);
        Missing(await reader.ReadListAsync(Here, Own, 10, null, null, default));

        source.AfterDataRead = null;
        source.Rows[0] = source.Rows[0] with { Deleted = true };
        source.Set(Here, StandRole.Client, access: 2, data: 3);
        Missing(await reader.ReadObjectAsync(Here, Own, Id(10), default));
        Assert.Empty(Page(await reader.ReadListAsync(Here, Own, 10, null, null, default)).Rows);
    }

    [Fact]
    public async Task ConflictingSourceNeverProducesASuccessfulPartialPage()
    {
        var good = Row(A1, 10, 100, Actor);
        var source = new Fixture(Here, StandRole.Client, good);
        var reader = new ScopedBookingReader(source);
        foreach (var bad in new[]
        {
            Row(B1, 20, 80, Actor), Row(A1, 20, 80, Other), good,
            good with { Id = Id(20), Deleted = true }, good with { Id = Id(20), Freshness = ReadFreshness.Stale },
            good with { Id = Id(20), State = ReadBookingState.Unknown }
        })
        {
            source.Override = demand => Batch(demand, good, bad);
            Missing(await reader.ReadListAsync(Here, Own, 1, null, null, default));
        }

        source.Override = demand => Batch(demand with { AccessRevision = 99 }, good);
        Missing(await reader.ReadObjectAsync(Here, Own, good.Id, default));
        source.Override = demand => Batch(demand, good with { Id = Id(11) });
        Missing(await reader.ReadObjectAsync(Here, Own, good.Id, default));
        source.Override = demand => new(demand, ReadFreshness.Unknown, []);
        Missing(await reader.ReadListAsync(Here, Own, 1, null, null, default));
        source.Override = _ => null;
        Missing(await reader.ReadObjectAsync(Here, Own, good.Id, default));
    }

    [Fact]
    public async Task BoundsAndTimeoutFailClosedWithoutTurningCancellationIntoAnEmptyList()
    {
        var source = new Fixture(Here, StandRole.Client);
        var reader = new ScopedBookingReader(source);
        Missing(await reader.ReadListAsync(null, Own, 1, null, null, default));
        Missing(await reader.ReadListAsync(Here, BookingReadView.Unknown, 1, null, null, default));
        Missing(await reader.ReadListAsync(Here, Own, 0, null, null, default));
        Missing(await reader.ReadListAsync(Here, Own, 51, null, null, default));
        Missing(await reader.ReadListAsync(Here, Own, 1, ReadBookingState.Unknown, null, default));
        Assert.Empty(source.Trace);
        source.Rows.AddRange(Enumerable.Range(1, 257).Select(n => Row(A1, n, n, Actor)));
        Missing(await reader.ReadListAsync(Here, Own, 1, null, null, default));
        Assert.Equal(257, Assert.Single(source.Demands).Take);

        source.Override = _ => throw new TimeoutException();
        Missing(await reader.ReadListAsync(Here, Own, 1, null, null, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadListAsync(Here, Own, 1, null, null, new CancellationToken(canceled: true)).AsTask());
    }

    private static Guid Id(int local) => new(local, 0, 0, new byte[8]);
    private static BookingReadFact Row(RoleScope scope, int local, int minute, Guid client, Guid? coach = null,
        ReadBookingState state = ReadBookingState.Confirmed) =>
        new(scope, Id(local), client, coach, new(Day.AddMinutes(minute), Day.AddMinutes(minute + 10)), state, ReadFreshness.Current);
    private static BookingReadBatch Batch(BookingReadDemand demand, params BookingReadFact[] rows) =>
        new(demand, ReadFreshness.Current, rows);

    private static BookingReadPage Page(BookingListRead list)
    {
        Assert.Equal(ScopedReadStatus.Found, list.Status);
        return Assert.IsType<BookingReadPage>(list.Page);
    }

    private static void Missing(BookingObjectRead item)
    {
        Assert.Equal(ScopedReadStatus.Unavailable, item.Status);
        Assert.Null(item.Row);
    }

    private static void Missing(BookingListRead list)
    {
        Assert.Equal(ScopedReadStatus.Unavailable, list.Status);
        Assert.Null(list.Page);
    }

    private sealed class Fixture : IBookingReadFacts
    {
        internal Dictionary<BookingSelection, BookingReadAuthority> Authorities { get; } = [];
        internal List<BookingReadFact> Rows { get; }
        internal List<BookingReadDemand> Demands { get; } = [];
        internal List<string> Trace { get; } = [];
        internal Func<BookingSelection, BookingReadAuthority?>? AuthorityOverride { get; set; }
        internal Func<BookingReadDemand, BookingReadBatch?>? Override { get; set; }
        internal Action<BookingReadDemand>? AfterDataRead { get; set; }

        internal Fixture(BookingSelection selection, StandRole role, params BookingReadFact[] rows)
        {
            Rows = rows.ToList();
            Set(selection, role);
        }

        internal void Set(BookingSelection selection, StandRole role, long access = 1, long data = 1) =>
            Authorities[selection] = new(new(selection.Scope, selection.SubjectId, true),
                new(selection.Scope, selection.SubjectId, role, true), ReadFreshness.Current, access, data);

        public ValueTask<BookingReadAuthority?> ReadAuthorityAsync(BookingSelection selection, CancellationToken cancellation)
        {
            Trace.Add("authority");
            return ValueTask.FromResult(AuthorityOverride is { } custom
                ? custom(selection) : Authorities.GetValueOrDefault(selection));
        }

        public ValueTask<BookingReadBatch?> ReadBookingsAsync(BookingReadDemand demand, CancellationToken cancellation)
        {
            Trace.Add("bookings");
            Demands.Add(demand);
            var authorized = Rows.Where(row => row.Scope == demand.Selection.Scope && !row.Deleted &&
                (demand.Window is not { } window || window.Overlaps(row.Window)) &&
                (demand.BookingId is null || row.Id == demand.BookingId) && (demand.View switch
                {
                    BookingReadView.ClientOwn => row.ClientId == demand.Selection.SubjectId,
                    BookingReadView.CoachOwn => row.CoachId == demand.Selection.SubjectId,
                    BookingReadView.VenueCalendar => true,
                    _ => false
                }));
            var result = Override is { } custom ? custom(demand) : Batch(demand, authorized.Take(demand.Take).ToArray());
            AfterDataRead?.Invoke(demand);
            return ValueTask.FromResult(result);
        }
    }
}

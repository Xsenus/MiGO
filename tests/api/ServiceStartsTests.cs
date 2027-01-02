using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ServiceStartsTests
{
    private static readonly Guid Tenant = Guid.NewGuid(), Site = Guid.NewGuid(), Court = Guid.NewGuid(),
        Coach = Guid.NewGuid(), Service = Guid.NewGuid(), Version = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2044, 1, 15, 8, 5, 0, TimeSpan.Zero);
    private static readonly VerifiedVenueCalendarContext Context =
        new("fixture-a", new(Guid.NewGuid(), new(Tenant, Guid.NewGuid())));
    private static readonly BookingSelectionRequest Choice = new(Site, new(Service, Version), Court, Coach, Start, 45);

    private static string Rule(Guid version, string from, bool pair = true) => $$$"""
        {"tenant":"{{{Tenant}}}","venue":"{{{Site}}}","service":"{{{Service}}}","version":"{{{version}}}",
         "scheduleRevision":1,"from":"{{{from}}}","minutes":[45],"range":null,
         "court":{"beforeSeconds":300,"afterSeconds":600},
         "coach":{{{(pair ? """{"beforeSeconds":120,"afterSeconds":180}""" : "null")}}}}
        """;

    private static readonly string Initial = Rule(Version, "2044-01-01T00:00:00Z");
    private static readonly BookingServiceTimes Calendar = BookingServiceTimes.Parse($"[{Initial}]")!;
    private static readonly BookingServiceTimes Flexible =
        BookingServiceTimes.Parse($"[{Initial.Replace("[45]", "[45,60,90]")}]")!;
    private static ScheduleWindow Window(int lo, int hi) => new(Start.AddMinutes(lo), Start.AddMinutes(hi));
    private static readonly AvailabilityPolicy Policy = new(Tenant, Site, Window(-120, 600),
        [Window(-120, 10), Window(10, 600)], [], []);

    [Fact]
    public void DurationsShareTheCandidateLimitAndUseOneEditionEvenAtTheLastStart()
    {
        var options = new[] { 90, 60 };
        var query = new ServiceStartSearch(Choice, 32, 30, options);
        var page = ServiceStarts.Create(Flexible, Context, query)!;
        options[1] = 15;
        Assert.Equal(96, page.Count);
        Assert.Equal(Start.AddMinutes(60), page[1].End);
        Assert.Equal(Start.AddMinutes(31 * 30 + 90), page[95].End);
        Assert.True(page.StillCurrent(Flexible, Context));
        Assert.Null(ServiceStarts.Create(Flexible, Context, query));
        Assert.Null(ServiceStarts.Create(Flexible, Context, query with { Count = 33, AdditionalMinutes = [60, 90] }));
        foreach (var other in new int[][] { [45], [60, 60], [0], [-60], [int.MaxValue], [75], null! })
            Assert.Null(ServiceStarts.Create(Flexible, Context, query with { AdditionalMinutes = other }));
        var next = Rule(Guid.NewGuid(), "2044-01-15T09:05:00Z");
        var changed = BookingServiceTimes.Parse("[" + Initial.Replace("[45]", "[45,90]") + "," + next + "]")!;
        Assert.Null(ServiceStarts.Create(changed, Context, new(Choice, 3, 30, [90])));
        var edge = Choice with { Start = DateTimeOffset.MaxValue.AddTicks(-9).AddMinutes(-110) };
        Assert.NotNull(ServiceStarts.Create(Flexible, Context, new(edge, 2, 9, [90])));
        Assert.Null(ServiceStarts.Create(Flexible, Context, new(edge, 2, 11, [90])));
    }

    [Fact]
    public async Task ShortGamesFitBeforeEitherResourceBecomesBusyWithTwoLedgerReadsInTotal()
    {
        var page = ServiceStarts.Create(Flexible, Context, new(Choice with { Minutes = 90 }, 3, 100, [45]))!;
        var ledger = new Ledger((resource, _) => resource.ResourceId == Court
            ? [new(resource, Site, Window(155, 160), LedgerSource.Closure, LedgerState.Blocked)]
            : [new(resource, Guid.NewGuid(), Window(48, 55), LedgerSource.Booking, LedgerState.Confirmed)]);
        var result = await page.EligibleAsync(Tenant, Policy, Policy, ledger, default);
        Assert.Equal(new[] { page[0], page[2], page[4], page[5] }, result);
        Assert.Equal(new[] { (Court, Window(-5, 300)), (Coach, Window(-2, 293)) }, ledger.Reads);
        Assert.Equal(new[] { 45, 45, 45, 90 }, result!.Select(g => (int)(g.End - g.Start).TotalMinutes));
        var stale = new Ledger((_, _) => []) { Freshness = LedgerFreshness.Stale };
        Assert.Null(await page.EligibleAsync(Tenant, Policy, Policy, stale, default));
    }

    [Fact]
    public void GridUsesAbsoluteMinutesAcrossOffsetsAndRejectsAMixedEdition()
    {
        var shifted = Choice with { Start = Start.AddTicks(10).ToOffset(TimeSpan.FromMinutes(345)) };
        var page = ServiceStarts.Create(Calendar, Context, shifted, 96, 15)!;
        Assert.Equal(96, page.Count);
        Assert.True(page[95].Start.EqualsExact(Start.AddMinutes(1425).AddTicks(10)));
        Assert.Equal(page[95].Start.AddMinutes(45), page[95].End);
        var next = Rule(Guid.NewGuid(), "2044-01-15T09:05:00Z");
        var changed = BookingServiceTimes.Parse($"[{Initial},{next}]")!;
        Assert.NotNull(ServiceStarts.Create(changed, Context, Choice, 2, 30));
        Assert.Null(ServiceStarts.Create(changed, Context, Choice, 3, 30));
        var other = Context with { Session = Context.Session with { Scope = new(Guid.NewGuid(), Guid.NewGuid()) } };
        Assert.Null(ServiceStarts.Create(Calendar, other, Choice, 2, 30));
    }

    [Fact]
    public void RejectsInvalidBoundsAndOverflowWithoutRounding()
    {
        foreach (var (count, step) in new[] { (0,1), (97,1), (1,0), (2,-1), (3,720), (2,int.MaxValue) })
            Assert.Null(ServiceStarts.Create(Calendar, Context, Choice, count, step));
        Assert.Null(ServiceStarts.Create(Calendar, Context, Choice with { Start = Start.AddTicks(1) }, 1, 1));
        var nearEnd = Choice with { Start = DateTimeOffset.MaxValue.AddTicks(-9).AddMinutes(-60) };
        Assert.NotNull(ServiceStarts.Create(Calendar, Context, nearEnd, 1, 1));
        Assert.Null(ServiceStarts.Create(Calendar, Context, nearEnd, 2, 6));
        Assert.Null(ServiceStarts.Create(Calendar, Context, nearEnd, 2, 30));
    }

    [Fact]
    public async Task OneBoundedReadPerResourceAndGapsDoNotBlockOtherGames()
    {
        var page = ServiceStarts.Create(Calendar, Context, Choice, 5, 60)!;
        var ledger = new Ledger((r, w) => r.ResourceId == Court
            ? [new(r, Site, Window(55, 115), LedgerSource.Booking, LedgerState.Held)]
            : [new(r, Guid.NewGuid(), Window(178, 179), LedgerSource.Booking, LedgerState.Confirmed),
               new(r, Site, Window(50, 55), LedgerSource.Closure, LedgerState.Blocked)]);
        var games = await page.EligibleAsync(Tenant, Policy, Policy, ledger, default);
        Assert.Equal(new[] { page[0], page[2], page[4] }, games);
        Assert.Equal(new[] { (Court, Window(-5, 295)), (Coach, Window(-2, 288)) }, ledger.Reads);
    }

    [Fact]
    public async Task ClosedHoursAndCoachBreakApplyToFullPaddedWindows()
    {
        var page = ServiceStarts.Create(Calendar, Context, Choice, 6, 60)!;
        var court = Policy with { Horizon = Window(0, 600), ClosedExceptions = [Window(114, 115)] };
        var coach = Policy with { Breaks = [Window(167, 178)] };
        var ledger = new Ledger((r, w) => []);
        var games = await page.EligibleAsync(Tenant, court, coach, ledger, default);
        Assert.Equal(new[] { page[3], page[4], page[5] }, games);
        Assert.Equal(new[] { (Court, Window(115, 355)), (Coach, Window(178, 348)) }, ledger.Reads);
        ledger.Reads.Clear();
        Assert.Empty((await page.EligibleAsync(Tenant, Policy with { Openings = [] }, Policy, ledger, default))!);
        Assert.Empty(ledger.Reads);
    }

    [Fact]
    public async Task CourtAloneDoesNotInspectCoachAndIgnoresReleasedRows()
    {
        var rule = Rule(Version, "2044-01-01T00:00:00Z", false);
        var calendar = BookingServiceTimes.Parse($"[{rule}]")!;
        var page = ServiceStarts.Create(calendar, Context, Choice with { Coach = null }, 2, 60)!;
        var ledger = new Ledger((r, w) => [new(r, Site, w, LedgerSource.Booking, LedgerState.Released)]);
        Assert.Equal(new[] { page[0], page[1] }, await page.EligibleAsync(Tenant, Policy, null, ledger, default));
        Assert.Single(ledger.Reads);
        Assert.Null(await page.EligibleAsync(Tenant, Policy, Policy, ledger, default));
    }

    [Fact]
    public async Task PartialWrongOrOverfullLedgerInvalidatesTheWholeResult()
    {
        var page = ServiceStarts.Create(Calendar, Context, Choice, 3, 15)!;
        var wrong = new Ledger((r, w) => [new(new(Guid.NewGuid(), r.ResourceId), Site, w,
            LedgerSource.Booking, LedgerState.Held)]);
        Assert.Null(await page.EligibleAsync(Tenant, Policy, Policy, wrong, default));
        Assert.Single(wrong.Reads);
        var excess = new Ledger((r, w) => r.ResourceId == Court ? [] :
            Enumerable.Repeat(new LedgerEntry(r, Site, w, LedgerSource.Booking, LedgerState.Released), 257).ToArray());
        Assert.Null(await page.EligibleAsync(Tenant, Policy, Policy, excess, default));
        var stale = new Ledger((r, w) => []) { Freshness = LedgerFreshness.Stale };
        Assert.Null(await page.EligibleAsync(Tenant, Policy, Policy, stale, default));
        Assert.Null(await page.EligibleAsync(Tenant, Policy, Policy with { VenueId = Guid.NewGuid() }, stale, default));
        Assert.Null(await page.EligibleAsync(Tenant, Policy with { TenantId = Guid.NewGuid() }, Policy, stale, default));
        Assert.Single(stale.Reads);
    }

    [Fact]
    public async Task CancellationAfterLedgerReadNeverReturnsAPartialPage()
    {
        using var stop = new CancellationTokenSource();
        var page = ServiceStarts.Create(Calendar, Context, Choice, 3, 30)!;
        var ledger = new Ledger((r, w) => { stop.Cancel(); return []; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            page.EligibleAsync(Tenant, Policy, Policy, ledger, stop.Token).AsTask());
        Assert.Single(ledger.Reads);
    }

    private sealed class Ledger(Func<CanonicalResource, ScheduleWindow, LedgerEntry[]> entries) : ICanonicalLedgerReader
    {
        internal List<(Guid, ScheduleWindow)> Reads { get; } = [];
        internal LedgerFreshness Freshness { get; init; } = LedgerFreshness.Current;
        public ValueTask<ResourceLedgerSnapshot?> ReadAsync(CanonicalResource resource, ScheduleWindow window,
            int take, CancellationToken cancellation)
        {
            Assert.Equal(257, take);
            Reads.Add((resource.ResourceId, window));
            return ValueTask.FromResult<ResourceLedgerSnapshot?>(new(resource, window, Freshness, entries(resource, window)));
        }
    }
}

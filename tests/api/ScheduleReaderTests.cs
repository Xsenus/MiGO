using System.Text.Json;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ScheduleReaderTests
{
    private static readonly Guid TenantA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid TenantB = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid Venue = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid SecondVenue = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid ResourceId = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly CanonicalResource Trainer = new(TenantA, ResourceId);
    private static readonly CanonicalResource SameLocalInB = new(TenantB, ResourceId);
    private static readonly DateTimeOffset Day = new(2027, 1, 12, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OneBoundedReadProjectsEveryMomentFromOpeningsBreaksClosuresAndBusyRanges()
    {
        var source = new FixtureLedger(
            Entry(Trainer, SecondVenue, 550, 575, LedgerSource.Closure, LedgerState.Blocked),
            Entry(Trainer, Venue, 595, 645, LedgerSource.Booking, LedgerState.Held),
            Entry(Trainer, Venue, 600, 700, LedgerSource.Booking, LedgerState.Released),
            Entry(Trainer, Venue, 490, 540, LedgerSource.Booking, LedgerState.Confirmed),
            Entry(Trainer, SecondVenue, 690, 700, LedgerSource.Booking, LedgerState.Confirmed));
        var scope = Scope(Trainer);
        scope = scope with
        {
            Policy = scope.Policy with
            {
                Openings = [Window(650, 720), Window(600, 620), Window(540, 600)],
                Breaks = [Window(580, 590)],
                ClosedExceptions = [Window(570, 580)]
            }
        };

        var request = Request(530, 690);
        var result = await new ScheduleReader(source).ReadAsync(scope, request, default);

        Assert.Equal((Trainer, request.Window, 257), Assert.Single(source.Calls));
        Assert.Equal(ScheduleReadStatus.Found, result.Status);
        Assert.Equal(
            [
                Span(530, 540, ScheduleSpanState.Closed),
                Span(540, 550, ScheduleSpanState.Open),
                Span(550, 570, ScheduleSpanState.Busy),
                Span(570, 590, ScheduleSpanState.Closed),
                Span(590, 595, ScheduleSpanState.Open),
                Span(595, 620, ScheduleSpanState.Busy),
                Span(620, 650, ScheduleSpanState.Closed),
                Span(650, 690, ScheduleSpanState.Open)
            ], result.Spans);
        AssertComplete(result, request.Window);
    }

    [Fact]
    public async Task ClipsBothEdgesAndAdjacentBusySpansMergeWithoutLeakingAnotherVenue()
    {
        var source = new FixtureLedger(
            Entry(Trainer, SecondVenue, 530, 570, LedgerSource.Closure, LedgerState.Blocked),
            Entry(Trainer, Venue, 570, 620, LedgerSource.Booking, LedgerState.Confirmed),
            Entry(Trainer, SecondVenue, 620, 700, LedgerSource.Booking, LedgerState.Held));
        var request = Request(540, 660);
        var offset = TimeSpan.FromHours(5.5);
        request = request with { Window = new(request.Window.Start.ToOffset(offset), request.Window.End.ToOffset(offset)) };

        var result = await new ScheduleReader(source).ReadAsync(Scope(Trainer), request, default);

        Assert.Equal(Span(540, 660, ScheduleSpanState.Busy), Assert.Single(result.Spans));
        AssertComplete(result, request.Window);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.Equal(["Status", "Spans"], json.RootElement.EnumerateObject().Select(prop => prop.Name));
        var span = json.RootElement.GetProperty("Spans")[0];
        Assert.Equal(["Window", "State"], span.EnumerateObject().Select(prop => prop.Name));
        Assert.Equal(["Start", "End"], span.GetProperty("Window").EnumerateObject().Select(prop => prop.Name));
    }

    [Fact]
    public async Task RepeatedReadSeesFixtureCommitAndReleaseWhilePriorResponseIsStable()
    {
        var source = new FixtureLedger();
        var reader = new ScheduleReader(source);
        var scope = Scope(Trainer);
        var request = Request(600, 660);
        var opening = await reader.ReadAsync(scope, request, default);
        var allocation = Entry(Trainer, SecondVenue, 610, 640, LedgerSource.Booking, LedgerState.Confirmed);

        source.CommitFixture(allocation);
        var updated = await reader.ReadAsync(scope, request, default);
        source.CommitFixture(allocation with { State = LedgerState.Released });
        var released = await reader.ReadAsync(scope, request, default);

        Assert.Equal(Span(600, 660, ScheduleSpanState.Open), Assert.Single(opening.Spans));
        Assert.Equal(
            [
                Span(600, 610, ScheduleSpanState.Open),
                Span(610, 640, ScheduleSpanState.Busy),
                Span(640, 660, ScheduleSpanState.Open)
            ], updated.Spans);
        Assert.Equal(opening.Spans, released.Spans);
        Assert.Equal(3, source.Calls.Count);
        Assert.All(source.Calls, call => Assert.Equal((Trainer, request.Window, 257), call));
        AssertComplete(updated, request.Window);
    }

    [Fact]
    public async Task IdenticalLocalIdsStayIsolatedWhileUnauthorizedScopeNeverQueries()
    {
        var source = new FixtureLedger(Entry(Trainer, SecondVenue, 600, 630, LedgerSource.Closure, LedgerState.Blocked));
        var reader = new ScheduleReader(source);
        var request = Request(600, 660);
        var scopeA = Scope(Trainer);
        var scopeB = Scope(SameLocalInB);
        foreach (var invalid in new ScheduleReadScope?[]
        {
            null,
            scopeA with { Resource = SameLocalInB },
            scopeB with { Policy = scopeB.Policy with { VenueId = SecondVenue } },
            scopeB with { Resource = SameLocalInB with { ResourceId = SecondVenue } },
        })
        {
            AssertUnavailable(await reader.ReadAsync(invalid, request, default));
        }
        Assert.Empty(source.Calls);

        var a = await reader.ReadAsync(scopeA, request, default);
        var b = await reader.ReadAsync(scopeB, request, default);
        Assert.Equal(
            [Span(600, 630, ScheduleSpanState.Busy), Span(630, 660, ScheduleSpanState.Open)], a.Spans);
        Assert.Equal(Span(600, 660, ScheduleSpanState.Open), Assert.Single(b.Spans));
        Assert.Equal([Trainer, SameLocalInB], source.Calls.Select(call => call.Resource));
    }

    [Fact]
    public async Task InvalidOrTooWideWindowAndInvalidPolicyDoNotReadSource()
    {
        var source = new FixtureLedger();
        var reader = new ScheduleReader(source);
        var scope = Scope(Trainer);
        var max = Window(0, 7 * 24 * 60);
        foreach (var window in new[] { default, Window(640, 600), Window(600, 600), max with { End = max.End.AddTicks(1) } })
        {
            var result = await reader.ReadAsync(scope, new(Venue, ResourceId, window), default);
            Assert.Equal(ScheduleReadStatus.InvalidWindow, result.Status);
            Assert.Empty(result.Spans);
        }

        foreach (var policy in new[]
        {
            scope.Policy with { Horizon = Window(590, 610) },
            scope.Policy with { Breaks = [Window(610, 600)] },
            scope.Policy with { Breaks = Enumerable.Repeat(Window(580, 590), 256).ToArray() },
        })
        {
            AssertUnavailable(await reader.ReadAsync(scope with { Policy = policy }, Request(600, 660), default));
        }
        Assert.Empty(source.Calls);

        var within = scope with { Policy = scope.Policy with { Horizon = max, Openings = [max] } };
        Assert.Equal(ScheduleReadStatus.Found, (await reader.ReadAsync(within, new(Venue, ResourceId, max), default)).Status);
        Assert.Single(source.Calls);
    }

    [Fact]
    public async Task FreshEmptyIsOpenOnlyForAnExactCompleteSnapshotFromTheSameResource()
    {
        var demand = Request(600, 660);
        ResourceLedgerSnapshot fresh = new(Trainer, demand.Window, LedgerFreshness.Current, []);
        foreach (var snapshot in new[]
        {
            null,
            fresh with { CoveredWindow = Window(599, 660) },
            fresh with { CoveredWindow = Window(600, 659) },
            fresh with { CoveredWindow = Window(660, 720) },
            fresh with { Resource = SameLocalInB },
            fresh with { Freshness = LedgerFreshness.Unknown },
            fresh with { Freshness = LedgerFreshness.Stale },
            fresh with { Entries = [Entry(SameLocalInB, Venue, 600, 620, LedgerSource.Booking, LedgerState.Confirmed)] },
            fresh with { Entries = [Entry(Trainer, Venue, 600, 620, LedgerSource.Closure, LedgerState.Held)] },
            fresh with { Entries = [Entry(Trainer, Venue, 550, 600, LedgerSource.Closure, LedgerState.Blocked)] },
            fresh with { Entries = [Entry(Trainer, Venue, 660, 680, LedgerSource.Booking, LedgerState.Released)] },
            fresh with { Entries = [Entry(Trainer, Venue, 661, 680, LedgerSource.Booking, LedgerState.Confirmed)] },
            fresh with { Entries = [null!] },
        })
        {
            var source = new FixtureLedger { Override = () => snapshot };
            AssertUnavailable(await new ScheduleReader(source).ReadAsync(Scope(Trainer), demand, default));
            Assert.Single(source.Calls);
        }

        var healthy = await new ScheduleReader(new FixtureLedger { Override = () => fresh })
            .ReadAsync(Scope(Trainer), demand, default);
        Assert.Equal(Span(600, 660, ScheduleSpanState.Open), Assert.Single(healthy.Spans));
    }

    [Fact]
    public async Task OverflowIsNotASuccessfulPartialResult()
    {
        // Разнесённые синтетические назначения: не маскируем переполнение тестом с дубликатами.
        var entries = Enumerable.Range(0, 259)
            .Select(i => Entry(Trainer, Venue, i * 2, i * 2 + 1, LedgerSource.Booking, LedgerState.Confirmed))
            .ToArray();
        var request = Request(0, 540);
        var scope = Scope(Trainer);
        scope = scope with { Policy = scope.Policy with { Openings = [request.Window] } };
        var overflowing = new FixtureLedger(entries);
        var full = new FixtureLedger(entries[..256]);

        AssertUnavailable(await new ScheduleReader(overflowing).ReadAsync(scope, request, default));
        Assert.Equal(257, Assert.Single(overflowing.Calls).Take);
        Assert.Equal(257, overflowing.ReturnedRows);
        var result = await new ScheduleReader(full).ReadAsync(scope, request, default);
        Assert.Equal(ScheduleReadStatus.Found, result.Status);
        Assert.Equal(512, result.Spans.Count);
        AssertComplete(result, request.Window);
    }

    [Fact]
    public async Task TimeoutFailsClosedAndCancellationIsNotTurnedIntoAResult()
    {
        var source = new FixtureLedger { Override = () => throw new TimeoutException() };
        var reader = new ScheduleReader(source);
        var scope = Scope(Trainer);
        var request = Request(600, 660);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAsync(scope, request, new(canceled: true)).AsTask());
        Assert.Empty(source.Calls);
        AssertUnavailable(await reader.ReadAsync(scope, request, default));

        using var cancellation = new CancellationTokenSource();
        source.Override = () =>
        {
            cancellation.Cancel();
            return new(Trainer, request.Window, LedgerFreshness.Current, []);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.ReadAsync(scope, request, cancellation.Token).AsTask());
        Assert.Equal(2, source.Calls.Count);
    }

    private static ScheduleWindow Window(int start, int end) => new(Day.AddMinutes(start), Day.AddMinutes(end));
    private static ScheduleSpan Span(int start, int end, ScheduleSpanState state) => new(Window(start, end), state);
    private static ScheduleReadRequest Request(int start, int end) => new(Venue, ResourceId, Window(start, end));

    private static ScheduleReadScope Scope(CanonicalResource resource) =>
        new(resource, new(resource.TenantId, Venue, Window(0, 24 * 60), [Window(540, 720)], [], []));

    private static LedgerEntry Entry(
        CanonicalResource resource, Guid venue, int start, int end, LedgerSource origin, LedgerState state) =>
        new(resource, venue, Window(start, end), origin, state);

    private static void AssertUnavailable(ScheduleReadResult result)
    {
        Assert.Equal(ScheduleReadStatus.Unavailable, result.Status);
        Assert.Empty(result.Spans);
    }

    private static void AssertComplete(ScheduleReadResult result, ScheduleWindow requested)
    {
        Assert.Equal(ScheduleReadStatus.Found, result.Status);
        var cursor = requested.Start;
        ScheduleSpanState? before = null;
        foreach (var span in result.Spans)
        {
            Assert.Equal(cursor, span.Window.Start);
            Assert.True(span.Window.Valid);
            Assert.Equal(TimeSpan.Zero, span.Window.Start.Offset);
            Assert.Equal(TimeSpan.Zero, span.Window.End.Offset);
            Assert.NotEqual(before, span.State);
            before = span.State;
            cursor = span.Window.End;
        }
        Assert.Equal(requested.End, cursor);
    }

    private sealed class FixtureLedger(params LedgerEntry[] entries) : ICanonicalLedgerReader
    {
        private LedgerEntry[] _entries = entries;
        internal List<(CanonicalResource Resource, ScheduleWindow Window, int Take)> Calls { get; } = [];
        internal Func<ResourceLedgerSnapshot?>? Override { get; set; }
        internal int ReturnedRows { get; private set; }

        internal void CommitFixture(params LedgerEntry[] replacement) => _entries = replacement;

        public ValueTask<ResourceLedgerSnapshot?> ReadAsync(
            CanonicalResource resource, ScheduleWindow window, int take, CancellationToken cancellation)
        {
            Calls.Add((resource, window, take));
            if (Override is not null)
                return ValueTask.FromResult(Override());

            var matches = _entries.Where(entry => entry.Resource == resource && entry.Window.Overlaps(window))
                .Take(take).ToArray();
            ReturnedRows = matches.Length;
            return ValueTask.FromResult<ResourceLedgerSnapshot?>(new(resource, window, LedgerFreshness.Current, matches));
        }
    }
}

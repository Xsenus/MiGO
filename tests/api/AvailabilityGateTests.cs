using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class AvailabilityGateTests
{
    private static readonly Guid Tenant = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Venue = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherVenue = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly CanonicalResource Trainer = new(Tenant, Guid.Parse("30000000-0000-0000-0000-000000000003"));
    private static readonly DateTimeOffset Day = new(2027, 1, 12, 0, 0, 0, TimeSpan.Zero);

    private static ScheduleWindow Window(int from, int to) => new(Day.AddMinutes(from), Day.AddMinutes(to));

    private static AvailabilityPolicy Policy() =>
        new(Tenant, Venue, Window(8 * 60, 18 * 60), [Window(9 * 60, 17 * 60)], [], []);

    [Fact]
    public async Task WholeWindowMustFitExplicitHorizonAndHours()
    {
        var reader = Current();
        Assert.Equal(AvailabilityDecision.Unavailable,
            await Evaluate(reader, Policy() with { Horizon = default }, Window(600, 660)));
        Assert.Equal(AvailabilityDecision.Unavailable, await Evaluate(reader, Policy(), Window(660, 600)));
        Assert.Equal(AvailabilityDecision.OutsideHorizon,
            await Evaluate(reader, Policy() with { Horizon = Window(540, 630) }, Window(600, 660)));
        Assert.Equal(AvailabilityDecision.OutsideHours, await Evaluate(reader, Policy(), Window(530, 550)));
        Assert.Equal(AvailabilityDecision.OutsideHours,
            await Evaluate(reader, Policy() with { Openings = [] }, Window(600, 660)));
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task ClosedDayExceptionWinsOverOpenHoursAndBreaks()
    {
        var reader = Current();
        var closed = Policy() with { ClosedExceptions = [Window(0, 24 * 60)], Breaks = [Window(620, 640)] };
        Assert.Equal(AvailabilityDecision.ClosedException, await Evaluate(reader, closed, Window(600, 660)));
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task BreakUsesHalfOpenEdgesWithoutSilentPartialPermission()
    {
        var reader = Current();
        var policy = Policy() with { Breaks = [Window(600, 630)] };
        Assert.Equal(AvailabilityDecision.Eligible, await Evaluate(reader, policy, Window(550, 600)));
        Assert.Equal(AvailabilityDecision.Eligible, await Evaluate(reader, policy, Window(630, 670)));
        Assert.Equal(AvailabilityDecision.Break, await Evaluate(reader, policy, Window(590, 601)));
        Assert.Equal(AvailabilityDecision.Break, await Evaluate(reader, policy, Window(629, 660)));
        Assert.Equal(2, reader.Reads);
    }

    [Fact]
    public async Task AdjacentHoursCoverOneIntervalButGapCannotBeBridged()
    {
        var reader = Current();
        var adjacent = Policy() with { Openings = [Window(600, 660), Window(540, 600)] };
        Assert.Equal(AvailabilityDecision.Eligible, await Evaluate(reader, adjacent, Window(570, 630)));
        var gap = adjacent with { Openings = [Window(540, 599), Window(600, 660)] };
        Assert.Equal(AvailabilityDecision.OutsideHours, await Evaluate(reader, gap, Window(570, 630)));
    }

    [Fact]
    public async Task RepairAndBookingFromAnotherVenueOfSameCanonicalTrainerBlockWithoutSecondReader()
    {
        var demand = Window(600, 660);
        var repair = Current(new LedgerEntry(Trainer, OtherVenue, Window(650, 700), LedgerSource.Closure, LedgerState.Blocked));
        var booking = Current(new LedgerEntry(Trainer, OtherVenue, Window(590, 620), LedgerSource.Booking, LedgerState.Held));
        Assert.Equal(AvailabilityDecision.Repair, await Evaluate(repair, Policy(), demand));
        Assert.Equal(AvailabilityDecision.Occupied, await Evaluate(booking, Policy(), demand));
        Assert.Equal((Trainer, demand), repair.Request);
        Assert.Equal((Trainer, demand), booking.Request);
        Assert.Equal(1, repair.Reads);
        Assert.Equal(1, booking.Reads);
    }

    [Fact]
    public async Task ReleasedAndAdjacentAllocationsDoNotBlock()
    {
        var reader = Current(
            new LedgerEntry(Trainer, OtherVenue, Window(540, 600), LedgerSource.Closure, LedgerState.Blocked),
            new LedgerEntry(Trainer, Venue, Window(660, 710), LedgerSource.Booking, LedgerState.Confirmed),
            new LedgerEntry(Trainer, Venue, Window(617, 649), LedgerSource.Closure, LedgerState.Released));
        Assert.Equal(AvailabilityDecision.Eligible, await Evaluate(reader, Policy(), Window(600, 660)));
    }

    [Fact]
    public async Task UnknownStaleMismatchedAndMalformedLedgerNeverAllowAnEmptySlot()
    {
        var demand = Window(600, 660);
        var snapshots = new ResourceLedgerSnapshot?[]
        {
            null,
            new(Trainer, demand, LedgerFreshness.Unknown, []),
            new(Trainer, demand, LedgerFreshness.Stale, []),
            new(Trainer, Window(600, 659), LedgerFreshness.Current, []),
            new(Trainer with { TenantId = OtherVenue }, demand, LedgerFreshness.Current, []),
            new(Trainer, demand, LedgerFreshness.Current,
                [new(Trainer with { ResourceId = OtherVenue }, Venue, demand, LedgerSource.Booking, LedgerState.Confirmed)]),
            new(Trainer, demand, LedgerFreshness.Current,
                [new(Trainer, Venue, demand, LedgerSource.Closure, LedgerState.Confirmed)]),
            new(Trainer, demand, LedgerFreshness.Current,
                [new(Trainer, Venue, Window(550, 600), LedgerSource.Closure, LedgerState.Blocked)]),
            new(Trainer, demand, LedgerFreshness.Current,
                [new(Trainer, Venue, Window(661, 680), LedgerSource.Booking, LedgerState.Confirmed)]),
        };

        foreach (var snapshot in snapshots)
        {
            Assert.Equal(AvailabilityDecision.Unavailable, await Evaluate(new Reader(_ => snapshot), Policy(), demand));
        }

        Assert.Equal(AvailabilityDecision.Unavailable,
            await Evaluate(new Reader(null, new TimeoutException()), Policy(), demand));
    }

    [Fact]
    public async Task TenantMismatchAndCancelledCheckDoNotQueryLedger()
    {
        var reader = Current();
        Assert.Equal(AvailabilityDecision.Unavailable,
            await Evaluate(reader, Policy() with { TenantId = OtherVenue }, Window(600, 660)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Evaluate(reader, Policy(), Window(600, 660), new CancellationToken(canceled: true)).AsTask());
        Assert.Equal(0, reader.Reads);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task CancellationWhileAwaitingLedgerWinsOverLateBusyOrTimeout(bool cancel, bool readerTimesOut)
    {
        var limit = TimeSpan.FromSeconds(5);
        var demand = Window(600, 660);
        var reader = new PendingReader();
        using var caller = new CancellationTokenSource();
        var token = caller.Token;
        var start = Task.Run(() =>
            new AvailabilityGate(reader).EvaluateAsync(Policy(), Trainer, demand, token));

        try
        {
            // Дожидаемся возврата незавершённого ValueTask: метод уже приостановился на await.
            var evaluation = (await start.WaitAsync(limit)).AsTask();
            var request = await reader.Entered.Task.WaitAsync(limit);
            Assert.Equal((Trainer, demand, token), request);
            Assert.False(evaluation.IsCompleted);

            // Читатель намеренно не прерывается сам: проверяем отмену на границе после await.
            if (cancel)
                caller.Cancel();

            if (readerTimesOut)
                reader.Reply.SetException(new TimeoutException());
            else
                reader.Reply.SetResult(new(Trainer, demand, LedgerFreshness.Current,
                    [new(Trainer, Venue, demand, LedgerSource.Booking, LedgerState.Held)]));

            if (cancel)
            {
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluation.WaitAsync(limit));
                Assert.Equal(token, error.CancellationToken);
            }
            else
            {
                Assert.Equal(AvailabilityDecision.Occupied, await evaluation.WaitAsync(limit));
            }

            Assert.Equal(1, reader.Reads);
        }
        finally
        {
            reader.Reply.TrySetResult(null); // Не оставляем ожидание при падении assertion до ответа.
        }
    }

    private static ValueTask<AvailabilityDecision> Evaluate(
        Reader reader, AvailabilityPolicy policy, ScheduleWindow demand, CancellationToken cancellation = default) =>
        new AvailabilityGate(reader).EvaluateAsync(policy, Trainer, demand, cancellation);

    private static Reader Current(params LedgerEntry[] entries) =>
        new(window => new ResourceLedgerSnapshot(Trainer, window, LedgerFreshness.Current,
            entries.Where(entry => entry.Window.Overlaps(window)).ToArray()));

    private sealed class PendingReader : ICanonicalLedgerReader
    {
        private int reads;
        internal int Reads => Volatile.Read(ref reads);
        internal TaskCompletionSource<(CanonicalResource Resource, ScheduleWindow Window, CancellationToken Token)> Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<ResourceLedgerSnapshot?> Reply { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<ResourceLedgerSnapshot?> ReadAsync(
            CanonicalResource resource, ScheduleWindow window, int take, CancellationToken cancellation)
        {
            Interlocked.Increment(ref reads);
            Entered.TrySetResult((resource, window, cancellation));
            return new(Reply.Task);
        }
    }

    private sealed class Reader(Func<ScheduleWindow, ResourceLedgerSnapshot?>? snapshot, Exception? error = null) : ICanonicalLedgerReader
    {
        internal int Reads { get; private set; }
        internal (CanonicalResource, ScheduleWindow) Request { get; private set; }

        public ValueTask<ResourceLedgerSnapshot?> ReadAsync(
            CanonicalResource resource, ScheduleWindow window, int take, CancellationToken cancellation)
        {
            Reads++;
            Request = (resource, window);
            return error is null ? ValueTask.FromResult(snapshot?.Invoke(window)) : ValueTask.FromException<ResourceLedgerSnapshot?>(error);
        }
    }
}

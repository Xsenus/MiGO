using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using Npgsql;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ConfirmResourceWindowTests
{
    private static readonly Guid Court = Guid.Parse("30000000-0000-0000-0000-000000000001");
    private static readonly Guid Coach = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid Venue = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Start = new(2044, 1, 15, 10, 0, 0, TimeSpan.Zero);

    private static ConfirmBookingCommand Pair => new(Venue, new(Court, 60, 120), new ConfirmResource(Coach, 180, 240),
        Start, Start.AddHours(1), "window-test");

    [Fact]
    public async Task EachResourceUsesItsOwnBuffersAndHalfOpenBreak()
    {
        var request = Pair with { Start = Start.ToOffset(TimeSpan.FromHours(7)), End = Pair.End.ToOffset(TimeSpan.FromHours(-5)) };
        var windows = request.PaddedWindows()!.Value;
        var coach = windows.Coach!.Value;
        Assert.Equal(new ConfirmWindow(Court, new(Start.AddMinutes(-1), Start.AddMinutes(62))), windows.Court);
        Assert.Equal(new ConfirmWindow(Coach, new(Start.AddMinutes(-3), Start.AddMinutes(64))), coach);
        Assert.Equal(TimeSpan.Zero, windows.Court.Time.Start.Offset);
        Assert.Equal(TimeSpan.Zero, coach.Time.End.Offset);

        var tenant = Guid.NewGuid();
        var day = new ScheduleWindow(Start.AddHours(-2), Start.AddHours(3));
        var early = new ScheduleWindow(Start.AddMinutes(-2), Start.AddMinutes(-1));
        var late = new ScheduleWindow(Start.AddMinutes(64), Start.AddMinutes(65));
        var gate = new AvailabilityGate(new EmptyLedger());
        Assert.Equal(AvailabilityDecision.Eligible, await Evaluate(windows.Court, early));
        Assert.Equal(AvailabilityDecision.Break, await Evaluate(coach, early));
        Assert.Equal(AvailabilityDecision.Eligible, await Evaluate(coach, late));
        var shifted = Pair with { Start = Pair.Start.AddTicks(10), End = Pair.End.AddTicks(10) };
        Assert.Equal(AvailabilityDecision.Break, await Evaluate(shifted.PaddedWindows()!.Value.Coach!.Value, late));

        ValueTask<AvailabilityDecision> Evaluate(ConfirmWindow resource, ScheduleWindow pause) =>
            gate.EvaluateAsync(new(tenant, Venue, day, [day], [pause], []), new(tenant, resource.Id),
                resource.Time, CancellationToken.None);
    }

    [Fact]
    public void OneMicrosecondInsideTheBoundsIsFiniteAndTheCoachIsOptional()
    {
        var min = DateTimeOffset.MinValue.AddTicks(10);
        var max = DateTimeOffset.MaxValue.AddTicks(-9);
        var exact = Pair with { Start = min.AddSeconds(180), End = max.AddSeconds(-240) };
        Assert.Equal(new ScheduleWindow(min, max), exact.PaddedWindows()!.Value.Coach!.Value.Time);
        Assert.Null((exact with { End = exact.End.AddTicks(10) }).PaddedWindows());
        var solo = exact with { Start = min.AddSeconds(60), End = max.AddSeconds(-120), Coach = null };
        var soloWindows = solo.PaddedWindows()!.Value;
        Assert.Null(soloWindows.Coach);
        Assert.Equal(new ScheduleWindow(min, max), soloWindows.Court.Time);
        Assert.Null((solo with { Start = solo.Start.AddTicks(-10) }).PaddedWindows());
        Assert.Null((solo with { End = solo.End.AddTicks(10) }).PaddedWindows());
    }

    [Fact]
    public void NoPartialPairOrRoundingWhenOneInputIsInvalid()
    {
        var day = Pair with { Coach = new ConfirmResource(Coach, 86400, 86400) };
        Assert.Equal(new ScheduleWindow(Start.AddDays(-1), Pair.End.AddDays(1)), day.PaddedWindows()!.Value.Coach!.Value.Time);
        foreach (var invalid in new[]
        {
            Pair with { Start = Start.AddTicks(1) }, Pair with { End = Start },
            Pair with { Coach = new ConfirmResource(Coach, -1, 0) },
            Pair with { Coach = new ConfirmResource(Coach, 0, 86401) },
            Pair with { Court = new ConfirmResource(Court, int.MaxValue, 0) },
            Pair with { Coach = Pair.Court }
        })
            Assert.Null(invalid.PaddedWindows());
    }

    private sealed class EmptyLedger : ICanonicalLedgerReader
    {
        public ValueTask<ResourceLedgerSnapshot?> ReadAsync(CanonicalResource resource, ScheduleWindow window, int take,
            CancellationToken cancellation) =>
            ValueTask.FromResult<ResourceLedgerSnapshot?>(new(resource, window, LedgerFreshness.Current, []));
    }

    [Theory]
    [InlineData(1, 60)]
    [InlineData(1, 179)]
    [InlineData(2, 180)]
    public async Task InvalidPairDoesNotReadEvenTheFirstResource(int club, int seconds)
    {
        var tenant = Guid.Parse($"10000000-0000-0000-0000-{club:D12}");
        var command = Pair with { Start = DateTimeOffset.MinValue.AddSeconds(seconds) };
        Assert.True(command.Valid); // The original request is representable for receipt lookup.
        // No connection or transaction is needed for a malformed resource interval.
        await using var unopened = new NpgsqlConnection();
        var policy = new PostgresEffectiveAvailability(unopened, null!);
        var stamp = new PostgresVenueAuthority.ConfirmStamp(1, 1, Guid.NewGuid(), Guid.NewGuid());
        var result = await policy.EvaluateAsync(tenant, command, stamp, Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(new EffectiveAvailability(AvailabilityDecision.Unavailable), result);
    }
}

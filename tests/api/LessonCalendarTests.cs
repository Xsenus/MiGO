using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class LessonCalendarTests
{
    // Monday at the club. The second fixture date is Sunday.
    private static readonly DateTimeOffset Noon = new(2026, 12, 21, 12, 0, 0, TimeSpan.FromHours(7));
    private static readonly DateTime Next = Noon.AddHours(1).UtcDateTime;
    private static readonly ClubStore.Trainer Early = new(1, "A", [9,13,0,0,0,0,0,0,0,0,0,0,0,0], true);
    private static readonly ClubStore.Trainer Late = new(2, "B", [13,21,0,0,0,0,0,0,0,0,0,0,0,0], true);
    private static readonly ClubStore.Trainer Full = new(3, "C", [9,21,0,0,0,0,0,0,0,0,0,0,9,21], true);

    [Fact]
    public void AdjacentShiftsCannotBeCombinedToSellOneLesson()
    {
        var calendar = new ClubStore.LessonCalendar(Noon.AddHours(-2), true, [Early, Late], [], [], []);
        Assert.Equal([1], Assert.IsType<int[]>(calendar.Read(Noon, 60).AvailableCoaches));
        Assert.Equal([2], Assert.IsType<int[]>(calendar.Read(Noon.AddHours(1), 60).AvailableCoaches));
        var both = calendar.Read(Noon.AddMinutes(30), 90);
        Assert.Empty(both.AvailableCoaches!);
        Assert.False(both.WithCoach(1));
        Assert.True(both.Available(1));
    }

    [Fact]
    public void WholeIntervalRequiresOneCourtAndOneTrainerEvenWhenOnlyOneMinuteOverlaps()
    {
        var calendar = new ClubStore.LessonCalendar(Noon.AddHours(-1), true,
            [Early, Full, Full with { Id = 4 }, Full with { Id = 5, Enabled = false }],
            [(Noon.UtcDateTime, 2), (Next, 1)], [Next], [(Next, 3)]);
        var at = Noon.AddMinutes(15).ToUniversalTime();
        var adjacent = calendar.Read(at, 45);
        Assert.Equal([1, 3], adjacent.FreeCourts);
        Assert.Equal([1, 3, 4], Assert.IsType<int[]>(adjacent.AvailableCoaches));
        Assert.True(adjacent.WithCoach(1));
        var overlaps = calendar.Read(at, 46);
        Assert.Equal([3], overlaps.FreeCourts);
        Assert.Equal([4], Assert.IsType<int[]>(overlaps.AvailableCoaches));
        Assert.False(overlaps.WithCoach(1));
        Assert.False(overlaps.WithCoach(2));
        Assert.True(overlaps.WithCoach(3));
        Assert.True(calendar.Read(Noon.AddHours(2), 60).WithCoach(1));
    }

    [Fact]
    public void KeepShiftChoicesForMovesEvenWhenEveryCourtIsOccupied()
    {
        var calendar = new ClubStore.LessonCalendar(Noon.AddHours(-1), true,
            [Full], [(Next, 1), (Next, 2), (Next, 3)], [], []);
        var slot = calendar.Read(Noon, 90);
        Assert.Empty(slot.FreeCourts);
        Assert.Equal([3], Assert.IsType<int[]>(slot.AvailableCoaches));
        foreach (int court in new[] { 1, 2, 3 }) Assert.False(slot.WithCoach(court));
    }

    [Fact]
    public void AHoldOrABusyMiddleHourCannotBeSkippedByCheckingJustBothEnds()
    {
        var calendar = new ClubStore.LessonCalendar(Noon.AddHours(-1), true,
            [Full], [(Next, 2)], [Next], [(Next, 0)]);
        Assert.True(calendar.Read(Noon, 60).WithCoach(1));
        Assert.True(calendar.Read(Noon.AddHours(2), 60).WithCoach(2));
        var interval = calendar.Read(Noon, 180);
        Assert.Equal([1, 3], interval.FreeCourts);
        Assert.Empty(interval.AvailableCoaches!);
        Assert.False(interval.WithCoach(3));
    }

    [Fact]
    public void GenericCoachingRetainsNullIdsAndChecksTheWholeInterval()
    {
        var calendar = new ClubStore.LessonCalendar(Noon.AddHours(-1), true, null,
            [(Next, 1)], [Next], null);
        var half = Noon.AddMinutes(30);
        Assert.True(calendar.Read(half, 30).WithCoach(2));
        var longer = calendar.Read(half, 90);
        Assert.Null(longer.AvailableCoaches);
        Assert.False(longer.Available(1));
        Assert.True(longer.Available(2));
        Assert.False(longer.WithCoach(2));
        Assert.False(new ClubStore.LessonCalendar(Noon.AddHours(-1), false, null, [], [], null)
            .Read(half, 30).WithCoach(2));
    }

    [Fact]
    public void NoTrainerWhenTheProfileIsOffOrPersonalTimesAreMissing()
    {
        foreach (var calendar in new ClubStore.LessonCalendar[]
        {
            new(Noon.AddHours(-1), false, [Full], [], [], []),
            new(Noon.AddHours(-1), true, [Full], [], [], null),
            new(Noon.AddHours(-1), true, [Full with { Enabled = false }], [], [], [])
        })
        {
            var slot = calendar.Read(Noon, 120);
            Assert.Empty(slot.AvailableCoaches!);
            Assert.True(slot.Available(1));
            Assert.False(slot.WithCoach(1));
        }
    }

    [Fact]
    public void ClubWeekAndClockApplyToTheActualStartNotItsRoundedHour()
    {
        var calendar = new ClubStore.LessonCalendar(Noon, true, [Full], [], [], []);
        var elapsed = calendar.Read(Noon, 60);
        Assert.True(elapsed.Elapsed);
        Assert.Empty(elapsed.FreeCourts);
        Assert.Empty(elapsed.AvailableCoaches!);
        Assert.True(calendar.Read(Noon.AddMinutes(1), 60).WithCoach(3));
        Assert.False(calendar.Read(Noon.AddDays(1), 60).WithCoach(3));
        var sunday = Noon.AddDays(6).AddHours(-3).ToOffset(TimeSpan.FromHours(-8));
        Assert.True(calendar.Read(sunday, 720).WithCoach(3));
        foreach (int outside in new[] { -1, 7 })
            Assert.Equal("stale", Assert.Throws<ClubFailure>(() => calendar.Read(Noon.AddDays(outside), 60)).Code);
    }

    [Theory]
    [InlineData(-181, 1)]
    [InlineData(0, 0)]
    [InlineData(0, -1)]
    [InlineData(0, int.MaxValue)]
    [InlineData(-180, 721)]
    [InlineData(510, 31)]
    [InlineData(540, 1)]
    public void ReadAndLocksRejectIntervalsOutsideClubHours(int offset, int minutes)
    {
        var start = Noon.AddMinutes(offset);
        var calendar = new ClubStore.LessonCalendar(Noon.AddHours(-4), true, [Full], [], [], []);
        Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => calendar.Read(start, minutes)).Code);
        Assert.Equal("invalid", Assert.Throws<ClubFailure>(() => ClubStore.SlotKeys(start, 1, true, minutes)).Code);
    }

    [Fact]
    public void NoTrainerMarkerBlocksOnlyCoachingAndSurvivesMultiDayQueueReads()
    {
        var marker = ClubStore.OccupancyKeys(Next, 0, true);
        int trainer = Assert.Single(marker);
        foreach (int court in new[] { 1, 2, 3 })
        {
            Assert.Contains(trainer, ClubStore.SlotKeys(Noon, court, true, 61));
            Assert.DoesNotContain(trainer, ClubStore.SlotKeys(Noon, court, false, 61));
            Assert.DoesNotContain(trainer, ClubStore.SlotKeys(Noon, court, true, 60));
            Assert.Equal(ClubStore.SlotKeys(Noon, court, true), ClubStore.OccupancyKeys(Noon, court, true));
        }
        var midnight = Noon.AddHours(12);
        Assert.Equal(trainer + 11 * 4, Assert.Single(ClubStore.OccupancyKeys(midnight, 0, true)));
        Assert.Throws<ClubFailure>(() => ClubStore.OccupancyKeys(Noon, 0, false));
        Assert.Throws<ClubFailure>(() => ClubStore.SlotKeys(Noon, 0, true));
    }

    [Fact]
    public void RejectSubMinuteRequestsAndInvalidCourtInsteadOfLockingTheCoachKey()
    {
        var calendar = new ClubStore.LessonCalendar(Noon.AddHours(-1), true, [Full], [], [], []);
        Assert.Throws<ClubFailure>(() => calendar.Read(Noon.AddTicks(1), 60));
        Assert.Throws<ClubFailure>(() => ClubStore.SlotKeys(Noon.AddSeconds(1), 1, false));
        Assert.Throws<ClubFailure>(() => ClubStore.SlotKeys(Noon, 0, false));
        Assert.Throws<ClubFailure>(() => ClubStore.SlotKeys(Noon, 4, true));
    }

    [Theory]
    [InlineData(0, 60, 1)]
    [InlineData(30, 30, 1)]
    [InlineData(30, 31, 2)]
    [InlineData(30, 90, 2)]
    [InlineData(30, 91, 3)]
    [InlineData(0, 180, 3)]
    public void LocksMatchEveryExistingQueueAndCourtKeyInChronologicalOrder(int offset, int minutes, int count)
    {
        var start = Noon.AddMinutes(offset).ToUniversalTime();
        var keys = ClubStore.SlotKeys(start, 2, true, minutes);
        int first = checked((int)(Noon.ToUnixTimeSeconds() / 3600 * 4));
        var gates = Enumerable.Range(0, count).Select(i => first + 4 * i).ToArray();
        Assert.Equal(gates.SelectMany(h => new[] { h, h + 2 }), keys);
        Assert.Equal(gates.Select(h => h + 2), ClubStore.SlotKeys(start, 2, false, minutes));
        Assert.Equal(gates, keys.Intersect(ClubStore.SlotKeys(start, 1, true, minutes)));
        Assert.Empty(keys.Intersect(ClubStore.SlotKeys(start, 1, false, minutes)));
        Assert.Empty(keys.Intersect(ClubStore.SlotKeys(Noon.AddHours(count), 2, true)));
    }
}

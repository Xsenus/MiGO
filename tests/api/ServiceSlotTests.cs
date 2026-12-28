using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ServiceSlotTests
{
    private static BookingWindow Game(DateTimeOffset start, int minutes = 60) =>
        new(Guid.NewGuid(), new(Guid.NewGuid(), 300, 600), new(Guid.NewGuid(), 120, 180),
            start, start.AddMinutes(minutes)) { ExpectedPublication = 3 };

    [Fact]
    public void RepeatedHourNeedsOffsetAndCarriesElapsedGameTime()
    {
        var local = new DateTime(2025, 10, 26, 2, 30, 0, DateTimeKind.Unspecified);
        var first = new DateTimeOffset(local, TimeSpan.FromHours(2));
        var second = new DateTimeOffset(local, TimeSpan.FromHours(1));
        var early = ServiceSlot.Project(Game(first.ToUniversalTime()), "Europe/Berlin", 7200, 3600);
        var late = ServiceSlot.Project(Game(second.ToOffset(TimeSpan.FromHours(7))), "Europe/Berlin", 3600, 3600);
        Assert.NotNull(early);
        Assert.NotNull(late);
        Assert.True(early.Start.EqualsExact(first));
        Assert.True(early.End.EqualsExact(second));
        Assert.True(late.Start.EqualsExact(second));
        Assert.Equal(3, late.End.Hour);
        Assert.Equal(TimeSpan.FromHours(1), early.End - early.Start);
        Assert.False(early.Matches(local, null));
        Assert.False(early.Matches(local, TimeSpan.Zero));
        Assert.False(early.Matches(local, second.Offset));
        Assert.True(early.Matches(local, first.Offset));
        Assert.True(late.Matches(local, second.Offset));
        Assert.False(late.Matches(local, first.Offset));
        Assert.False(late.Matches(DateTime.SpecifyKind(local, DateTimeKind.Local), second.Offset));
        Assert.False(late.Matches(DateTime.SpecifyKind(local, DateTimeKind.Utc), second.Offset));
    }

    [Fact]
    public void SpringGapNeverAppearsAsAStartOrChargedExtraHour()
    {
        var instant = new DateTimeOffset(2025, 3, 30, 0, 30, 0, TimeSpan.Zero);
        var result = ServiceSlot.Project(Game(instant), "Europe/Berlin", 3600, 7200);
        Assert.NotNull(result);
        Assert.Equal(1, result.Start.Hour);
        Assert.Equal(3, result.End.Hour);
        Assert.Equal(60, (result.End - result.Start).TotalMinutes);
        var gap = new DateTime(2025, 3, 30, 2, 30, 0);
        foreach (var offset in new[] { TimeSpan.FromHours(1), TimeSpan.FromHours(2) })
        {
            var candidate = new DateTimeOffset(gap, offset);
            int seconds = candidate.UtcDateTime.Hour == 0 ? 3600 : 7200;
            var slot = ServiceSlot.Project(Game(candidate), "Europe/Berlin", seconds, 7200);
            Assert.NotNull(slot);
            Assert.False(slot.Matches(gap, offset));
        }
    }

    [Theory]
    [InlineData(0, "UTC")]
    [InlineData(20700, "Asia/Kathmandu")]
    [InlineData(-12600, "America/St_Johns")]
    public void MinuteOffsetsPreserveTheMicrosecondAndExcludeBuffers(int seconds, string zone)
    {
        var utc = new DateTimeOffset(2044, 1, 15, 23, 55, 0, TimeSpan.Zero).AddTicks(10);
        var slot = ServiceSlot.Project(Game(utc, 45), zone, seconds, seconds);
        Assert.NotNull(slot);
        Assert.Equal(zone, slot.Zone);
        Assert.Equal(utc, slot.Start);
        Assert.Equal(utc.AddMinutes(45), slot.End);
        Assert.Equal(TimeSpan.FromSeconds(seconds), slot.Start.Offset);
        Assert.True(slot.Matches(slot.Start.DateTime, slot.Start.Offset));
        Assert.False(slot.Matches(slot.Start.DateTime.AddTicks(10), slot.Start.Offset));
    }

    [Fact]
    public void UnsupportedOffsetsAndUnrepresentableDatesFailClosed()
    {
        var normal = Game(new(2044, 1, 15, 8, 0, 0, TimeSpan.Zero));
        foreach (var bad in new[] { int.MinValue, -50460, -1, 1, 50460, int.MaxValue })
        {
            Assert.Null(ServiceSlot.Project(normal, "Europe/Berlin", 0, bad));
            Assert.Null(ServiceSlot.Project(normal, "Europe/Berlin", bad, 0));
        }
        Assert.Null(ServiceSlot.Project(normal, "", 0, 0));
        Assert.Null(ServiceSlot.Project(normal with { ExpectedPublication = null }, "UTC", 0, 0));
        Assert.Null(ServiceSlot.Project(normal with { End = normal.Start }, "UTC", 0, 0));
        Assert.Null(ServiceSlot.Project(Game(DateTimeOffset.MinValue.AddMinutes(1)), "Etc/GMT+1", -3600, -3600));
        Assert.Null(ServiceSlot.Project(Game(DateTimeOffset.MaxValue.AddTicks(-9).AddHours(-1)), "Etc/GMT-1", 3600, 3600));
    }
}

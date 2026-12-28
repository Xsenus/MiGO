using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using Npgsql;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class BookingAvailabilityTests
{
    private static readonly DateTimeOffset Start = new(2044, 1, 15, 8, 0, 0, TimeSpan.Zero);
    private static readonly VerifiedVenueCalendarContext Context =
        new("fixture-a", new(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid())));
    private static readonly BookingWindow Window =
        new(Guid.NewGuid(), new(Guid.NewGuid(), 0, 0), new ConfirmResource(Guid.NewGuid(), 30, 0), Start, Start.AddHours(1));

    [Fact]
    public void ReadRequiresNeitherAnIntentKeyNorAnExistingBooking()
    {
        var command = new ConfirmBookingCommand(Window.Venue, Window.Court, Window.Coach, Window.Start, Window.End, "");
        Assert.Equal(Window, command.Window);
        Assert.True(command.Window.Valid);
        Assert.False(command.Valid);
        Assert.True((command with { Key = "one" }).Valid);
        Assert.Equal(Window, (command with { Key = "two" }).Window);
    }

    [Fact]
    public void InvalidInputCannotPassEitherPath()
    {
        foreach (var request in new[] {
            Window with { Court = default }, Window with { Venue = Guid.Empty },
            Window with { Coach = Window.Court }, Window with { Coach = new ConfirmResource(Guid.NewGuid(), 1, 86401) },
            Window with { Court = Window.Court with { Before = -1 } }, Window with { Start = Start.AddTicks(1) },
            Window with { End = Window.Start }, Window with { End = Window.Start.AddTicks(-10) },
            Window with { End = Window.End.AddTicks(-1) }
        })
        {
            Assert.False(request.Valid);
            Assert.False(new ConfirmBookingCommand(request.Venue, request.Court, request.Coach,
                request.Start, request.End, "key").Valid);
        }
    }

    [Fact]
    public async Task ReadAndConfirmRequireBothPaddedWindowsToBeFinite()
    {
        var request = new ConfirmBookingCommand(Window.Venue, Window.Court, Window.Coach, Window.Start, Window.End, "key");
        Assert.Equal(request.PaddedWindows(), request.Window.PaddedWindows());
        var edge = request with { Start = DateTimeOffset.MinValue.AddSeconds(30) };
        Assert.True(edge.Valid);
        Assert.NotNull((edge.Window with { Coach = null }).PaddedWindows());
        Assert.Null(edge.PaddedWindows());
        Assert.Null(edge.Window.PaddedWindows());
        var first = NpgsqlDataSource.Create("Host=localhost");
        var second = NpgsqlDataSource.Create("Host=localhost");
        await first.DisposeAsync();
        await second.DisposeAsync();
        Assert.Equal(AvailabilityDecision.Unavailable, await new PostgresBookingAvailability(first, second)
            .ReadAsync(Context, edge.Window, default));
    }

    [Fact]
    public void OneMicrosecondIsAValidWindow()
    {
        var request = Window with { Start = Start.ToOffset(TimeSpan.FromHours(7)), End = Start.AddTicks(10), Coach = null };
        Assert.True(request.Valid);
    }

    [Fact]
    public async Task DeniedBeforeConnectingWhenContextOrWindowIsMissing()
    {
        // Disposed sources make an accidental attempt to connect observable.
        var first = NpgsqlDataSource.Create("Host=localhost");
        var second = NpgsqlDataSource.Create("Host=localhost");
        await first.DisposeAsync();
        await second.DisposeAsync();
        IBookingAvailability reader = new PostgresBookingAvailability(first, second);
        Assert.Equal(AvailabilityDecision.Unavailable, await reader.ReadAsync(default, Window, default));
        Assert.Equal(AvailabilityDecision.Unavailable, await reader.ReadAsync(Context, default, default));
        Assert.Equal(AvailabilityDecision.Unavailable, await reader.ReadAsync(Context with { RegisteredPublicId = "-a" }, Window, default));
        Assert.Equal(AvailabilityDecision.Unavailable, await new PostgresBookingAvailability(first, first)
            .ReadAsync(Context, Window, default));
    }

    [Fact]
    public async Task CallerCancellationIsNotAnAvailabilityAnswer()
    {
        await using var resolver = NpgsqlDataSource.Create("Host=localhost");
        await using var reader = NpgsqlDataSource.Create("Host=localhost");
        var service = new PostgresBookingAvailability(resolver, reader);
        using var request = new CancellationTokenSource();
        request.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReadAsync(Context, Window, request.Token).AsTask());
    }
}

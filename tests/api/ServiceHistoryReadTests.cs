using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ServiceHistoryReadTests
{
    private static readonly Guid Venue = Guid.NewGuid(), Court = Guid.NewGuid(), Number = Guid.NewGuid();
    private const string Zone = "Europe/Berlin";
    private static readonly VerifiedVenueCalendarContext Actor = new("fixture-a",
        new(Guid.NewGuid(), new(Guid.NewGuid(), Guid.NewGuid())));
    private static readonly DateTimeOffset Start = new DateTimeOffset(2044, 1, 15, 9, 5, 0,
        TimeSpan.FromHours(1)).AddTicks(10);
    private static readonly ServiceHistoryEntry Entry = new(Venue, Number, Court, Guid.NewGuid(), Start,
        Start.AddMinutes(45), Zone, "XXX", long.MaxValue);

    private sealed class Reader(ServiceHistoryEntry? entry) : IServiceBookingHistory
    {
        internal readonly List<ServiceHistoryQuery> Calls = [];
        public ValueTask<ServiceHistoryEntry?> FindAsync(VerifiedVenueCalendarContext actor, ServiceHistoryQuery query,
            CancellationToken ct)
        {
            Assert.Equal(Actor, actor);
            Calls.Add(query);
            return ValueTask.FromResult(entry);
        }
    }

    private static JsonElement ByTime => JsonSerializer.SerializeToElement(new object[] { 1, "2044-01-15T09:05:00.000001+01:00" });
    private static JsonElement ByNumber => JsonSerializer.SerializeToElement(new[] { Number });

    [Fact]
    public async Task MapsOnlyTheOriginalReceiptAndPreservesPrecision()
    {
        var reader = new Reader(Entry);
        var read = new ServiceHistoryRead(reader, Venue, [Court], Zone);
        var result = await read.FindAsync(Actor, ByTime, default);
        Assert.Equal(new ServiceHistoryRead.Summary(Number, 1, true, "2044-01-15T09:05:00.000001+01:00",
            "2044-01-15T09:50:00.000001+01:00", Zone, "XXX", "9223372036854775807"), result?.Receipt);
        Assert.Equal(result, await read.FindAsync(Actor, ByNumber, default));
        Assert.Equal(new ServiceHistoryQuery(Venue, null, Court, Start), reader.Calls[0]);
        Assert.Equal(new ServiceHistoryQuery(Venue, Number, null, null), reader.Calls[1]);
    }

    [Fact]
    public async Task NoImplicitIdentityOrTimeNormalization()
    {
        var reader = new Reader(Entry);
        var read = new ServiceHistoryRead(reader, Venue, [Court], Zone);
        object[] cases = [new { venue = Venue, booking = Number }, new[] { Guid.Empty }, new[] { Number, Venue },
            new object[] { 1, "2044-01-15T09:05:00.000001Z" }, new object[] { 1, "2044-01-15T09:05:00.000001-00:00" },
            new object[] { 2, "2044-01-15T09:05:00.000001+01:00" }, new object[] { 1, "09:05", Venue }];
        foreach (var value in cases)
            Assert.Null(await read.FindAsync(Actor, JsonSerializer.SerializeToElement(value), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            read.FindAsync(Actor, ByTime, new CancellationToken(true)).AsTask());
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task UnavailableOrInconsistentCannotReturnPartialFields()
    {
        ServiceHistoryEntry?[] cases = [null, Entry with { Venue = Guid.NewGuid() }, Entry with { Court = Guid.NewGuid() },
            Entry with { Currency = "RUB" }, Entry with { End = Start }, Entry with { Zone = "UTC" },
            Entry with { Start = Start.ToUniversalTime() }, Entry with { MinorUnits = -1 }];
        foreach (var value in cases)
        {
            var read = new ServiceHistoryRead(new Reader(value), Venue, [Court], Zone);
            Assert.Equal(new ServiceHistoryRead.Reply(null), await read.FindAsync(Actor, ByTime, default));
        }
        var other = new ServiceHistoryRead(new Reader(Entry with { Booking = Guid.NewGuid() }), Venue, [Court], Zone);
        Assert.Equal(new ServiceHistoryRead.Reply(null), await other.FindAsync(Actor, ByNumber, default));
    }
}

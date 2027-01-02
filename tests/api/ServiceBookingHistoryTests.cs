using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistoryNeedsNeitherTheTabNorTodaysOfferButRequiresExactLocalTime(bool repeated)
    {
        source.RepeatedHour = repeated;
        var (prepared, view) = await PrepareAsync(Terms());
        var command = ServiceBooking.Command(prepared.Source.Offer.Window, First.Service, PriceKey)
            with { PriceChecksum = prepared.Checksum };
        var next = Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } };
        clock.Now = Deadline.AddDays(1);
        var byId = new ServiceHistoryQuery(Venue, Receipt.Booking, null, null);
        var byTime = new ServiceHistoryQuery(Venue, null, Court, view.Start);
        ServiceHistoryEntry? Find(ServiceHistoryQuery query)
        {
            var match = new ServiceHistoryMatch(next, query);
            Assert.True(match.Inspect(Receipt.Booking, PriceKey, command.Fingerprint(), prepared.Checksum, prepared.Payload));
            return match.Result;
        }

        var history = Find(byId);
        Assert.NotNull(history);
        Assert.Equal(history, Find(byTime));
        Assert.Equal(Receipt.Booking, history.Booking);
        Assert.Equal(Court, history.Court);
        Assert.Null(history.Coach);
        Assert.Equal(1400, history.MinorUnits);
        Assert.True(view.Start.EqualsExact(history.Start));
        Assert.True(view.End.EqualsExact(history.End));
        Assert.Equal(repeated, history.Start.DateTime == history.End.DateTime);
        Assert.Null(Find(byId with { Booking = Guid.NewGuid() }));
        Assert.Null(Find(byTime with { Court = Guid.NewGuid() }));
        Assert.Null(Find(byTime with { Start = view.Start.AddTicks(10) }));
        Assert.Null(Find(byTime with { Start = view.Start.AddMinutes(-1) }));
        Assert.Null(Find(byTime with { Start = view.Start.ToUniversalTime() }));
        Assert.Null(Find(byTime with { Start = view.End }));
        var fields = typeof(ServiceHistoryEntry).GetProperties().Select(p => p.Name).Order().ToArray();
        Assert.Equal(new[] { "Booking", "Coach", "Court", "Currency", "End", "MinorUnits", "Start", "Venue", "Zone" }, fields);
    }

    [Fact]
    public async Task HistoryCannotTrustAnOrphanedPriceOrAnUnrelatedReceipt()
    {
        var (prepared, _) = await PrepareAsync(Terms());
        var command = ServiceBooking.Command(prepared.Source.Offer.Window, First.Service, PriceKey)
            with { PriceChecksum = prepared.Checksum };
        var checksum = prepared.Checksum;
        var payload = prepared.Payload;
        var fingerprint = command.Fingerprint();
        ServiceHistoryEntry? Read(VerifiedVenueCalendarContext actor, Guid? venue = null, string key = PriceKey,
            byte[]? proof = null, string? digest = null, string? document = null) =>
            PreparedServicePrice.FromHistory(actor, venue ?? Venue, Receipt.Booking, key,
                proof ?? fingerprint, digest ?? checksum, document ?? payload)?.Entry;

        Assert.NotNull(Read(Context));
        foreach (var scope in new[] { new StandAccountScope(Guid.NewGuid(), Account), new(Tenant, Guid.NewGuid()) })
            Assert.Null(Read(Context with { Session = Context.Session with { Scope = scope } }));
        Assert.Null(Read(default));
        Assert.Null(Read(Context, venue: Guid.NewGuid()));
        Assert.Null(Read(Context, key: "another"));
        Assert.Null(Read(Context, proof: (command with { PriceChecksum = null }).Fingerprint()));
        Assert.Null(Read(Context, proof: (command with { Court = command.Court with { After = 0 } }).Fingerprint()));
        Assert.Null(Read(Context, digest: new string('A', 64)));
        Assert.Null(Read(Context, document: payload + " "));
        Assert.Null(Read(Context, document: new string('x', 65537)));
        // Even independently bound malformed timestamps must be rejected before DateTimeOffset construction.
        foreach (var ticks in new[] { long.MinValue, 0L, long.MaxValue })
        {
            var altered = payload.Replace($"\"start\":{command.Start.UtcTicks}", $"\"start\":{ticks}");
            Assert.NotEqual(payload, altered);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"service-price:v1\n{PriceKey}\n{altered}")));
            Assert.Null(Read(Context, digest: digest, document: altered));
        }
    }

    [Fact]
    public async Task HistoryHasNoFirstMatchFallbackWhenCandidatesAreAmbiguousCorruptOrTruncated()
    {
        var (prepared, view) = await PrepareAsync(Terms());
        var command = ServiceBooking.Command(prepared.Source.Offer.Window, First.Service, PriceKey)
            with { PriceChecksum = prepared.Checksum };
        var query = new ServiceHistoryQuery(Venue, null, Court, view.Start);
        var match = new ServiceHistoryMatch(Context, query);
        bool Add(Guid id, string key = PriceKey) =>
            match.Inspect(id, key, command.Fingerprint(), prepared.Checksum, prepared.Payload);
        Assert.Null(match.Result);
        Assert.True(Add(Receipt.Booking));
        Assert.False(Add(Guid.NewGuid()));
        Assert.Null(match.Result);
        match = new(Context, query);
        Assert.True(Add(Receipt.Booking));
        Assert.False(Add(Guid.NewGuid(), "not-the-original"));
        Assert.Null(match.Result);
        match = new(Context, new(Venue, Receipt.Booking, null, null));
        Assert.True(Add(Receipt.Booking));
        Assert.NotNull(match.Result);
        Assert.False(Add(Guid.NewGuid()));
        Assert.Null(match.Result);
        match = new(Context, new(Venue, Receipt.Booking, null, null));
        Assert.True(Add(Guid.NewGuid()));
        Assert.False(Add(Receipt.Booking));
        Assert.Null(match.Result);
    }

    [Fact]
    public async Task HistoryRejectsIncompleteOrMixedSearchesBeforeOpeningAConnection()
    {
        await using var resolver = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        await using var reader = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        IServiceBookingHistory history = new PostgresServiceBookingHistory(resolver, reader);
        var valid = new ServiceHistoryQuery(Venue, Receipt.Booking, null, null);
        ServiceHistoryQuery[] bad = [
            default, valid with { Venue = Guid.Empty }, valid with { Booking = Guid.Empty },
            valid with { Court = Court }, valid with { Start = Start }, new(Venue, null, null, Start),
            new(Venue, null, Court, null), new(Venue, null, Guid.Empty, Start),
            new(Venue, null, Court, DateTimeOffset.MinValue), new(Venue, null, Court, Start.AddTicks(1))
        ];
        foreach (var query in bad)
        {
            Assert.False(query.Valid);
            Assert.Null(await history.FindAsync(Context, query, default));
        }
        Assert.Null(await history.FindAsync(default, valid, default));
        Assert.Null(await new PostgresServiceBookingHistory(reader, reader).FindAsync(Context, valid, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            history.FindAsync(Context, valid, new CancellationToken(true)).AsTask());
    }
}

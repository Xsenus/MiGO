using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private sealed record CourtReceipt(Guid CourtId, Guid Booking, string Key, byte[] Proof, PreparedServicePrice Price)
    {
        internal bool Add(ServiceHistoryMatch match) =>
            match.Inspect(Booking, Key, Proof, Price.Checksum, Price.Payload);
    }

    private async Task<CourtReceipt> ReserveCourtAsync(Guid court, int index)
    {
        var selection = First with { Court = court };
        var terms = Terms() with { Court = court };
        var book = Book(terms);
        var page = await book.SearchAsync(Context, selection, 1, 30, terms, Deadline, default);
        var view = Assert.Single(Assert.IsType<ServiceStartView[]>(page));
        var key = $"court-{index}";
        var selected = await book.PreparePriceAsync(Context, selection with { Start = view.Start }, terms,
            Claim(view), key, default);
        var price = Assert.IsType<PreparedServicePrice>(selected);
        var command = ServiceBooking.Command(price.Source.Offer.Window, selection.Service, key)
            with { PriceChecksum = price.Checksum };
        return new(court, Guid.NewGuid(), key, command.Fingerprint(), price);
    }

    [Fact]
    public async Task HistoryAtOneStartCoversEveryCourtOfAFullVenueInEitherOrder()
    {
        source.Indices = [0];
        var receipts = new List<CourtReceipt>();
        for (int i = 0; i < 64; i++)
            receipts.Add(await ReserveCourtAsync(Guid.NewGuid(), i));
        var site = new HistoryVenue(Tenant, Venue, "Берлин", "Europe/Berlin",
            receipts.Select(r => r.CourtId).ToArray());
        Assert.True(site.Valid);
        Assert.False((site with { Courts = [.. site.Courts, Guid.NewGuid()] }).Valid);

        var last = receipts[^1];
        var start = last.Price.Source.Slot.Start;
        var query = new ServiceHistoryQuery(Venue, null, last.CourtId, start) { Site = site };
        var byId = new ServiceHistoryMatch(Context, new(Venue, last.Booking, null, null) { Site = site });
        Assert.True(last.Add(byId));
        Assert.NotNull(byId.Result);
        foreach (var rows in new[] { receipts.ToArray(), receipts.AsEnumerable().Reverse().ToArray() })
        {
            var match = new ServiceHistoryMatch(Context, query);
            foreach (var row in rows) Assert.True(row.Add(match));
            Assert.Equal(byId.Result, match.Result);
            Assert.Equal(last.Booking, match.Result!.Booking);
            Assert.True(start.EqualsExact(match.Result.Start));
            Assert.False((receipts[1] with { Booking = Guid.NewGuid() }).Add(match));
            Assert.Null(match.Result);
        }
    }

    [Fact]
    public async Task ASecondMatchOrDamagedDocumentOnTheLastCourtInvalidatesAnEarlierHit()
    {
        source.Indices = [0];
        var chosen = await ReserveCourtAsync(Court, 1);
        var query = new ServiceHistoryQuery(Venue, null, Court, chosen.Price.Source.Slot.Start);
        var ambiguous = new ServiceHistoryMatch(Context, query);
        var damaged = new ServiceHistoryMatch(Context, query);
        Assert.True(chosen.Add(ambiguous));
        Assert.True(chosen.Add(damaged));
        for (int i = 2; i < 64; i++)
        {
            var other = await ReserveCourtAsync(Guid.NewGuid(), i);
            Assert.True(other.Add(ambiguous));
            Assert.True(other.Add(damaged));
        }
        var duplicate = await ReserveCourtAsync(Court, 64);
        Assert.False(duplicate.Add(ambiguous));
        Assert.Null(ambiguous.Result);
        var corrupt = await ReserveCourtAsync(Guid.NewGuid(), 64);
        Assert.False((corrupt with { Proof = chosen.Proof }).Add(damaged));
        Assert.Null(damaged.Result);
    }
}

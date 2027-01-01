using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Schedule.ReadProbe;

internal sealed partial class ServicePriceOfferProof
{
    private async Task CheckDurationsAsync(ServiceBooking booking, VerifiedVenueCalendarContext a,
        VerifiedVenueCalendarContext b, ServicePriceTerms left, ServicePriceTerms right, bool occupied, CancellationToken ct)
    {
        var clock = new Clock(choice.Start.AddHours(-2));
        var offers = booking.CreateOfferBook(clock, [left.Version, right.Version]);
        var first = choice with { Start = choice.Start.ToOffset(TimeSpan.FromMinutes(345)) };
        var east = new ServiceStartSearch(first, 2, 30, [90]);
        var west = new ServiceStartSearch(first, 2, 30, [90, 60, 30]);
        // A has two allowed durations. At both starts only the shorter game fits before court cleanup.
        var berlin = await offers.SearchAsync(a, east, left, deadline, ct);
        if (berlin is null || !berlin.Select(r => r.MinorUnits).SequenceEqual(occupied ? Array.Empty<long>() : [1100L, 1350L]) ||
            berlin.Where((r, i) => r.Zone != "Europe/Berlin" ||
                !r.Start.EqualsExact(choice.Start.AddMinutes(i * 30).ToOffset(TimeSpan.FromHours(1))) ||
                r.End - r.Start != TimeSpan.FromMinutes(45)).Any() ||
            await offers.SearchAsync(a, west, left, deadline, ct) is not null ||
            await booking.ReadStartsAsync(a with { RegisteredPublicId = b.RegisteredPublicId }, east, ct) is not null)
            throw new ProofFailure("Duration search crossed clubs, the edition, a booking or the padded break.");

        // B has the same IDs and a stepped range. No conflict in A may hide a start here.
        var utc = await offers.SearchAsync(b, west, right, deadline, ct);
        int[] lengths = [30, 45, 60, 90];
        if (utc is not { Length: 8 } || utc.Select(v => v.QuoteId).Distinct().Count() != 8)
            throw new ProofFailure("Expected two groups of four independent offers.");
        for (int i = 0; i < utc.Length; i++)
        {
            var minutes = lengths[i % lengths.Length];
            var expected = choice.Start.AddMinutes(i / lengths.Length * 30).ToUniversalTime();
            var row = utc[i];
            if (row.Zone != "UTC" || !row.Start.EqualsExact(expected) ||
                !row.End.EqualsExact(expected.AddMinutes(minutes)) || row.Minutes != minutes || row.MinorUnits != 40L * minutes ||
                row.Currency != "XXX" || row.ExpiresAt != deadline)
                throw new ProofFailure("Duration search changed a local time, price or deadline.");
        }

        static QuoteClaim Displayed(ServiceStartView view) =>
            new(view.QuoteId, new(view.Start, view.End), view.Currency, view.MinorUnits);
        var chosen = choice with { Start = utc[0].Start, Minutes = utc[0].Minutes };
        var claim = Displayed(utc[0]);
        if (await offers.CheckAsync(b, chosen, right, claim, ct) is null ||
            await offers.CheckAsync(b, chosen with { Minutes = 90 }, right, claim, ct) is not null ||
            await offers.CheckAsync(b, chosen, right, claim with { QuoteId = utc[3].QuoteId }, ct) is not null ||
            await offers.CheckAsync(a, choice, left, Displayed(utc[1]), ct) is not null)
            throw new ProofFailure("A selection did not bind the club and exact duration.");
    }
}

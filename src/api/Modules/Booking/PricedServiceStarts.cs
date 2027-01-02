using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

internal interface IServiceStartReader
{
    ValueTask<ServiceSlot[]?> ReadStartsAsync(VerifiedVenueCalendarContext context, ServiceStarts page,
        CancellationToken cancellation);
}

internal sealed partial class ServicePriceOffer
{
    // The server retains the offer. A client can display a slot and return a claim, never supply an offer.
    internal sealed class PricedStart
    {
        internal ServiceSlot Slot { get; }
        internal ServicePriceOffer Offer { get; }

        internal PricedStart(ServiceSlot slot, ServicePriceOffer offer) => (Slot, Offer) = (slot, offer);

        internal ValueTask<ServicePriceOffer?> CheckAsync(Reader reader, VerifiedVenueCalendarContext context,
            BookingSelectionRequest selection, ServicePriceTerms? terms, QuoteClaim claim, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // Equal instants are not sufficient. Require the occurrence and local clock that were shown.
            if (!Slot.Matches(selection.Start.DateTime, selection.Start.Offset) ||
                Slot.Start != Offer.Window.Start || Slot.End != Offer.Window.End)
                return ValueTask.FromResult<ServicePriceOffer?>(null);
            return reader.CheckAsync(context, selection, terms, Offer, claim, ct);
        }
    }

    internal sealed class StartReader(BookingServiceTimes calendar, IServiceStartReader availability, TimeProvider clock)
    {
        internal ValueTask<PricedStart[]?> IssueAsync(VerifiedVenueCalendarContext context,
            BookingSelectionRequest first, int count, int stepMinutes, ServicePriceTerms? terms,
            DateTimeOffset expiresAt, CancellationToken ct) =>
            IssueAsync(context, new(first, count, stepMinutes, []), terms, expiresAt, ct);

        internal async ValueTask<PricedStart[]?> IssueAsync(VerifiedVenueCalendarContext context,
            ServiceStartSearch search, ServicePriceTerms? terms, DateTimeOffset expiresAt, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var first = search.First;
            if (terms is null || ServiceStarts.Create(calendar, context, search) is not { } page ||
                !terms.Matches(context, first) || expiresAt <= clock.GetUtcNow())
                return null;

            var slots = await availability.ReadStartsAsync(context, page, ct);
            ct.ThrowIfCancellationRequested();
            if (slots is null || slots.Length > page.Count)
                return null;

            // One issue time for the entire response, sampled after all waits. No partial price list
            // when a tariff gap, an invalid discount or a stale service prevents pricing one game.
            var issued = clock.GetUtcNow();
            if (issued == default || issued >= expiresAt)
                return null;
            var result = new PricedStart[slots.Length];
            int index = 0;
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                if (slot is null || slot.Zone != slots[0].Zone || page.MatchNext(slot, ref index) is not { } game)
                    return null;
                var issue = QuoteSnapshot.Issue(terms.Scope, Guid.NewGuid(), terms.Version,
                    new(game.Start, game.End), issued, expiresAt, terms.Discount);
                if (issue.Snapshot is not { } price)
                    return null;
                result[i] = new(slot, new(price, terms.Version, first.Service, game));
            }

            ct.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            return now >= issued && now < expiresAt && page.StillCurrent(calendar, context)
                ? result : null;
        }
    }
}

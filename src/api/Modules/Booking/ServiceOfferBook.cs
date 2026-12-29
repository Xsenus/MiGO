using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

// What is shown for a start. The rate plan, buffers and account stay on the server.
internal readonly record struct ServiceStartView(Guid QuoteId, string Zone, DateTimeOffset Start,
    DateTimeOffset End, string Currency, long MinorUnits, DateTimeOffset ExpiresAt);

// Short-lived, process-local offers for the internal operator flow. Losing this book requires
// a new search and explicit selection, never a replacement quote or an implicit confirmation.
internal sealed class ServiceOfferBook(BookingServiceTimes calendar, IServiceStartReader starts,
    IBookingAvailability availability, TimeProvider clock)
{
    private const int MaxOffers = 4096;
    private const int MaxPerTenant = 1024;
    private const int MaxPerAccount = 384;
    private readonly record struct Key(VerifiedVenueCalendarContext Context, Guid Venue, Guid QuoteId);
    private readonly Dictionary<Key, ServicePriceOffer.PricedStart> offers = [];
    private readonly Lock gate = new();
    private readonly ServicePriceOffer.StartReader issuer = new(calendar, starts, clock);
    private readonly ServicePriceOffer.Reader verifier = new(calendar, availability, clock);

    internal async ValueTask<ServiceStartView[]?> SearchAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest first, int count, int stepMinutes, ServicePriceTerms? terms,
        DateTimeOffset expiresAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scope = context.Session.Scope;
        long? Publication() => calendar.Publication(scope.TenantId, first.Venue, first.Service.ServiceId);
        // Keep the publication even for an empty answer, where no individual offer carries it.
        if (Publication() is not long expected)
            return null;
        var page = await issuer.IssueAsync(context, first, count, stepMinutes, terms, expiresAt, ct);
        if (page is null)
            return null;
        var views = page.Select(item => new ServiceStartView(item.Offer.Price.Id, item.Slot.Zone,
            item.Slot.Start, item.Slot.End, item.Offer.Price.Currency, item.Offer.Price.MinorUnits,
            item.Offer.Price.ExpiresAt)).ToArray();
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            Expire(now);
            if (now >= expiresAt || page.Any(p => now < p.Offer.Price.IssuedAt))
                return null;
            if (!Fits(scope, page.Length))
            {
                // A superseded price cannot be selected again. Reclaim it only under
                // capacity pressure, without displacing live offers in any session.
                foreach (var (key, stored) in offers)
                    if (!Published(key, stored.Offer))
                        offers.Remove(key);
                if (!Fits(scope, page.Length))
                    return null;
            }
            var keys = views.Select(view => new Key(context, first.Venue, view.QuoteId)).ToArray();
            ct.ThrowIfCancellationRequested();
            if (keys.Distinct().Count() != keys.Length || keys.Any(offers.ContainsKey) || Publication() != expected)
                return null;
            for (int i = 0; i < keys.Length; i++)
                offers.Add(keys[i], page[i]);
        }
        return views;
    }

    internal async ValueTask<ServicePriceOffer?> CheckAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest selection, ServicePriceTerms? current, QuoteClaim claim, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = new Key(context, selection.Venue, claim.QuoteId);
        ServicePriceOffer.PricedStart? stored;
        lock (gate)
        {
            Expire(clock.GetUtcNow());
            if (!offers.TryGetValue(key, out stored))
                return null;
        }
        if (!claim.Window.Start.EqualsExact(stored.Slot.Start) || !claim.Window.End.EqualsExact(stored.Slot.End))
            return null;
        var result = await stored.CheckAsync(verifier, context, selection, current, claim, ct);
        if (result is null)
            return null;
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            ct.ThrowIfCancellationRequested();
            return now >= result.Price.IssuedAt && now < result.Price.ExpiresAt &&
                offers.TryGetValue(key, out var active) && ReferenceEquals(stored, active) &&
                Published(key, result) ? result : null;
        }
    }

    private bool Published(Key key, ServicePriceOffer offer) =>
        offer.Window.ExpectedPublication is long expected &&
        calendar.Publication(key.Context.Session.Scope.TenantId, key.Venue, offer.Service.ServiceId) == expected;

    private bool Fits(StandAccountScope scope, int count) =>
        offers.Count + count <= MaxOffers &&
        offers.Keys.Count(k => k.Context.Session.Scope.TenantId == scope.TenantId) + count <= MaxPerTenant &&
        offers.Keys.Count(k => k.Context.Session.Scope == scope) + count <= MaxPerAccount;

    private void Expire(DateTimeOffset now)
    {
        foreach (var (key, item) in offers)
            if (item.Offer.Price.ExpiresAt <= now)
                offers.Remove(key);
    }
}

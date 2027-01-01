using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

// What is shown for a start. The rate plan, buffers and account stay on the server.
internal readonly record struct ServiceStartView(Guid QuoteId, string Zone, DateTimeOffset Start,
    DateTimeOffset End, string Currency, long MinorUnits, DateTimeOffset ExpiresAt)
{
    // Games use whole elapsed minutes. Both local endpoint labels can coincide across the autumn shift.
    internal int Minutes => checked((int)((End - Start).Ticks / TimeSpan.TicksPerMinute));
}

// Short-lived, process-local offers for the internal operator flow. Losing this book requires
// a new search and explicit selection, never a replacement quote or an implicit confirmation.
internal sealed partial class ServiceOfferBook
{
    private const int MaxOffers = 4096;
    private const int MaxPerTenant = 1024;
    private const int MaxPerAccount = 384;
    // Multiple staff logins can share one D2 assignment. Keep the exact display
    // binding in this book only, under the same account and tenant limits.
    internal sealed record Display(Guid? StaffView, string Venue, string Zone, int Court);
    private readonly record struct Key(VerifiedVenueCalendarContext Context, Guid Venue, Guid QuoteId, Display? Display);
    private readonly Dictionary<Key, ServicePriceOffer.PricedStart> offers = [];
    private readonly Lock gate = new();
    private readonly BookingServiceTimes calendar;
    private readonly IBookingAvailability source;
    private readonly TimeProvider clock;
    private readonly ServicePriceOffer.StartReader issuer;
    private readonly ServicePriceOffer.Reader verifier;
    private readonly TariffSource tariffs;
    private readonly bool ownsTariffs;

    private ServiceOfferBook(BookingServiceTimes calendar, IServiceStartReader starts,
        IBookingAvailability availability, TimeProvider clock, TariffSource tariffs, bool ownsTariffs)
    {
        this.calendar = calendar;
        this.clock = clock;
        this.tariffs = tariffs;
        this.ownsTariffs = ownsTariffs;
        source = availability;
        issuer = new(calendar, starts, clock);
        verifier = new(calendar, availability, clock);
    }

    internal ServiceOfferBook(BookingServiceTimes calendar, IServiceStartReader starts,
        IBookingAvailability availability, TimeProvider clock, IReadOnlyList<TariffVersion> initialTariffs)
        : this(calendar, starts, availability, clock, new TariffSource(initialTariffs), true) { }

    internal static ServiceOfferBook? FromPublications(BookingServiceTimes calendar, IServiceStartReader starts,
        IBookingAvailability availability, TimeProvider clock, IReadOnlyList<TariffPublication> publications) =>
        TariffSource.FromPublications(publications) is { } history
            ? new(calendar, starts, availability, clock, history, true) : null;

    internal static ServiceOfferBook? FromHistory(BookingServiceTimes calendar, IServiceStartReader starts,
        IBookingAvailability availability, TimeProvider clock, IReadOnlyList<TariffPublication> heads,
        IReadOnlyList<TariffPublication> previous) =>
        TariffSource.FromHistory(heads, previous) is { } history
            ? new(calendar, starts, availability, clock, history, true) : null;

    // A book connected to an existing source is only a reader. Its operator
    // selections are private even when the publication stream is shared.
    internal static ServiceOfferBook FromSource(BookingServiceTimes calendar, IServiceStartReader starts,
        IBookingAvailability availability, TimeProvider clock, TariffSource tariffs) =>
        new(calendar, starts, availability, clock, tariffs, false);

    internal bool TryPublishTariff(TariffScope scope, long expectedRevision, TariffVersion? next) =>
        ownsTariffs && tariffs.TryPublish(scope, expectedRevision, next);

    internal bool TrySynchronize(TariffPublication publication) =>
        ownsTariffs && tariffs.TrySynchronize(publication);

    internal bool TryCatchUp(TariffPublication head, IReadOnlyList<TariffPublication> missed) =>
        ownsTariffs && tariffs.TryCatchUp(head, missed);

    private bool CurrentTariff(ServicePriceTerms? terms) =>
        terms?.Version is { } version && version.Scope == terms.Scope.Tariff && tariffs.MatchesOffer(version);

    internal ValueTask<ServiceStartView[]?> SearchAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest first, int count, int stepMinutes, ServicePriceTerms? terms,
        DateTimeOffset expiresAt, CancellationToken ct) =>
        SearchAsync(context, new(first, count, stepMinutes, []), terms, expiresAt, ct);

    internal async ValueTask<ServiceStartView[]?> SearchAsync(VerifiedVenueCalendarContext context,
        ServiceStartSearch search, ServicePriceTerms? terms, DateTimeOffset expiresAt, CancellationToken ct,
        Display? display = null)
    {
        ct.ThrowIfCancellationRequested();
        var first = search.First;
        var scope = context.Session.Scope;
        long? Publication() => calendar.Publication(scope.TenantId, first.Venue, first.Service.ServiceId);
        // Keep the publication even for an empty answer, where no individual offer carries it.
        if (Publication() is not long expected)
            return null;
        lock (gate)
            if (!CurrentTariff(terms))
                return null;
        var page = await issuer.IssueAsync(context, search, terms, expiresAt, ct);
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
            var keys = views.Select(view => new Key(context, first.Venue, view.QuoteId, display)).ToArray();
            ct.ThrowIfCancellationRequested();
            if (keys.Distinct().Count() != keys.Length || keys.Any(offers.ContainsKey) ||
                !CurrentTariff(terms) || Publication() != expected)
                return null;
            for (int i = 0; i < keys.Length; i++)
                offers.Add(keys[i], page[i]);
        }
        return views;
    }

    internal async ValueTask<ServicePriceOffer?> CheckAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest selection, ServicePriceTerms? current, QuoteClaim claim, CancellationToken ct) =>
        (await VerifyAsync(context, selection, current, claim, ct))?.Start.Offer;

    // A book may serve several pages. Reuse the search rules, including all
    // durations and publication boundaries, when checking a displayed slot.
    internal bool Includes(VerifiedVenueCalendarContext context, ServiceStartSearch search, ServiceSlot slot)
    {
        int index = 0;
        return ServiceStarts.Create(calendar, context, search)?.MatchNext(slot, ref index) is not null;
    }

    // The final sample is taken after all waits. Preparing history grants no right to confirm.
    internal ValueTask<PreparedServicePrice?> PreparePriceAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest selection, ServicePriceTerms? current, QuoteClaim claim, string key, CancellationToken ct,
        Display? display = null) =>
        PreparedServicePrice.FromSelectionAsync(this, context, selection, current, claim, key, ct, display);

    internal async ValueTask<(ServicePriceOffer.PricedStart Start, DateTimeOffset CheckedAt)?> VerifyAsync(
        VerifiedVenueCalendarContext context, BookingSelectionRequest selection,
        ServicePriceTerms? current, QuoteClaim claim, CancellationToken ct, Display? display = null)
    {
        ct.ThrowIfCancellationRequested();
        var key = new Key(context, selection.Venue, claim.QuoteId, display);
        ServicePriceOffer.PricedStart? stored;
        lock (gate)
        {
            Expire(clock.GetUtcNow());
            if (!offers.TryGetValue(key, out stored) || !CurrentTariff(current))
                return null;
        }
        if (!claim.MatchesDisplay(stored.Slot.Start, stored.Slot.End))
            return null;
        var result = await stored.CheckAsync(verifier, context, selection, current, claim, ct);
        if (result is null)
            return null;
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            ct.ThrowIfCancellationRequested();
            // A shared publication can change during the read without touching this book's dictionary.
            return now >= result.Price.IssuedAt && now < result.Price.ExpiresAt &&
                offers.TryGetValue(key, out var active) && ReferenceEquals(stored, active) &&
                Published(key, result) ? (stored, now) : null;
        }
    }

    private bool Published(Key key, ServicePriceOffer offer) =>
        offer.Window.ExpectedPublication is long expected &&
        calendar.Publication(key.Context.Session.Scope.TenantId, key.Venue, offer.Service.ServiceId) == expected &&
        tariffs.MatchesOffer(offer.Tariff);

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

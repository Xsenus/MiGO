using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

// What is shown for a start. The rate plan, buffers and account stay on the server.
internal readonly record struct ServiceStartView(Guid QuoteId, string Zone, DateTimeOffset Start,
    DateTimeOffset End, string Currency, long MinorUnits, DateTimeOffset ExpiresAt);

// Short-lived, process-local offers for the internal operator flow. Losing this book requires
// a new search and explicit selection, never a replacement quote or an implicit confirmation.
internal sealed partial class ServiceOfferBook(BookingServiceTimes calendar, IServiceStartReader starts,
    IBookingAvailability availability, TimeProvider clock, IReadOnlyList<TariffVersion> initialTariffs)
{
    private const int MaxOffers = 4096;
    private const int MaxPerTenant = 1024;
    private const int MaxPerAccount = 384;
    private readonly record struct Key(VerifiedVenueCalendarContext Context, Guid Venue, Guid QuoteId);
    private readonly Dictionary<Key, ServicePriceOffer.PricedStart> offers = [];
    private readonly Lock gate = new();
    private readonly IBookingAvailability source = availability;
    private readonly ServicePriceOffer.StartReader issuer = new(calendar, starts, clock);
    private readonly ServicePriceOffer.Reader verifier = new(calendar, availability, clock);

    // Server configuration only. A scope is provisioned at startup, never by a search.
    // The source enforces unique version IDs across history. A replica can check IDs it has seen.
    private sealed class Plan(TariffVersion? initial, long? sourceRevision = null)
    {
        // A replica may have missed earlier versions. Only the source can allocate its next revision.
        internal readonly bool Replicated = sourceRevision.HasValue;
        internal TariffVersion? Active = initial;
        internal long Revision = sourceRevision ?? 1;
        internal int Committing;
        internal readonly HashSet<Guid> Seen = initial is null ? [] : [initial.Id];
    }

    private readonly Dictionary<TariffScope, Plan> tariffs = initialTariffs.ToDictionary(v => v.Scope, v => new Plan(v));

    internal static ServiceOfferBook? FromPublications(BookingServiceTimes calendar, IServiceStartReader starts,
        IBookingAvailability availability, TimeProvider clock, IReadOnlyList<TariffPublication> publications)
    {
        var book = new ServiceOfferBook(calendar, starts, availability, clock, []);
        foreach (var publication in publications)
            if (publication is null ||
                !book.tariffs.TryAdd(publication.Scope, new Plan(publication.Active, publication.Revision)))
                return null;
        return book;
    }

    internal bool TryPublishTariff(TariffScope scope, long expectedRevision, TariffVersion? next)
    {
        lock (gate)
        {
            if (!tariffs.TryGetValue(scope, out var plan) || plan.Replicated ||
                expectedRevision != plan.Revision || plan.Revision == long.MaxValue ||
                TariffPublication.Create(scope, expectedRevision + 1, next) is not { } publication)
                return false;
            return Apply(plan, publication);
        }
    }

    // Only the trusted source supplies a publication. An instance may have missed intermediate
    // revisions, including a suspension. An older response cannot replace a newer one.
    internal bool TrySynchronize(TariffPublication publication)
    {
        lock (gate)
        {
            if (!tariffs.TryGetValue(publication.Scope, out var plan) || !plan.Replicated ||
                publication.Revision < plan.Revision)
                return false;
            if (publication.Revision == plan.Revision)
                return plan.Active is null ? publication.Active is null : plan.Active.SameDefinition(publication.Active);
            return Apply(plan, publication);
        }
    }

    private bool Apply(Plan plan, TariffPublication publication)
    {
        // Two consecutive pauses are invalid. A gap can contain a resume followed by another pause.
        if (plan.Committing != 0 ||
            (plan.Active is null && publication.Active is null && publication.Revision - plan.Revision == 1) ||
            (publication.Active is { } next && !plan.Seen.Add(next.Id)))
            return false;
        plan.Active = publication.Active;
        plan.Revision = publication.Revision;
        // All operators share this plan. No other plan in the venue loses capacity.
        foreach (var (key, stored) in offers)
            if (stored.Offer.Price.Scope.Tariff == publication.Scope)
                offers.Remove(key);
        return true;
    }

    // Called under gate. An independently loaded copy must describe the entire published plan.
    private bool CurrentTariff(ServicePriceTerms? terms) =>
        terms?.Version is { } version && tariffs.TryGetValue(terms.Scope.Tariff, out var plan) &&
        plan.Active is { } active && active.SameDefinition(version);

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
        lock (gate)
            if (!CurrentTariff(terms))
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

    // The final sample is taken after all waits. Preparing history grants no right to confirm.
    internal ValueTask<PreparedServicePrice?> PreparePriceAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest selection, ServicePriceTerms? current, QuoteClaim claim, string key, CancellationToken ct) =>
        PreparedServicePrice.FromSelectionAsync(this, context, selection, current, claim, key, ct);

    internal async ValueTask<(ServicePriceOffer.PricedStart Start, DateTimeOffset CheckedAt)?> VerifyAsync(
        VerifiedVenueCalendarContext context, BookingSelectionRequest selection,
        ServicePriceTerms? current, QuoteClaim claim, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = new Key(context, selection.Venue, claim.QuoteId);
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
            // A tariff publication removes affected entries under this same lock, even at equal totals.
            return now >= result.Price.IssuedAt && now < result.Price.ExpiresAt &&
                offers.TryGetValue(key, out var active) && ReferenceEquals(stored, active) &&
                Published(key, result) ? (stored, now) : null;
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

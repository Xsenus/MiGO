using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.Booking;

// Selected by the server for this operator and resource set. One plan covers the entire playing interval.
// A reservation pad affects eligibility only. Neither the rates nor the discount come from the claim.
internal sealed record ServicePriceTerms(QuoteScope Scope, BookingServiceVersion Service, Guid Court, Guid? Coach,
    TariffVersion Version, ApprovedQuoteDiscount? Discount = null)
{
    internal bool Matches(VerifiedVenueCalendarContext context, BookingSelectionRequest choice) =>
        Scope.Valid && Scope.SubjectId == context.Session.Scope.AccountId &&
        Scope.Tariff.TenantId == context.Session.Scope.TenantId && Scope.Tariff.VenueId == choice.Venue &&
        Version is not null && Version.Scope == Scope.Tariff &&
        Service == choice.Service && Court == choice.Court && Coach == choice.Coach;
}

// Server-side only. This object cannot be constructed from the client's claim or used as a permission to write.
internal sealed partial class ServicePriceOffer
{
    internal QuoteSnapshot Price { get; }
    internal TariffVersion Tariff { get; }
    internal BookingServiceVersion Service { get; }
    internal BookingWindow Window { get; }

    private ServicePriceOffer(QuoteSnapshot price, TariffVersion tariff, BookingServiceVersion service,
        BookingWindow window) =>
        (Price, Tariff, Service, Window) = (price, tariff, service, window);

    internal sealed class Reader(BookingServiceTimes calendar, IBookingAvailability availability, TimeProvider clock)
    {
        internal async ValueTask<ServicePriceOffer?> IssueAsync(VerifiedVenueCalendarContext context,
            BookingSelectionRequest choice, ServicePriceTerms? terms, DateTimeOffset expiresAt, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (terms is null || calendar.Current(context, choice) is not { } window ||
                !terms.Matches(context, choice) || expiresAt <= clock.GetUtcNow() ||
                !await EligibleAsync(context, window, ct))
                return null;

            // Sample after D2 and the resource waits. The absolute deadline is never extended.
            var result = QuoteSnapshot.Issue(terms.Scope, Guid.NewGuid(), terms.Version,
                new(window.Start, window.End), clock.GetUtcNow(), expiresAt, terms.Discount);
            // The service edition may have changed during the availability read, even at the same price.
            return result.Snapshot is { } price && calendar.Current(context, choice) == window
                ? new(price, terms.Version, choice.Service, window) : null;
        }

        internal async ValueTask<ServicePriceOffer?> CheckAsync(VerifiedVenueCalendarContext context,
            BookingSelectionRequest choice, ServicePriceTerms? current, ServicePriceOffer? stored,
            QuoteClaim claim, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (stored is null || current is null || calendar.Current(context, choice) is not { } window ||
                stored.Service != choice.Service || stored.Window != window || !current.Matches(context, choice) ||
                !stored.Tariff.SameDefinition(current.Version) ||
                !MatchesClaim(current, stored, claim) || !SameTerms(current, stored.Price) ||
                !await EligibleAsync(context, window, ct))
                return null;

            // A fresh read may have waited for an overlapping transaction until the exact deadline.
            return MatchesClaim(current, stored, claim) && calendar.Current(context, choice) == window
                ? stored : null;
        }

        private bool MatchesClaim(ServicePriceTerms current, ServicePriceOffer stored, QuoteClaim claim) =>
            QuoteSnapshot.CheckClaim(current.Scope, stored.Price, claim, clock.GetUtcNow()).Status ==
                QuoteCheckStatus.Accepted;

        private static bool SameTerms(ServicePriceTerms current, QuoteSnapshot original)
        {
            // Different rates can round to the same total. Also reject an edited version with a reused ID.
            if (current.Discount != original.Discount || current.Version.Id != original.BasePrice.VersionId)
                return false;
            var recalculated = TariffCalculator.Calculate(current.Scope.Tariff, current.Version, original.Window);
            return recalculated.Amount is { } price && price.Currency == original.Currency &&
                price.MinorUnits == original.BasePrice.MinorUnits &&
                price.Slices.SequenceEqual(original.BasePrice.Slices);
        }

        private async ValueTask<bool> EligibleAsync(VerifiedVenueCalendarContext context, BookingWindow window,
            CancellationToken ct)
        {
            var decision = await availability.ReadAsync(context, window, ct);
            ct.ThrowIfCancellationRequested();
            return decision == AvailabilityDecision.Eligible;
        }
    }
}

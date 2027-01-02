using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

internal enum LaterRateState { Paused, Priced, MissingRate, AmountOverflow }
internal readonly record struct LaterRate(long Revision, LaterRateState State, string? Currency, long? BaseMinorUnits);

// Internal reconciliation only. A later base price is not an offer, a new discount or an amount due.
internal sealed record ServiceTariffComparison(long BookedRevision, string Currency, long BaseMinorUnits,
    long? DiscountMinorUnits, long BookedMinorUnits, IReadOnlyList<LaterRate> Later)
{
    // The trusted server supplies the authorized plan manifest independently of the archive bytes.
    // Keep ordinary receipt recovery independent of this optional comparison.
    internal static async ValueTask<ServiceTariffComparison?> ReadAsync(ServiceConfirmationLookup lookup,
        VerifiedVenueCalendarContext context, BookingSelectionRequest original, string key, QuoteClaim accepted,
        TariffManifest? expected, ReadOnlyMemory<byte> contents, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (expected is null || expected.Scope.TenantId != context.Session.Scope.TenantId ||
            expected.Scope.VenueId != original.Venue)
            return null;
        var result = await lookup.LookupPricedAsync(context, original, key, accepted, ct);
        if (result is not { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } receipt, Price: { } price } ||
            receipt.Venue != original.Venue || expected.Scope.PlanId != price.PlanId ||
            TariffArchive.Restore(expected.Scope, expected, contents.Span) is not { } history)
            return null;

        return Compare(expected.Scope, price, history.Publications, ct);
    }

    // Capture the immutable publication list and policy before the receipt read.
    // Do not hold an editor lock over I/O or give the ordinary history route tariff access.
    internal sealed class Inspection
    {
        private readonly VerifiedVenueCalendarContext actor;
        private readonly VenueTariffEditor editor;
        private readonly TariffOperator staff;
        private readonly VenueTariffEditor.PublishedRates rates;

        private Inspection(VerifiedVenueCalendarContext actor, VenueTariffEditor editor,
            TariffOperator staff, VenueTariffEditor.PublishedRates rates) =>
            (this.actor, this.editor, this.staff, this.rates) = (actor, editor, staff, rates);

        internal static Inspection? Begin(VerifiedVenueCalendarContext context, Guid venue,
            VenueTariffEditor editor, TariffOperator staff) =>
            staff.Session == context.Session && editor.InspectPublished(staff) is { } view &&
            view.Scope.TenantId == context.Session.Scope.TenantId && view.Scope.VenueId == venue
                ? new(context, editor, staff, view) : null;

        internal ServiceTariffComparison? Finish(VerifiedVenueCalendarContext context, Guid venue,
            HistoricalServicePrice price, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (context != actor || venue != rates.Scope.VenueId || price.Zone != rates.ZoneId)
                return null;
            var comparison = Compare(rates.Scope, price, rates.Entries, ct);
            // Policy revisions increase even for a revoke followed by a re-grant.
            // The local source replaces the immutable list on every publication.
            if (comparison is null || editor.InspectPublished(staff) != rates) return null;
            ct.ThrowIfCancellationRequested();
            return comparison;
        }
    }

    private static ServiceTariffComparison? Compare(TariffScope scope, HistoricalServicePrice price,
        IReadOnlyList<TariffPublication> publications, CancellationToken ct)
    {
        if (FindBooked(scope, price, publications, ct) is not { } booked) return null;
        var later = new List<LaterRate>();
        foreach (var publication in publications)
        {
            ct.ThrowIfCancellationRequested();
            if (publication.Revision <= booked) continue;
            var active = publication.Active;
            if (active is null)
            {
                later.Add(new(publication.Revision, LaterRateState.Paused, null, null));
                continue;
            }
            var value = TariffCalculator.Calculate(scope, active, new(price.Start, price.End));
            LaterRateState? state = value.Status switch
            {
                TariffStatus.Priced => LaterRateState.Priced,
                TariffStatus.MissingRate => LaterRateState.MissingRate,
                TariffStatus.AmountOverflow => LaterRateState.AmountOverflow,
                _ => null
            };
            if (state is null) return null;
            later.Add(new(publication.Revision, state.Value, active.Currency, value.Amount?.MinorUnits));
        }
        ct.ThrowIfCancellationRequested();
        return new(booked, price.Currency, price.BaseMinorUnits, price.DiscountMinorUnits,
            price.MinorUnits, later.AsReadOnly());
    }

    // Both trusted sources supply a complete history with unique version IDs.
    // Publication on the stored price identifies the schedule, not the tariff revision.
    internal static long? FindBooked(TariffScope scope, HistoricalServicePrice price,
        IReadOnlyList<TariffPublication> publications, CancellationToken ct)
    {
        if (scope.PlanId != price.PlanId) return null;
        foreach (var publication in publications)
        {
            ct.ThrowIfCancellationRequested();
            if (publication.Scope != scope) return null;
            if (publication.Active?.Id != price.TariffVersionId) continue;
            var value = TariffCalculator.Calculate(scope, publication.Active, new(price.Start, price.End));
            return value.Amount is { } gross && gross.Currency == price.Currency &&
                gross.MinorUnits == price.BaseMinorUnits && gross.Slices.SequenceEqual(price.Slices)
                ? publication.Revision : null;
        }
        return null;
    }
}

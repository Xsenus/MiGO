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

        if (FindBooked(expected.Scope, price, history.Publications, ct) is not { } booked) return null;
        var later = new List<LaterRate>();
        foreach (var publication in history.Publications)
        {
            ct.ThrowIfCancellationRequested();
            if (publication.Revision <= booked) continue;
            var active = publication.Active;
            if (active is null)
            {
                later.Add(new(publication.Revision, LaterRateState.Paused, null, null));
                continue;
            }
            var value = TariffCalculator.Calculate(expected.Scope, active, new(price.Start, price.End));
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

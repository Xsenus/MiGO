using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

// A caller recovering an interrupted confirmation gets no entry point for a new write.
internal interface IBookingConfirmationLookup
{
    ValueTask<ConfirmationLookupResult> LookupAsync(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand original, CancellationToken cancellation);
}

internal enum ConfirmationLookupStatus { Unavailable, Indeterminate, Confirmed }

// A history read alone does not establish which of two equally priced offers was accepted.
// Only an exact match may expose the receipt and price. The offer need not still be live.
internal readonly record struct PricedConfirmationResult
{
    internal ConfirmationLookupStatus Status { get; }
    internal ConfirmBookingReceipt? Receipt { get; }
    internal HistoricalServicePrice? Price { get; }

    private PricedConfirmationResult(ConfirmationLookupStatus status, ConfirmBookingReceipt? receipt = null,
        HistoricalServicePrice? price = null) => (Status, Receipt, Price) = (status, receipt, price);

    internal static PricedConfirmationResult Match(ConfirmationLookupResult lookup, HistoricalServicePrice? price,
        QuoteClaim accepted)
    {
        if (lookup.Status == ConfirmationLookupStatus.Unavailable)
            return default;
        if (lookup is not { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } receipt } ||
            price is null || accepted.QuoteId != price.QuoteId || accepted.Currency != price.Currency ||
            accepted.MinorUnits != price.MinorUnits || !accepted.MatchesDisplay(price.Start, price.End))
            return new(ConfirmationLookupStatus.Indeterminate);
        return new(ConfirmationLookupStatus.Confirmed, receipt, price);
    }
}

internal readonly record struct ConfirmationLookupResult
{
    internal ConfirmationLookupStatus Status { get; }
    internal ConfirmBookingReceipt? Receipt { get; }

    private ConfirmationLookupResult(ConfirmationLookupStatus status, ConfirmBookingReceipt? receipt = null) =>
        (Status, Receipt) = (status, receipt);

    internal static ConfirmationLookupResult From(ObservedConfirm observed, Guid venue)
    {
        if (observed.Phase is ConfirmBookingPhase.NoAccess or ConfirmBookingPhase.FirstAccessDenied
            or ConfirmBookingPhase.PreWriteAccessDenied or ConfirmBookingPhase.PostWriteAccessDenied)
            return new(ConfirmationLookupStatus.Unavailable);

        if (observed is { Phase: ConfirmBookingPhase.Reconciled, Result.Status: ConfirmBookingStatus.Confirmed,
                          Result.Receipt: { } receipt } && venue != Guid.Empty && receipt.Venue == venue &&
            receipt.Booking != Guid.Empty && receipt.Snapshot != Guid.Empty)
            return new(ConfirmationLookupStatus.Confirmed, receipt);

        // Absence, a different intent or an inconclusive read must never trigger confirmation.
        return new(ConfirmationLookupStatus.Indeterminate);
    }
}

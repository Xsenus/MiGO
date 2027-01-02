using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

// A caller recovering an interrupted confirmation gets no entry point for a new write.
internal interface IBookingConfirmationLookup
{
    ValueTask<ConfirmationLookupResult> LookupAsync(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand original, CancellationToken cancellation);
}

// A submitted choice is enough for a read after restart, never for a new confirmation.
// Hidden resource buffers and the schedule publication cannot be supplied by the caller.
internal readonly record struct SubmittedServiceChoice(BookingSelectionRequest Selection, string Key, QuoteClaim Displayed)
{
    internal bool Valid =>
        ConfirmBookingCommand.ValidKey(Key) && Selection.Venue != Guid.Empty && Selection.Service.Valid &&
        Selection.Court != Guid.Empty && Selection.Coach != Guid.Empty && Selection.Coach != Selection.Court &&
        Selection.Minutes > 0 && Selection.Start.EqualsExact(Displayed.Window.Start) &&
        Displayed.Window.Start.UtcTicks > 0 && Displayed.Window.Start.UtcTicks % 10 == 0 &&
        Displayed.Window.End.UtcTicks < DateTime.MaxValue.Ticks &&
        Displayed.Window.End.UtcTicks - Displayed.Window.Start.UtcTicks == Selection.Minutes * TimeSpan.TicksPerMinute &&
        Displayed.QuoteId != Guid.Empty && Displayed.MinorUnits >= 0 &&
        Displayed.Currency is { Length: 3 } currency && currency.All(char.IsAsciiLetterUpper);
}

internal interface IServiceSelectionLookup
{
    ValueTask<PricedConfirmationResult> LookupSelectionAsync(VerifiedVenueCalendarContext context,
        SubmittedServiceChoice choice, CancellationToken ct);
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

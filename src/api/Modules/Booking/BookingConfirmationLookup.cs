using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// A caller recovering an interrupted confirmation gets no entry point for a new write.
internal interface IBookingConfirmationLookup
{
    ValueTask<ConfirmationLookupResult> LookupAsync(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand original, CancellationToken cancellation);
}

internal enum ConfirmationLookupStatus { Unavailable, Indeterminate, Confirmed }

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

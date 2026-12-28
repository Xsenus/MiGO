using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class BookingConfirmationLookupTests
{
    private static readonly Guid Venue = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly ConfirmBookingReceipt Ticket = new(
        Guid.Parse("40000000-0000-0000-0000-000000000001"),
        Guid.Parse("50000000-0000-0000-0000-000000000001"), Venue);

    [Fact]
    public void EmptyLookupCannotIndicateSuccess()
    {
        Assert.Equal(ConfirmationLookupStatus.Unavailable, default(ConfirmationLookupResult).Status);
        Assert.Null(default(ConfirmationLookupResult).Receipt);
        Assert.Null(ConfirmationLookupResult.From(default, Venue).Receipt);
    }

    [Fact]
    public void OnlyAnExactReconciliationReturnsAReceipt()
    {
        var result = ConfirmationLookupResult.From(
            new(new(ConfirmBookingStatus.Confirmed, Ticket), ConfirmBookingPhase.Reconciled), Venue);
        Assert.Equal(ConfirmationLookupStatus.Confirmed, result.Status);
        Assert.Equal(Ticket, result.Receipt);
    }

    [Fact]
    public void DeniedScopesNeverExposeReceiptOrStoragePhase()
    {
        foreach (var phase in new[] { ConfirmBookingPhase.NoAccess, ConfirmBookingPhase.FirstAccessDenied,
                     ConfirmBookingPhase.PostWriteAccessDenied, ConfirmBookingPhase.PreWriteAccessDenied })
        {
            var result = ConfirmationLookupResult.From(new(new(ConfirmBookingStatus.Unavailable, Ticket), phase), Venue);
            Assert.Equal(ConfirmationLookupStatus.Unavailable, result.Status);
            Assert.Null(result.Receipt);
        }
    }

    [Fact]
    public void MissingChangedAndUnavailableResultsDoNotAuthorizeAnotherWrite()
    {
        foreach (var phase in new[] { ConfirmBookingPhase.ReceiptMismatch, ConfirmBookingPhase.MissingReceipt,
                     ConfirmBookingPhase.UnknownCommit, ConfirmBookingPhase.StoreUnavailable })
        {
            var result = ConfirmationLookupResult.From(new(new(ConfirmBookingStatus.Indeterminate), phase), Venue);
            Assert.Equal(ConfirmationLookupStatus.Indeterminate, result.Status);
            Assert.Null(result.Receipt);
        }
    }

    [Fact]
    public void RejectsWrongVenueIncompleteIdentityAndNonLookupResults()
    {
        foreach (ConfirmBookingReceipt? value in new ConfirmBookingReceipt?[] { null,
                     Ticket with { Venue = Guid.Parse("20000000-0000-0000-0000-000000000002") },
                     Ticket with { Booking = Guid.Empty }, Ticket with { Snapshot = Guid.Empty } })
            AssertUncertain(new(new(ConfirmBookingStatus.Confirmed, value), ConfirmBookingPhase.Reconciled));

        foreach (var phase in new[] { ConfirmBookingPhase.Committed, ConfirmBookingPhase.Replayed,
                     ConfirmBookingPhase.StoreUnavailable, ConfirmBookingPhase.ReceiptMismatch })
            AssertUncertain(new(new(ConfirmBookingStatus.Confirmed, Ticket), phase));
        AssertUncertain(new(new(ConfirmBookingStatus.Indeterminate, Ticket), ConfirmBookingPhase.Reconciled));

        static void AssertUncertain(ObservedConfirm observed)
        {
            var result = ConfirmationLookupResult.From(observed, Venue);
            Assert.Equal(ConfirmationLookupStatus.Indeterminate, result.Status);
            Assert.Null(result.Receipt);
        }
    }
}

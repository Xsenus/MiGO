using System.Text.Json;
using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// Explicit internal D5 command. The reader and the recovery document cannot submit a booking.
internal sealed class ServiceLessonConfirmation
{
    private readonly VerifiedVenueCalendarContext actor;
    private readonly ServiceLessonRead reader;
    private readonly ServiceLessonRead.Choice choice;
    private readonly string key;
    private readonly PreparedServicePrice price;
    private int attempted;

    // Save before dispatch. Even if the commit response is lost, the original
    // displayed choice can be checked without this instance or the live book.
    internal string LookupDocument { get; }

    internal bool MatchesReview(ServiceLessonRead.Reply review) =>
        review.Venue == choice.Plan.Name && review.Zone == choice.Plan.Zone && review.Court == choice.Plan.Court &&
        review.WithCoach == choice.Request.Coach.HasValue && review.Currency == choice.Claim.Currency &&
        ServiceLessonRead.Breakdown.From(price.Source.Offer.Price).Matches(review.Calculation);

    private ServiceLessonConfirmation(VerifiedVenueCalendarContext actor, ServiceLessonRead reader,
        ServiceLessonRead.Choice choice, string key, PreparedServicePrice price, string document) =>
        (this.actor, this.reader, this.choice, this.key, this.price, LookupDocument) =
            (actor, reader, choice, key, price, document);

    internal static async ValueTask<ServiceLessonConfirmation?> PrepareAsync(ServiceLessonRead reader,
        VerifiedVenueCalendarContext actor, Guid venue, JsonElement displayed, string key, CancellationToken ct,
        Guid? staffView = null)
    {
        ct.ThrowIfCancellationRequested();
        if (staffView == Guid.Empty || !ConfirmBookingCommand.ValidKey(key) ||
            reader.Select(actor, venue, displayed) is not { } choice)
            return null;
        var submitted = new SubmittedServiceChoice(choice.Request, key, choice.Claim);
        if (ServiceChoiceDocument.Encode(submitted) is not { } document) return null;
        var price = await choice.Book.PreparePriceAsync(actor, choice.Request, choice.Plan.Terms, choice.Claim, key,
            ct, choice.Plan.ForView(staffView));
        ct.ThrowIfCancellationRequested();
        if (price is null || !reader.IsCurrent(actor, choice, price.Source.Slot)) return null;
        return new(actor, reader, choice, key, price, document);
    }

    // Only one caller can dispatch this attempt. Null does not establish that
    // the booking is absent. Any uncertainty is resolved by a separate read.
    internal async ValueTask<ObservedConfirm?> SubmitAsync(VerifiedVenueCalendarContext current, ServiceBooking booking,
        CancellationToken ct, Guid? staffView = null)
    {
        ct.ThrowIfCancellationRequested();
        if (current != actor || price.Display?.StaffView != staffView ||
            !reader.IsCurrent(current, choice, price.Source.Slot) ||
            Interlocked.Exchange(ref attempted, 1) != 0)
            return null;
        return await booking.ConfirmSelectionAsync(actor, choice.Request, key, choice.Book, price, ct);
    }
}

using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

internal sealed partial class ServiceOfferBook
{
    private bool OwnedBy(BookingServiceTimes configuration, IBookingAvailability reader) =>
        ReferenceEquals(calendar, configuration) && ReferenceEquals(source, reader);

    // Caller holds gate. The original book still owns the same selection in the same session.
    // Both the schedule and the complete tariff must still be published.
    private bool Live(VerifiedVenueCalendarContext context, PreparedServicePrice prepared)
    {
        var offer = prepared.Source.Offer;
        var now = clock.GetUtcNow();
        var key = new Key(context, offer.Window.Venue, offer.Price.Id, prepared.Display);
        return now >= prepared.CheckedAt && now < offer.Price.ExpiresAt &&
            offers.TryGetValue(key, out var stored) && ReferenceEquals(stored, prepared.Source) && Published(key, offer);
    }

    // Only the owning ServiceBooking can start a new priced write. A saved document or
    // checksum without a live selection can only be used to reconcile a previous command.
    internal sealed class PriceConfirmation : IDisposable
    {
        private readonly ServiceOfferBook book;
        private readonly PreparedServicePrice price;
        private readonly BookingServiceTimes.Confirmation edition;
        private IDisposable? committing;
        private bool disposed;

        internal VerifiedVenueCalendarContext Context { get; }
        internal ConfirmBookingCommand Command { get; }
        internal string Payload => price.Payload;

        private PriceConfirmation(ServiceOfferBook book, PreparedServicePrice price,
            BookingServiceTimes.Confirmation edition, VerifiedVenueCalendarContext context,
            ConfirmBookingCommand command) =>
            (this.book, this.price, this.edition, Context, Command) = (book, price, edition, context, command);

        internal static PriceConfirmation? Begin(ServiceOfferBook book, BookingServiceTimes calendar,
            IBookingAvailability reader, VerifiedVenueCalendarContext context, BookingSelectionRequest request,
            string key, PreparedServicePrice price)
        {
            if (!book.OwnedBy(calendar, reader) || !request.Start.EqualsExact(price.Source.Slot.Start) ||
                request.Service != price.Source.Offer.Service)
                return null;
            var command = ServiceBooking.Command(price.Source.Offer.Window, request.Service, key)
                with { PriceChecksum = price.Checksum };
            if (!command.Valid || !price.MatchesKey(key))
                return null;

            lock (book.gate)
            {
                if (!book.Live(context, price) || calendar.BeginConfirmation(context, request) is not { } edition)
                    return null;
                if (edition.Window == command.Window)
                    return new(book, price, edition, context, command);
                edition.Dispose();
                return null;
            }
        }

        internal bool Current()
        {
            lock (book.gate)
                return !disposed && committing is null && book.Live(Context, price);
        }

        // All database waits have completed. Only now defer publication of this specific plan
        // and schedule until the commit attempt returns. Neither monitor spans an await.
        internal bool Seal()
        {
            lock (book.gate)
            {
                if (disposed || committing is not null || !book.Live(Context, price) ||
                    !edition.TryPinPublication() || !book.Live(Context, price))
                    return false;
                committing = book.tariffs.TryPin(price.Source.Offer.Tariff);
                if (committing is null) return false;
                if (book.Live(Context, price)) return true;
                committing.Dispose();
                committing = null;
                return false;
            }
        }

        public void Dispose()
        {
            lock (book.gate)
            {
                if (disposed)
                    return;
                disposed = true;
                committing?.Dispose();
                edition.Dispose();
            }
        }
    }
}

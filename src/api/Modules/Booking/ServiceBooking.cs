using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Npgsql;

namespace MiGO.Api.Modules.Booking;

// End, tenant, account, preparation and clean-up always come from the server.
internal readonly record struct BookingSelectionRequest(Guid Venue, BookingServiceVersion Service,
    Guid Court, Guid? Coach, DateTimeOffset Start, int Minutes);

// This entry point always uses the persisted D5 profile. A preview grants no right to confirm.
internal sealed class ServiceBooking(BookingServiceTimes calendar, NpgsqlDataSource resolver, NpgsqlDataSource writer)
{
    private readonly PostgresBookingAvailability availability = new(resolver, writer);
    private readonly PostgresBookingConfirm confirm = new(resolver, writer);

    internal async ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (calendar.Current(context, request) is not { } window)
            return AvailabilityDecision.Unavailable;
        var result = await availability.ReadAsync(context, window, ct);
        return calendar.Current(context, request) == window ? result : AvailabilityDecision.Unavailable;
    }

    // Start identifies an absolute candidate. Display the returned venue time, never the incoming offset.
    internal async ValueTask<ServiceSlot?> ReadSlotAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, CancellationToken ct)
    {
        var slots = await ReadStartsAsync(context, request, 1, 1, ct);
        return slots?.SingleOrDefault();
    }

    // Empty means no games. Null means no complete answer (including invalid or stale input).
    internal ValueTask<ServiceSlot[]?> ReadStartsAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, int count, int stepMinutes, CancellationToken ct) =>
        ReadStartsAsync(context, new(request, count, stepMinutes, []), ct);

    internal async ValueTask<ServiceSlot[]?> ReadStartsAsync(VerifiedVenueCalendarContext context,
        ServiceStartSearch search, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ServiceStarts.Create(calendar, context, search) is not { } page)
            return null;
        var slots = await availability.ReadStartsAsync(context, page, ct);
        ct.ThrowIfCancellationRequested();
        return page.StillCurrent(calendar, context) ? slots : null;
    }

    internal ServicePriceOffer.StartReader PricedStarts(TimeProvider clock) => new(calendar, availability, clock);
    internal ServiceTariffStarts.Reader TariffStarts() => new(calendar, availability);

    internal ServiceOfferBook CreateOfferBook(TimeProvider clock, IReadOnlyList<TariffVersion> initialTariffs) =>
        new(calendar, availability, availability, clock, initialTariffs);

    internal ServiceOfferBook? LoadOfferBook(TimeProvider clock, IReadOnlyList<TariffPublication> heads,
        IReadOnlyList<TariffPublication>? previous = null) =>
        ServiceOfferBook.FromHistory(calendar, availability, availability, clock, heads, previous ?? []);

    internal ServiceOfferBook? OpenOfferBook(TimeProvider clock, TariffSource tariffs) =>
        tariffs.CanOpenBooking
            ? ServiceOfferBook.FromSource(calendar, availability, availability, clock, tariffs) : null;

    internal async ValueTask<ConfirmBookingResult> ConfirmAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, string key, CancellationToken ct) =>
        (await ConfirmObservedAsync(context, request, key, ct)).Result;

    internal async ValueTask<ObservedConfirm> ConfirmObservedAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var selection = calendar.BeginConfirmation(context, request);
        if (selection is null)
            return new(new(ConfirmBookingStatus.Unavailable), ConfirmBookingPhase.NoAccess);
        return await confirm.ConfirmObservedAsync(context, Command(selection.Window, request.Service, key), ct);
    }

    // Synthetic D5 only. Historical replay uses the original command and never re-issues a quote.
    internal async ValueTask<ObservedConfirm> ConfirmSelectionAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, string key, ServiceOfferBook book, PreparedServicePrice prepared,
        CancellationToken ct, Func<ConfirmPendingAttempt, CancellationToken, ValueTask>? pending = null)
    {
        ct.ThrowIfCancellationRequested();
        using var selection = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, availability, context,
            request, key, prepared);
        if (selection is null)
            return new(new(ConfirmBookingStatus.Unavailable), ConfirmBookingPhase.PriceChanged);
        return await confirm.ConfirmSelectionAsync(selection, ct, pending);
    }

    internal static ConfirmBookingCommand Command(BookingWindow window, BookingServiceVersion version, string key) =>
        new(window.Venue, window.Court, window.Coach, window.Start, window.End, key)
        {
            Service = version, ExpectedPublication = window.ExpectedPublication
        };
}

// Rebuild the original intent from server history. Never use a new version or a write as a fallback.
internal sealed class ServiceConfirmationLookup(BookingServiceTimes calendar, IBookingConfirmationLookup reader)
{
    // Recover a lost response using what was accepted, without a live offer or a second write.
    internal async ValueTask<PricedConfirmationResult> LookupPricedAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest original, string key, QuoteClaim accepted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (reader is not IServicePriceLookup prices || calendar.Historical(context, original) is not { } window)
            return default;
        var command = ServiceBooking.Command(window, original.Service, key);
        if (!command.Valid)
            return default;
        var result = await prices.LookupPricedAsync(context, command, accepted, ct);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    internal ValueTask<HistoricalServicePrice?> ReadStoredPriceAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest original, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return reader is IServicePriceLookup prices && calendar.Historical(context, original) is { } window
            ? prices.ReadStoredPriceAsync(context, ServiceBooking.Command(window, original.Service, key), ct)
            : ValueTask.FromResult<HistoricalServicePrice?>(null);
    }

    internal ValueTask<HistoricalServicePrice?> ReadPriceAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest original, string key, ServicePriceReference reference, string? payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return calendar.Historical(context, original) is { } window
            ? PreparedServicePrice.ReadAsync(reader, context, ServiceBooking.Command(window, original.Service, key),
                reference, payload, ct)
            : ValueTask.FromResult<HistoricalServicePrice?>(null);
    }

    internal ValueTask<ConfirmationLookupResult> LookupAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest original, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (calendar.Historical(context, original) is { } window)
        {
            var command = ServiceBooking.Command(window, original.Service, key);
            if (command.Valid)
                return reader.LookupAsync(context, command, ct);
        }

        return ValueTask.FromResult(ConfirmationLookupResult.From(new(
            new(ConfirmBookingStatus.Unavailable), ConfirmBookingPhase.NoAccess), original.Venue));
    }
}

using MiGO.Api.Modules.Access;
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

    internal ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return calendar.Current(context, request) is { } window
            ? availability.ReadAsync(context, window, ct)
            : ValueTask.FromResult(AvailabilityDecision.Unavailable);
    }

    internal async ValueTask<ConfirmBookingResult> ConfirmAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, string key, CancellationToken ct) =>
        (await ConfirmObservedAsync(context, request, key, ct)).Result;

    internal ValueTask<ObservedConfirm> ConfirmObservedAsync(VerifiedVenueCalendarContext context,
        BookingSelectionRequest request, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return calendar.Current(context, request) is { } window
            ? confirm.ConfirmObservedAsync(context, Command(window, request.Service, key), ct)
            : ValueTask.FromResult(new ObservedConfirm(new(ConfirmBookingStatus.Unavailable), ConfirmBookingPhase.NoAccess));
    }

    internal static ConfirmBookingCommand Command(BookingWindow window, BookingServiceVersion version, string key) =>
        new(window.Venue, window.Court, window.Coach, window.Start, window.End, key) { Service = version };
}

// Rebuild the original intent from server history. Never use a new version or a write as a fallback.
internal sealed class ServiceConfirmationLookup(BookingServiceTimes calendar, IBookingConfirmationLookup reader)
{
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

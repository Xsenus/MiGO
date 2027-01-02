using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// A user may know the booking from their calendar or only the original local court time.
// Neither query accepts a subject, operation key, price or schedule version.
internal readonly record struct ServiceHistoryQuery(Guid Venue, Guid? Booking, Guid? Court, DateTimeOffset? Start)
{
    internal HistoryVenue? Site { get; init; }

    // A booking ID is unique. At a given instant the same operator may have booked every
    // court. Never size a historical search from today's (possibly shorter) court list.
    internal int CandidateLimit => Booking.HasValue ? 1 : HistoryVenue.MaxCourts;

    internal bool Valid => Venue != Guid.Empty && (Booking is Guid id
        ? id != Guid.Empty && Court is null && Start is null
        : Court is Guid court && court != Guid.Empty && Start is { } time && time.UtcTicks > 0 &&
          time.UtcTicks < DateTime.MaxValue.Ticks && time.UtcTicks % 10 == 0);

    internal bool Matches(ServiceHistoryEntry entry) => entry.Booking != Guid.Empty && entry.Venue == Venue &&
        (Booking is Guid id ? entry.Booking == id :
            Court == entry.Court && Start is { } time && time.EqualsExact(entry.Start));
}

// Original booking facts only. Never represents current occupancy, a payment or permission to write.
internal sealed record ServiceHistoryEntry(Guid Venue, Guid Booking, Guid Court, Guid? Coach,
    DateTimeOffset Start, DateTimeOffset End, string Zone, string Currency, long MinorUnits);

internal sealed record ServiceReceiptPreview(ServiceHistoryEntry Receipt, ServiceTariffPreview Rates);
internal sealed record ServiceReceiptComparison(ServiceHistoryEntry Receipt, ServiceTariffComparison Rates);

internal interface IServiceBookingHistory
{
    ValueTask<ServiceHistoryEntry?> FindAsync(VerifiedVenueCalendarContext context, ServiceHistoryQuery query,
        CancellationToken cancellation);
}

// Keep the operation key and internal price data inside the database reader.
internal sealed class ServiceHistoryMatch(VerifiedVenueCalendarContext context, ServiceHistoryQuery query)
{
    private int count;
    private (ServiceHistoryEntry Entry, HistoricalServicePrice Price)? found;
    private bool incomplete;

    // A requirement includes buffers. It selects candidates only. Never accept a first or nearest match.
    internal bool Inspect(Guid booking, string key, byte[] fingerprint, string checksum, string payload)
    {
        if (incomplete || ++count > query.CandidateLimit || !query.Valid || booking == Guid.Empty ||
            PreparedServicePrice.FromHistory(context, query.Venue, booking, key, fingerprint, checksum, payload)
                is not { } candidate)
        {
            incomplete = true;
            return false;
        }
        if (!query.Matches(candidate.Entry)) return true;
        if (found is not null)
        {
            incomplete = true;
            return false;
        }
        found = candidate;
        return true;
    }

    internal ServiceHistoryEntry? Result => incomplete ? null : found?.Entry;

    // Re-check the caller even on recorder failure. Only an authorized caller can
    // learn that the check is unavailable, whether or not a receipt was found.
    internal (ServiceHistoryMatch? Match, bool Unavailable) Finish(PostgresVenueAuthority.ConfirmStamp initial,
        PostgresVenueAuthority.ConfirmStamp? current, bool recorderReady)
    {
        if (current is null || current != initial) return default;
        return recorderReady ? (this, false) : (null, true);
    }

    internal ServiceReceiptComparison? Compare(ServiceTariffComparison.Inspection inspection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return !incomplete && found is { } match &&
            inspection.Finish(context, match.Entry.Venue, match.Price, ct) is { } rates
            ? new(match.Entry, rates) : null;
    }

    internal ServiceReceiptPreview? Preview(ServiceTariffPreview.Pending pending, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return !incomplete && found is { } match &&
            pending.Finish(context, match.Entry.Venue, match.Price, ct) is { } rates
            ? new(match.Entry, rates) : null;
    }
}

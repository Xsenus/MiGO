using System.Globalization;
using System.Text.Json;
using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// A server-selected synthetic venue. Court numbers refer to this immutable stand directory only.
internal sealed class ServiceHistoryRead(IServiceHistoryAccess history, HistoryVenue site)
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.ffffffzzz";
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private static string Local(DateTimeOffset value) => value.ToString(Format, Culture);

    internal sealed record Summary(Guid Booking, int Court, bool WithCoach, string Start, string End,
        string Zone, string Currency, string MinorUnits);
    internal sealed record Reply(Summary? Receipt)
    {
        internal bool Unavailable { get; init; }
    }

    // Exactly [booking] or [courtNumber, localStart]. No optional identity or authority fields.
    private ServiceHistoryQuery? Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Array) return null;
        if (body.GetArrayLength() == 1 && body[0].ValueKind == JsonValueKind.String &&
            body[0].GetString() is string number && Guid.TryParseExact(number, "D", out var booking) &&
            number == booking.ToString("D"))
            return new(site.Venue, booking, null, null) { Site = site };
        if (body.GetArrayLength() == 2 && body[0].ValueKind == JsonValueKind.Number &&
            body[0].TryGetInt32(out int court) && court > 0 && court <= site.Courts.Length &&
            body[1].ValueKind == JsonValueKind.String && body[1].GetString() is string local &&
            DateTimeOffset.TryParseExact(local, Format, Culture, DateTimeStyles.None, out var time) &&
            local == Local(time))
            return new(site.Venue, null, site.Courts[court - 1], time) { Site = site };
        return null;
    }

    // Invalid input is distinguishable. Missing, ambiguous and inaccessible receipts are indistinguishable.
    internal async ValueTask<Reply?> FindAsync(VerifiedVenueCalendarContext actor, JsonElement body,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!site.Valid || actor.Session.Scope.TenantId != site.Tenant) return new(null);
        if (Parse(body) is not { Valid: true } query) return null;
        var (entry, unavailable) = await history.LookupAsync(actor, query, ct);
        ct.ThrowIfCancellationRequested();
        if (unavailable) return new(null) { Unavailable = true };
        if (entry is not { Currency: "XXX", MinorUnits: >= 0 } || !query.Matches(entry) ||
            entry.Zone != site.Zone || entry.End <= entry.Start || entry.Start.Ticks % 10 != 0 ||
            entry.End.Ticks % 10 != 0 || entry.Court == Guid.Empty || entry.Coach == Guid.Empty)
            return new(null);
        int index = Array.IndexOf(site.Courts, entry.Court);
        if (index < 0) return new(null);
        return new(new Summary(entry.Booking, index + 1, entry.Coach.HasValue, Local(entry.Start),
            Local(entry.End), entry.Zone, entry.Currency, entry.MinorUnits.ToString(Culture)));
    }
}

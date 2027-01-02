using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

// The reference must come independently from the trusted order. Never derive it from a client
// or recalculate it on read to "repair" a missing price. A checksum is not an access decision.
internal readonly record struct ServicePriceReference(ConfirmBookingReceipt Receipt, string Checksum);
internal sealed record HistoricalServicePrice(Guid QuoteId, Guid PlanId, Guid TariffVersionId,
    long Publication, DateTimeOffset IssuedAt, DateTimeOffset CheckedAt, DateTimeOffset ExpiresAt,
    string Zone, DateTimeOffset Start, DateTimeOffset End, string Currency, long BaseMinorUnits,
    long? DiscountMinorUnits, long MinorUnits, IReadOnlyList<HourlyRate> Slices);

// Server-only staging data. No order, reservation, payment or right to replay a live offer.
internal sealed class PreparedServicePrice
{
    internal string Payload { get; }
    internal string Checksum { get; }
    internal ServicePriceOffer.PricedStart Source { get; }
    internal DateTimeOffset CheckedAt { get; }
    // Process-local only. A receipt must remain readable after this device signs out.
    internal ServiceOfferBook.Display? Display { get; private init; }

    private PreparedServicePrice(string payload, string key, ServicePriceOffer.PricedStart source, DateTimeOffset checkedAt) =>
        (Payload, Checksum, Source, CheckedAt) = (payload, Digest(payload, key), source, checkedAt);

    internal bool MatchesKey(string key) => Digest(Payload, key) == Checksum;

    private const int MaxLength = 65536;
    private sealed record Slice(long From, long To, long PerHour);
    private sealed record Document(int Format, Guid Tenant, Guid Subject, Guid Venue, Guid Plan, Guid Tariff,
        Guid Quote, BookingServiceVersion Service, long Publication, ConfirmResource Court, ConfirmResource? Coach,
        long Start, long End, string Zone, int StartOffsetSeconds, int EndOffsetSeconds,
        long Issued, long Checked, long Expires, string Currency, long Base, long? Discount, long Total, Slice[] Rates);

    private static readonly JsonSerializerOptions Settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5
    };

    // The operation key is validated by the command and excluded from the document.
    private static string Digest(string payload, string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"service-price:v1\n{key}\n{payload}")));

    internal static async ValueTask<PreparedServicePrice?> FromSelectionAsync(ServiceOfferBook book,
        VerifiedVenueCalendarContext context, BookingSelectionRequest selection, ServicePriceTerms? current,
        QuoteClaim claim, string key, CancellationToken ct, ServiceOfferBook.Display? display = null)
    {
        if (await book.VerifyAsync(context, selection, current, claim, ct, display) is not { } verified)
            return null;
        var (selected, now) = verified;
        var (slot, offer) = (selected.Slot, selected.Offer);
        var window = offer.Window;
        if (!ServiceBooking.Command(window, offer.Service, key).Valid ||
            window.ExpectedPublication is not long publication || !ValidZone(slot.Zone))
            return null;
        var price = offer.Price;
        var scope = price.Scope.Tariff;
        var data = new Document(1, scope.TenantId, price.Scope.SubjectId, scope.VenueId, scope.PlanId,
            price.BasePrice.VersionId, price.Id, offer.Service, publication, window.Court, window.Coach,
            slot.Start.UtcTicks, slot.End.UtcTicks, slot.Zone, (int)slot.Start.Offset.TotalSeconds,
            (int)slot.End.Offset.TotalSeconds, price.IssuedAt.UtcTicks, now.UtcTicks, price.ExpiresAt.UtcTicks,
            price.Currency, price.BasePrice.MinorUnits, price.Discount?.MinorUnits, price.MinorUnits,
            price.BasePrice.Slices.Select(r =>
                new Slice(r.Window.Start.UtcTicks, r.Window.End.UtcTicks, r.MinorUnitsPerHour)).ToArray());
        var payload = JsonSerializer.Serialize(data, Settings);
        return payload.Length <= MaxLength ? new(payload, key, selected, now) { Display = display } : null;
    }

    private static bool ValidZone(string? zone) =>
        zone is { Length: > 0 and <= 255 } && zone.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '+');

    // Only the historical receipt lookup may expose the result. The current schedule publication
    // can differ from the original one, but the service edition, both resources and all pads must match.
    internal static async ValueTask<HistoricalServicePrice?> ReadAsync(IBookingConfirmationLookup reader,
        VerifiedVenueCalendarContext context, ConfirmBookingCommand original, ServicePriceReference expected,
        string? payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!original.Valid || original.Service is null || expected.Receipt.Venue != original.Venue ||
            payload is not { Length: > 0 and <= MaxLength } || Digest(payload, original.Key) != expected.Checksum)
            return null;
        var result = await reader.LookupAsync(context, original with { PriceChecksum = expected.Checksum }, ct);
        ct.ThrowIfCancellationRequested();
        if (result.Status != ConfirmationLookupStatus.Confirmed || result.Receipt != expected.Receipt)
            return null;
        return Decode(context, original, payload, Parse(payload));
    }

    // The fingerprint comes from the independently claimed D4 receipt, never from the price row.
    internal static HistoricalServicePrice? FromReceipt(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand original, byte[] fingerprint, string checksum, string payload)
    {
        if (original.PriceChecksum is { } requested && requested != checksum)
            return null;
        var priced = original with { PriceChecksum = checksum };
        if (!priced.Valid || priced.Service is null || payload.Length is 0 or > MaxLength ||
            !CryptographicOperations.FixedTimeEquals(priced.Fingerprint(), fingerprint) ||
            Digest(payload, original.Key) != checksum)
            return null;
        return Decode(context, priced, payload, Parse(payload));
    }

    // Reconstruct only the hidden buffers and publication from the stored document.
    // The D4 receipt must independently cover the command, including both resources and the exact D5 price.
    internal static HistoricalServicePrice? FromChoice(VerifiedVenueCalendarContext context,
        SubmittedServiceChoice choice, byte[] fingerprint, string checksum, string payload)
    {
        var request = choice.Selection;
        var claim = choice.Displayed;
        if (!choice.Valid || payload.Length is 0 or > MaxLength || Digest(payload, choice.Key) != checksum ||
            Parse(payload) is not { } data || data.Court.Id != request.Court || data.Coach?.Id != request.Coach ||
            data.Quote != claim.QuoteId || data.Currency != claim.Currency || data.Total != claim.MinorUnits)
            return null;

        var original = new ConfirmBookingCommand(request.Venue, data.Court, data.Coach,
            request.Start.ToUniversalTime(), claim.Window.End.ToUniversalTime(), choice.Key)
        {
            Service = request.Service, PriceChecksum = checksum, ExpectedPublication = data.Publication
        };
        if (!original.Valid || original.PaddedWindows() is null ||
            !CryptographicOperations.FixedTimeEquals(original.Fingerprint(), fingerprint) ||
            Decode(context, original, payload, data) is not { } price || !claim.MatchesDisplay(price.Start, price.End))
            return null;
        return price;
    }

    // A read with no surviving client document starts from the immutable, scoped D4 receipt.
    // Require its independent v3 fingerprint as well as the exact keyed D5 document and rate calculation.
    internal static (ServiceHistoryEntry Entry, HistoricalServicePrice Price)? FromHistory(
        VerifiedVenueCalendarContext context, Guid venue,
        Guid booking, string key, byte[] fingerprint, string checksum, string payload)
    {
        if (!PostgresVenueAuthority.ValidContext(context) || booking == Guid.Empty ||
            !ConfirmBookingCommand.ValidKey(key) || payload.Length is 0 or > MaxLength ||
            Digest(payload, key) != checksum || Parse(payload) is not { } data ||
            data.Start <= 0 || data.Start >= data.End || data.End >= DateTime.MaxValue.Ticks ||
            (data.End - data.Start) % TimeSpan.TicksPerMinute != 0)
            return null;

        var original = new ConfirmBookingCommand(venue, data.Court, data.Coach,
            new(data.Start, TimeSpan.Zero), new(data.End, TimeSpan.Zero), key)
        {
            Service = data.Service, PriceChecksum = checksum, ExpectedPublication = data.Publication
        };
        if (original.PaddedWindows() is null ||
            !CryptographicOperations.FixedTimeEquals(original.Fingerprint(), fingerprint) ||
            Decode(context, original, payload, data) is not { } price)
            return null;
        return (new(venue, booking, original.Court.Id, original.Coach?.Id,
            price.Start, price.End, price.Zone, price.Currency, price.MinorUnits), price);
    }

    private static Document? Parse(string payload)
    {
        try { return JsonSerializer.Deserialize<Document>(payload, Settings); }
        catch (JsonException) { return null; }
    }

    private static HistoricalServicePrice? Decode(VerifiedVenueCalendarContext context,
        ConfirmBookingCommand original, string payload, Document? data)
    {
        var subject = context.Session.Scope;
        if (data is not { Format: 1, Publication: > 0, Rates.Length: > 0 and <= TariffVersion.MaxRates } ||
            data.Tenant != subject.TenantId || data.Subject != subject.AccountId || data.Venue != original.Venue ||
            data.Service != original.Service || data.Court != original.Court || data.Coach != original.Coach ||
            data.Start != original.Start.UtcTicks || data.End != original.End.UtcTicks || !ValidZone(data.Zone) ||
            !Instant(data.Issued) || !Instant(data.Expires) || data.Checked < data.Issued || data.Checked >= data.Expires ||
            data.Rates.Any(r => r is null || !Instant(r.From) || !Instant(r.To)) ||
            JsonSerializer.Serialize(data, Settings) != payload ||
            ServiceSlot.Project(original.Window, data.Zone, data.StartOffsetSeconds, data.EndOffsetSeconds) is not { } slot)
            return null;

        var scope = new TariffScope(data.Tenant, data.Venue, data.Plan);
        var rates = data.Rates.Select(s => new HourlyRate(new(Utc(s.From), Utc(s.To)), s.PerHour)).ToArray();
        var tariff = TariffVersion.Create(scope, data.Tariff, data.Currency, rates);
        var quote = QuoteSnapshot.Issue(new QuoteScope(scope, data.Subject), data.Quote, tariff,
            new(original.Start, original.End), Utc(data.Issued), Utc(data.Expires),
            data.Discount is long discount ? new ApprovedQuoteDiscount(data.Currency, discount) : null);
        if (quote.Snapshot is not { } price || price.BasePrice.MinorUnits != data.Base ||
            price.MinorUnits != data.Total || !price.BasePrice.Slices.SequenceEqual(rates))
            return null;
        return new(price.Id, data.Plan, data.Tariff, data.Publication, price.IssuedAt, Utc(data.Checked),
            price.ExpiresAt, slot.Zone, slot.Start, slot.End, price.Currency, data.Base, data.Discount,
            price.MinorUnits, price.BasePrice.Slices);

        static bool Instant(long ticks) => ticks > 0 && ticks <= DateTime.MaxValue.Ticks;
        static DateTimeOffset Utc(long ticks) => new(ticks, TimeSpan.Zero);
    }
}

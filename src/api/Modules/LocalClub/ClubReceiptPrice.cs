using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.LocalClub;

// Only this projection leaves the server. Null means no coach was booked, zero means a free lesson.
internal sealed record ClubAmounts(string Currency, long Court, long? Coach, long Total);

// Persisted inside the append-only book/move receipt. Keep the existing request hash and
// the complete entry snapshot. Never consult today's tariff to fill gaps in old receipts.
internal sealed record ClubReceiptPrice(int Format, int Tenant, int Venue, Guid Entry, int Version,
    int TariffRevision, ClubAmounts Amounts)
{
    private static readonly JsonSerializerOptions Settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    internal static ClubReceiptPrice? Capture(ClubSite site, ClubCommand command, ClubEntry entry, TariffSheet? sheet)
    {
        if (command.Action is not ("book" or "move"))
            return null;
        if (sheet is not { Revision: > 0 } || entry.Court != command.Court || entry.Coach != command.Coach ||
            entry.Starts != ClubRules.SlotTime(command) || entry.Price != command.Price ||
            entry.Status != "confirmed" || entry.Customer is not ("player" or "guest"))
            throw new ClubFailure("inconsistent");
        var rates = sheet.Quote(ClubRules.Local(entry.Starts), entry.Court);
        var amounts = new ClubAmounts("RUB", rates.Court, entry.Coach ? rates.Coach : null, entry.Price);
        var saved = new ClubReceiptPrice(1, site.Tenant, site.Venue, entry.Id, entry.Version, sheet.Revision, amounts);
        if (!saved.Matches(site, command, entry.Id, entry.Version, sheet.Revision))
            throw new ClubFailure("inconsistent");
        return saved;
    }

    private bool Matches(ClubSite site, ClubCommand command, Guid id, int version, int? revision) =>
        Format == 1 && Tenant > 0 && Venue > 0 && Tenant == site.Tenant && Venue == site.Venue &&
        Entry == id && Entry != Guid.Empty && Version == version && version > 0 &&
        TariffRevision > 0 && TariffRevision == revision &&
        (command.Action == "book" && command.Id is null && version == 1 ||
         command.Action == "move" && command.Id == id && command.Version == version - 1) &&
        Amounts is { Currency: "RUB", Court: >= 1 and <= 100_000_000, Coach: null or >= 0 and <= 100_000_000 } &&
        Amounts.Coach.HasValue == command.Coach && Amounts.Total == command.Price &&
        (command.ExpectedCourtPrice is null || command.ExpectedCourtPrice == Amounts.Court) &&
        Amounts.Total == Amounts.Court + (Amounts.Coach ?? 0);

    internal static string Extension(ClubReceiptPrice? price) =>
        price is null ? "{}" : JsonSerializer.Serialize(new { pricing = price }, Settings);

    internal static ClubAmounts? Read(string? json, ClubSite site, ClubCommand command,
        Guid id, int version, int? revision, bool entryMatches)
    {
        if (json is null)
            return null; // Legacy receipt with no component amounts, or a non-pricing transition.
        if (entryMatches && json.Length <= 1024)
        {
            try
            {
                if (JsonSerializer.Deserialize<ClubReceiptPrice>(json, Settings) is { } price &&
                    price.Matches(site, command, id, version, revision))
                    return price.Amounts;
            }
            catch (JsonException) { }
        }
        throw new ClubFailure("inconsistent");
    }
}

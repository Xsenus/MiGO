using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// A tab may keep the displayed choice for a read. Identity and authority always come from D2.
internal static class ServiceChoiceDocument
{
    private sealed record Choice(int Format, string Key, Guid Venue, Guid Service, Guid Edition, Guid Court,
        Guid? Coach, string Start, string End, int Minutes, Guid Quote, string Currency, string MinorUnits);
    private sealed record Confirmation(Guid Booking, Choice Choice);
    private sealed record Verified(Confirmation Match, HistoricalServicePrice Price);

    private static readonly JsonSerializerOptions Settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 3
    };

    // Match JSON.stringify for the literal plus in positive offsets. Only validated ASCII fields are emitted.
    private static string Write<T>(T value) => JsonSerializer.Serialize(value, Settings)
        .Replace("\\u002B", "+", StringComparison.Ordinal);

    internal static string? Encode(SubmittedServiceChoice submitted)
    {
        if (!submitted.Valid)
            return null;
        var selection = submitted.Selection;
        var shown = submitted.Displayed;
        return Write(new Choice(1, submitted.Key, selection.Venue, selection.Service.ServiceId,
            selection.Service.VersionId, selection.Court, selection.Coach,
            shown.Window.Start.ToString("O", CultureInfo.InvariantCulture),
            shown.Window.End.ToString("O", CultureInfo.InvariantCulture), selection.Minutes, shown.QuoteId,
            shown.Currency!, shown.MinorUnits.ToString(CultureInfo.InvariantCulture)));
    }

    private static Choice? Parse(string? input)
    {
        if (input is not { Length: > 0 and <= 640 })
            return null;
        try { return JsonSerializer.Deserialize<Choice>(input, Settings); }
        catch (JsonException) { return null; }
    }

    // Only a positive match returns data. The echo binds the reply to the entire pending selection.
    internal static async ValueTask<string?> CheckAsync(IServiceSelectionLookup reader,
        VerifiedVenueCalendarContext context, string? document, CancellationToken ct) =>
        await FindAsync(reader, context, document, ct) is { } result ? Write(result.Match) : null;

    internal static async ValueTask<Guid?> FindBookingAsync(IServiceSelectionLookup reader,
        VerifiedVenueCalendarContext context, string? document, CancellationToken ct) =>
        (await FindAsync(reader, context, document, ct))?.Match.Booking;

    // The receipt and the checked price come from one authorized read. Do not send
    // rates through the general tab echo or the independent booking number search.
    internal static async ValueTask<ServiceLessonOrder.Receipt?> FindLessonAsync(IServiceSelectionLookup reader,
        VerifiedVenueCalendarContext actor, Guid venue, ServiceLessonOrder.Attempt attempt, CancellationToken ct)
    {
        var page = attempt.Checked;
        if (page.Options is not [var row] || Parse(attempt.Document)?.Venue != venue ||
            await FindAsync(reader, actor, attempt.Document, ct) is not { } found ||
            !MatchesDisplay(found, attempt, row)) return null;
        var calculation = ServiceLessonRead.Breakdown.From(found.Price);
        if (page.Calculation is not null && !calculation.Matches(page.Calculation)) return null;
        return new(found.Match.Booking, row, page.Venue, page.Zone, page.Court, page.WithCoach, calculation);
    }

    private static bool MatchesDisplay(Verified found, ServiceLessonOrder.Attempt attempt, ServiceLessonRead.Option row)
    {
        var choice = found.Match.Choice;
        var page = attempt.Checked;
        return choice.Key == attempt.Key && choice.Quote == row.Quote && choice.Minutes == row.Minutes &&
            choice.MinorUnits == row.MinorUnits && choice.Currency == page.Currency && found.Price.Zone == page.Zone &&
            choice.Coach.HasValue == page.WithCoach && ServiceLessonRead.Local(found.Price.Start) == row.Start &&
            ServiceLessonRead.Local(found.Price.End) == row.End;
    }

    // Cold restore compares the sealed display with both the exact D4 receipt
    // and the independent history indexes. Never return the receipt to a tab here.
    internal static async ValueTask<bool> MatchesLessonAsync(IServiceSelectionLookup reader,
        IServiceBookingHistory history, VerifiedVenueCalendarContext actor, Guid venue,
        ServiceLessonOrder.Attempt attempt, CancellationToken ct)
    {
        if (attempt.Checked is not { Options: [var shown] } page ||
            Parse(attempt.Document) is not { } choice || choice.Venue != venue ||
            choice.Key != attempt.Key || choice.Quote != shown.Quote || choice.Minutes != shown.Minutes ||
            choice.MinorUnits != shown.MinorUnits || choice.Currency != page.Currency ||
            choice.Coach.HasValue != page.WithCoach ||
            !DateTimeOffset.TryParseExact(choice.Start, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateTimeOffset.TryParseExact(choice.End, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            ServiceLessonRead.Local(start) != shown.Start || ServiceLessonRead.Local(end) != shown.End ||
            await FindAsync(reader, actor, attempt.Document, ct) is not { } confirmed ||
            confirmed.Match.Booking == Guid.Empty || !MatchesDisplay(confirmed, attempt, shown)) return false;

        var expected = new ServiceHistoryEntry(venue, confirmed.Match.Booking, choice.Court, choice.Coach, start, end,
            page.Zone, choice.Currency, long.Parse(choice.MinorUnits, CultureInfo.InvariantCulture));
        // DateTimeOffset record equality alone ignores a change of UTC offset.
        bool Exact(ServiceHistoryEntry? item) => item is not null && item == expected &&
            start.EqualsExact(item.Start) && end.EqualsExact(item.End);
        return Exact(await history.FindAsync(actor, new(venue, null, choice.Court, start), ct)) &&
            Exact(await history.FindAsync(actor, new(venue, confirmed.Match.Booking, null, null), ct));
    }

    private static async ValueTask<Verified?> FindAsync(IServiceSelectionLookup reader,
        VerifiedVenueCalendarContext context, string? document, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Parse(document) is not { Format: 1 } data ||
            !DateTimeOffset.TryParseExact(data.Start, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !DateTimeOffset.TryParseExact(data.End, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            !long.TryParse(data.MinorUnits, NumberStyles.None, CultureInfo.InvariantCulture, out var amount))
            return null;

        var submitted = new SubmittedServiceChoice(
            new(data.Venue, new(data.Service, data.Edition), data.Court, data.Coach, start, data.Minutes),
            data.Key, new(data.Quote, new(start, end), data.Currency, amount));
        if (Encode(submitted) != document)
            return null;

        var result = await reader.LookupSelectionAsync(context, submitted, ct);
        ct.ThrowIfCancellationRequested();
        if (result is not { Status: ConfirmationLookupStatus.Confirmed, Receipt: { } receipt, Price: { } price } ||
            receipt.Venue != data.Venue || price.QuoteId != data.Quote || price.MinorUnits != amount ||
            price.Currency != data.Currency || !submitted.Displayed.MatchesDisplay(price.Start, price.End))
            return null;
        return new(new Confirmation(receipt.Booking, data), price);
    }
}

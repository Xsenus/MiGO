using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;

namespace MiGO.Api.Modules.Booking;

// A server-configured lesson on the private D5 stand. No writer, reservation key or publication API.
internal sealed class ServiceLessonRead(ServiceOfferBook offers, TimeProvider clock,
    Func<VerifiedVenueCalendarContext, ServiceLessonRead.Plan?> resolve)
{
    internal sealed record Plan(string Name, string Zone, int Court, ServiceStartSearch Search, ServicePriceTerms Terms)
    {
        internal ServiceOfferBook.Display ForView(Guid? staffView) => new(staffView, Name, Zone, Court);
    }
    internal sealed record Option(Guid Quote, string Start, string End, int Minutes, string MinorUnits);
    internal sealed record RatePart(string DurationTicks, string HourlyRate);
    internal sealed record Breakdown(string BasePrice, string Discount, RatePart[] Parts)
    {
        // Only the slices actually charged, in elapsed time even across a clock
        // change. The quote rounds the sum once, never an individual slice.
        internal static Breakdown From(QuoteSnapshot quote) =>
            From(quote.BasePrice.MinorUnits, quote.Discount?.MinorUnits, quote.BasePrice.Slices);

        internal static Breakdown From(HistoricalServicePrice price) =>
            From(price.BaseMinorUnits, price.DiscountMinorUnits, price.Slices);

        private static Breakdown From(long amount, long? discount, IEnumerable<HourlyRate> slices) =>
            new(amount.ToString(Culture), (discount ?? 0).ToString(Culture),
                slices.Select(s => new RatePart(
                    (s.Window.End - s.Window.Start).Ticks.ToString(Culture),
                    s.MinorUnitsPerHour.ToString(Culture))).ToArray());

        internal bool Matches(Breakdown? other) => other is not null && BasePrice == other.BasePrice &&
            Discount == other.Discount && Parts.SequenceEqual(other.Parts);
    }

    internal sealed record Reply(string Venue, string Zone, int Court, bool WithCoach, string Currency, Option[] Options)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Breakdown? Calculation { get; init; }
    }
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.ffffffzzz";
    internal static string Local(DateTimeOffset value) => value.ToString(Format, Culture);

    // Empty array for the page or exactly the five values displayed for one choice.
    internal static Option? Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Array) throw new JsonException();
        if (body.GetArrayLength() == 0) return null;
        if (body.GetArrayLength() != 5 || body[0].ValueKind != JsonValueKind.String ||
            !body[0].TryGetGuid(out var id) || id == Guid.Empty || body[0].GetString() != id.ToString("D") ||
            !ReadTime(body[1], out var start) || !ReadTime(body[2], out var end) ||
            body[3].ValueKind != JsonValueKind.Number || !body[3].TryGetInt32(out int minutes) || minutes < 1 ||
            (end - start).Ticks != minutes * TimeSpan.TicksPerMinute ||
            body[4].ValueKind != JsonValueKind.String ||
            !long.TryParse(body[4].GetString(), NumberStyles.None, Culture, out long cost) ||
            cost.ToString(Culture) != body[4].GetString()) throw new JsonException();
        return new(id, Local(start), Local(end), minutes, cost.ToString(Culture));

        static bool ReadTime(JsonElement element, out DateTimeOffset value)
        {
            value = default;
            return element.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParseExact(element.GetString(), Format, Culture, DateTimeStyles.None, out value)
                && Local(value) == element.GetString();
        }
    }

    private Plan? Current(VerifiedVenueCalendarContext actor, Guid venue)
    {
        var plan = resolve(actor);
        if (plan is null || plan.Search.First.Venue != venue || !plan.Terms.Matches(actor, plan.Search.First) ||
            plan.Terms.Version.Currency != "XXX" || plan.Court is < 1 or > 64 ||
            string.IsNullOrWhiteSpace(plan.Name) || plan.Name.Length > 80) return null;
        return plan;
    }

    internal sealed record Choice(Plan Plan, BookingSelectionRequest Request, QuoteClaim Claim, ServiceOfferBook Book);

    private Choice Select(Plan plan, Option selection)
    {
        var start = DateTimeOffset.ParseExact(selection.Start, Format, Culture);
        var end = DateTimeOffset.ParseExact(selection.End, Format, Culture);
        var chosen = plan.Search.First with { Start = start, Minutes = selection.Minutes };
        var claim = new QuoteClaim(selection.Quote, new(start, end), "XXX", long.Parse(selection.MinorUnits, Culture));
        return new(plan, chosen, claim, offers);
    }

    internal Choice? Select(VerifiedVenueCalendarContext actor, Guid venue, JsonElement body) =>
        Parse(body) is { } option && Current(actor, venue) is { } plan ? Select(plan, option) : null;

    internal bool IsCurrent(VerifiedVenueCalendarContext actor, Choice choice, ServiceSlot slot) =>
        slot.Zone == choice.Plan.Zone && Current(actor, choice.Request.Venue) is { } active &&
        active.Name == choice.Plan.Name && active.Court == choice.Plan.Court &&
        active.Zone == choice.Plan.Zone && active.Terms.Version.SameDefinition(choice.Plan.Terms.Version) &&
        active.Terms with { Version = choice.Plan.Terms.Version } == choice.Plan.Terms &&
        offers.Includes(actor, active.Search, slot);

    internal async ValueTask<Reply?> ReadAsync(VerifiedVenueCalendarContext actor, Guid venue,
        JsonElement body, CancellationToken ct, Guid? staffView = null)
    {
        ct.ThrowIfCancellationRequested();
        var selection = Parse(body);
        if (staffView == Guid.Empty || Current(actor, venue) is not { } plan) return null;
        var display = plan.ForView(staffView);
        Reply Display(Option[] list) => new(plan.Name, plan.Zone, plan.Court,
            plan.Search.First.Coach.HasValue, "XXX", list);

        if (selection is null)
        {
            var rows = await offers.SearchAsync(actor, plan.Search, plan.Terms, clock.GetUtcNow().AddMinutes(5), ct, display);
            if (rows is null || rows.Any(row => row.Zone != plan.Zone || row.Currency != "XXX")) return null;
            return Display(rows.Select(row => new Option(row.QuoteId, Local(row.Start), Local(row.End),
                row.Minutes, row.MinorUnits.ToString(Culture))).ToArray());
        }

        var choice = Select(plan, selection);
        var verified = await offers.VerifyAsync(actor, choice.Request, plan.Terms, choice.Claim, ct, display);
        if (verified is not { } check || !IsCurrent(actor, choice, check.Start.Slot)) return null;
        return Display([selection]) with { Calculation = Breakdown.From(check.Start.Offer.Price) };
    }
}

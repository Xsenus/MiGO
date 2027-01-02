using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;

namespace MiGO.Api.Modules.Booking;

// Readers observe a complete immutable history, including old editions needed to reconstruct a receipt.
// It is not a request DTO. No tenant, offset, duration or pad is inferred from machine settings.
internal sealed partial class BookingServiceTimes
{
    private readonly record struct Scope(Guid Tenant, Guid Venue, Guid Service);
    private sealed record Pads(int BeforeSeconds, int AfterSeconds)
    {
        internal bool Valid => ConfirmResource.ValidBuffers(BeforeSeconds, AfterSeconds);
        internal ConfirmResource For(Guid id) => new(id, BeforeSeconds, AfterSeconds);
    }
    private sealed record MinuteRange(int Min, int Max, int Step)
    {
        internal bool Valid => Min > 0 && Max >= Min && Step > 0 && (Max - Min) % Step == 0;
        internal bool Allows(int value) => value >= Min && value <= Max && (value - Min) % Step == 0;
    }
    private sealed record Rule(Guid Tenant, Guid Venue, Guid Service, Guid Version, long ScheduleRevision, string From,
        int[]? Minutes, MinuteRange? Range, Pads Court, Pads? Coach)
    {
        internal bool Valid => Tenant != Guid.Empty && Venue != Guid.Empty && Service != Guid.Empty &&
            Version != Guid.Empty && ScheduleRevision > 0 && Court is { Valid: true } &&
            Coach is not { Valid: false } && (Minutes is null
                ? Range is { Valid: true }
                : Range is null && Minutes.Length is > 0 and <= 256 && Minutes.All(m => m > 0) &&
                    Minutes.Distinct().Count() == Minutes.Length);
        internal bool Allows(int minutes) => Minutes?.Contains(minutes) ?? Range?.Allows(minutes) == true;
    }

    private sealed record Edition(DateTimeOffset EffectiveFrom, Rule Rule);

    private static readonly JsonSerializerOptions Settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 5
    };
    private volatile Dictionary<Scope, Edition[]> history;

    private BookingServiceTimes(Dictionary<Scope, Edition[]> history) => this.history = history;

    internal static BookingServiceTimes? Parse(string? json)
    {
        if (json is not { Length: > 0 and <= 1_048_576 })
            return null;
        Rule?[]? rules;
        try { rules = JsonSerializer.Deserialize<Rule?[]>(json, Settings); }
        catch (JsonException) { return null; }
        if (rules is not { Length: > 0 and <= 4096 })
            return null;

        var byService = new Dictionary<Scope, List<Edition>>();
        var publications = new Dictionary<(Guid Tenant, Guid Venue), long>();
        var versions = new HashSet<(Scope, Guid)>();
        var beginnings = new HashSet<(Scope, DateTimeOffset)>();
        foreach (var rule in rules)
        {
            if (rule is not { Valid: true } ||
                !DateTimeOffset.TryParseExact(rule.From, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:sszzz"],
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var start) || start == default)
                return null;
            var venue = (rule.Tenant, rule.Venue);
            if (!publications.TryAdd(venue, rule.ScheduleRevision) && publications[venue] != rule.ScheduleRevision)
                return null;
            if (rule.Minutes is { } choices)
                Array.Sort(choices); // The private parsed list is a set. Keep a canonical order across reloads.
            var scope = new Scope(rule.Tenant, rule.Venue, rule.Service);
            if (!versions.Add((scope, rule.Version)) || !beginnings.Add((scope, start)))
                return null;
            if (!byService.TryGetValue(scope, out var editions))
                byService.Add(scope, editions = []);
            editions.Add(new(start, rule));
        }
        return new(byService.ToDictionary(k => k.Key, k => k.Value.OrderByDescending(e => e.EffectiveFrom).ToArray()));
    }

    // Parse enforces one publication per venue and TryReload never rolls it back.
    // Read the immutable index without scanning editions or holding a lock across I/O.
    internal long? Publication(Guid tenant, Guid venue, Guid service) =>
        history.TryGetValue(new(tenant, venue, service), out var editions)
            ? editions[0].Rule.ScheduleRevision : null;

    internal BookingWindow? Current(VerifiedVenueCalendarContext context, BookingSelectionRequest request) =>
        Resolve(context, request, historical: false);

    // Used only by read-only reconciliation. The original command must match the persisted fingerprint.
    internal BookingWindow? Historical(VerifiedVenueCalendarContext context, BookingSelectionRequest request) =>
        Resolve(context, request, historical: true);

    private BookingWindow? Resolve(VerifiedVenueCalendarContext context, BookingSelectionRequest request, bool historical)
    {
        if (!PostgresVenueAuthority.ValidContext(context) || !request.Service.Valid || request.Minutes <= 0 ||
            !history.TryGetValue(new(context.Session.Scope.TenantId, request.Venue, request.Service.ServiceId),
                out var editions))
            return null;

        // A changed edition cannot cause a new booking to fall back to a previously allowed duration.
        var edition = editions.FirstOrDefault(e => e.EffectiveFrom <= request.Start &&
            (!historical || e.Rule.Version == request.Service.VersionId));
        if (edition?.Rule is not { } rule || rule.Version != request.Service.VersionId ||
            !rule.Allows(request.Minutes) || (rule.Coach is null) != (request.Coach is null))
            return null;

        var court = rule.Court.For(request.Court);
        var coach = request.Coach is { } id ? rule.Coach!.For(id) : (ConfirmResource?)null;
        long from = request.Start.UtcTicks;
        long span = request.Minutes * TimeSpan.TicksPerMinute;
        long before = Math.Max(court.Before, coach?.Before ?? 0) * TimeSpan.TicksPerSecond;
        long after = Math.Max(court.After, coach?.After ?? 0) * TimeSpan.TicksPerSecond;
        if (from <= before || from >= DateTime.MaxValue.Ticks - span - after)
            return null;

        var window = new BookingWindow(request.Venue, court, coach, request.Start.ToUniversalTime(),
            new DateTimeOffset(from + span, TimeSpan.Zero)) { ExpectedPublication = rule.ScheduleRevision };
        return window.Valid ? window : null;
    }
}

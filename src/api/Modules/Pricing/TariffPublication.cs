using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.Pricing;

// A server publication describes one plan, never the price of an individual booking.
// A suspended plan has a revision but no active version. A missing publication is not a suspension.
internal sealed class TariffPublication
{
    internal TariffScope Scope { get; }
    internal long Revision { get; }
    internal TariffVersion? Active { get; }

    private TariffPublication(TariffScope scope, long revision, TariffVersion? active) =>
        (Scope, Revision, Active) = (scope, revision, active);

    internal static TariffPublication? Create(TariffScope scope, long revision, TariffVersion? active) =>
        scope.Valid && revision > 0 && (active is null ? revision > 1 : active.Scope == scope)
            ? new(scope, revision, active) : null;

    private sealed record Rate(long Start, long End, long PerHour);
    private sealed record Plan(int Format, Guid Tenant, Guid Venue, Guid PlanId, long Revision,
        Guid? Version, string? Currency, Rate[] Rates);

    private static readonly JsonSerializerOptions Settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    internal string Encode()
    {
        var rates = Active?.Rates.Select(r =>
            new Rate(r.Window.Start.UtcTicks, r.Window.End.UtcTicks, r.MinorUnitsPerHour)).ToArray() ?? [];
        return JsonSerializer.Serialize(new Plan(1, Scope.TenantId, Scope.VenueId, Scope.PlanId, Revision,
            Active?.Id, Active?.Currency, rates), Settings);
    }

    // The independently selected key, revision and version must all match the document.
    internal static TariffPublication? Decode(TariffScope scope, long revision, Guid? version, string? payload)
    {
        if (!scope.Valid || revision < 1 || payload is not { Length: > 0 and <= 65536 })
            return null;
        Plan? plan;
        try { plan = JsonSerializer.Deserialize<Plan>(payload, Settings); }
        catch (JsonException) { return null; }
        if (plan is not { Format: 1, Rates.Length: <= TariffVersion.MaxRates } ||
            plan.Tenant != scope.TenantId || plan.Venue != scope.VenueId || plan.PlanId != scope.PlanId ||
            plan.Revision != revision || plan.Version != version)
            return null;

        TariffVersion? active = null;
        if (version is Guid id)
        {
            if (plan.Rates.Any(r => r is null || r.Start < 0 || r.End > DateTime.MaxValue.Ticks || r.End <= r.Start))
                return null;
            var rates = plan.Rates.Select(r => new HourlyRate(
                new(new(r.Start, TimeSpan.Zero), new(r.End, TimeSpan.Zero)), r.PerHour)).ToArray();
            active = TariffVersion.Create(scope, id, plan.Currency, rates);
            if (active is null)
                return null;
        }
        var result = Create(scope, revision, active);
        // Reject out-of-order rates, extra data on a suspension and alternate encodings.
        return result?.Encode() == payload ? result : null;
    }
}

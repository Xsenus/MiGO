using System.Globalization;
using System.Text.Json.Serialization;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;

namespace MiGO.Api.Modules.LocalClub;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ClubRequest(string Actor, ClubCommand? Command, ClubCommand? Lookup, Guid? Run,
    bool RequireClient = false, bool RequirePublic = false)
{
    internal CalendarMode Mode => new(RequireClient, RequirePublic);
}

// Narrow the server's admission, never pick a profile or alter the command fingerprint.
internal readonly record struct CalendarMode(bool RequireClient, bool RequirePublic)
{
    internal bool ValidFor(string actor) => !(RequireClient && RequirePublic) &&
        (!(RequireClient || RequirePublic) || actor is "player" or "guest");

    internal void Check(string actor, BookingSelection? client)
    {
        if (!ValidFor(actor)) throw new ClubFailure("invalid");
        if (RequireClient && client is not { Valid: true } || RequirePublic && client is not null)
            throw new ClubFailure("denied");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ClubCommand(Guid Key, string Action, Guid? Id, int? Version, string? Date, string? Start,
    int? Court, bool? Coach, long? Price, string? Customer, Guid? Invitation = null, string? Provider = null, int? CoachId = null)
{
    // Older commands have no split. Omitting the null field preserves their serialized fingerprint.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedCourtPrice { get; init; }

    internal bool ValidFor(string actor)
    {
        if (Key == Guid.Empty || actor == "coach" || Provider != null && Action != "pay") return false;
        if (ExpectedCourtPrice is { } courtPrice &&
            (Action is not ("book" or "move") || Coach != true || courtPrice is < 1 or > 100_000_000 ||
             Price is null || Price < courtPrice || Price - courtPrice > 100_000_000)) return false;
        if (CoachId is not null && (Coach != true || CoachId<=0 || Invitation is not null)) return false;
        if (Invitation is { } token && (token == Guid.Empty || Action != "book" || actor is not ("player" or "guest")))
            return false;
        bool existing = Id.HasValue && Id.Value != Guid.Empty && Version is > 0;
        bool fresh = Id is null && Version is null;
        bool slot = Court is >= 1 and <= 3 && Date is { Length: 10 } && Start is { Length: 5 };
        bool quote = Coach.HasValue && Price is >= 0;
        bool simple = Court is null && Date is null && Start is null && Coach is null && Price is null && Customer is null;
        return Action switch
        {
            "book" => fresh && slot && quote && (actor == "admin"
                ? Customer is "player" or "guest" : Customer is null),
            "move" => existing && slot && quote && Customer is null,
            "repair" => actor == "admin" && fresh && slot && Coach is null && Price is null && Customer is null,
            "cancel" => existing && simple,
            "attend" => actor == "admin" && existing && simple,
            "pay" => actor != "admin" && existing && simple,
            _ => false
        };
    }
}

internal sealed record ClubEntry(Guid Id, long Number, string Customer, DateTimeOffset Starts, int Court,
    bool Coach, long Price, string Status, string Payment, int Version, int? CoachId = null)
{
    internal bool CanChange(DateTimeOffset now) => Customer != "openplay" && Starts > now && Status is "confirmed" or "maintenance";
    internal bool CanAttend(DateTimeOffset now) => Customer != "openplay" && Status == "confirmed" && now >= Starts && now < Starts.AddHours(1);
    internal bool FullRefund(DateTimeOffset now) => Starts - now >= TimeSpan.FromDays(1);
    internal static string Reference(long number) => FormattableString.Invariant($"MG-{number:0000}");
    internal object Show(string actor, DateTimeOffset now, string? provider = null)
    {
        var local = ClubRules.Local(Starts);
        return new
        {
            Id, number = Reference(Number), date = ClubRules.Date(local), start = ClubRules.Time(local), Court, Coach, CoachId,
            game = Customer == "openplay",
            repair = Customer == "admin",
            player = Customer switch { "player" => "Саша", "guest" => "Женя", "openplay" => "Open Play", _ => "Ремонт" },
            price = actor == "coach" ? 0 : Price, Status, Version,
            provider = actor == "coach" ? null : provider,
            payment = actor == "coach" ? "unpaid" : Payment,
            canChange = actor != "coach" && CanChange(now),
            canAttend = actor == "admin" && CanAttend(now), fullRefund = FullRefund(now)
        };
    }
}

internal sealed class ClubFailure(string code) : Exception
{
    internal string Code { get; } = code;
}

internal static class ClubRules
{
    internal const string Zone = "Asia/Novosibirsk";
    private static readonly TimeZoneInfo Venue = TimeZoneInfo.FindSystemTimeZoneById(Zone);
    internal static DateTimeOffset Local(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Venue);
    internal static string Date(DateTimeOffset local) => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal static string Time(DateTimeOffset local) => local.ToString("HH:mm", CultureInfo.InvariantCulture);
    internal static DateTimeOffset Midnight(DateTimeOffset now)
    {
        var date = Local(now).Date;
        return new(date, Venue.GetUtcOffset(date));
    }

    // Fallback for slots without an override, money in kopecks. The API computes both quotes and writes.
    private static readonly TariffScope Scope = new(new Guid("00000000-0000-0000-0000-000000000001"),
        new Guid("00000000-0000-0000-0000-000000000002"), new Guid("00000000-0000-0000-0000-000000000003"));
    internal const long Coaching = 80000;
    internal static long Price(DateTimeOffset local)
    {
        var day = Midnight(local);
        var rates = TariffVersion.Create(Scope, Scope.PlanId, "RUB",
            [new(new(day.AddHours(9), day.AddHours(17)), 120000),
             new(new(day.AddHours(17), day.AddHours(21)), 180000)]);
        return TariffCalculator.Calculate(Scope, rates, new ScheduleWindow(local, local.AddHours(1)))
            .Amount?.MinorUnits ?? throw new ClubFailure("invalid");
    }

    internal static DateTimeOffset SlotTime(ClubCommand cmd) => SlotTime(cmd.Date, cmd.Start);

    internal static DateTimeOffset SlotTime(string? date, string? start)
    {
        if (!DateTime.TryParseExact($"{date} {start}", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time) || time.Minute != 0)
            throw new ClubFailure("invalid");
        return SlotTime(DateOnly.FromDateTime(time),time.Hour);
    }

    internal static DateTimeOffset SlotTime(DateOnly day, int hour)
    {
        if (hour is < 9 or >= 21) throw new ClubFailure("invalid");
        var time = day.ToDateTime(new TimeOnly(hour,0));
        if (Venue.IsInvalidTime(time) || Venue.IsAmbiguousTime(time))
            throw new ClubFailure("invalid");
        return new DateTimeOffset(time, Venue.GetUtcOffset(time));
    }

    internal static ClubEntry Apply(ClubCommand cmd, string actor, ClubEntry? old, DateTimeOffset now, TariffSheet? sheet=null)
    {
        if (cmd.Id.HasValue)
        {
            if (old is null || actor != "admin" && actor != old.Customer) throw new ClubFailure("denied");
            if (old.Version != cmd.Version || old.Id != cmd.Id) throw new ClubFailure("stale");
            var next = old with { Version = old.Version + 1 };
            if (cmd.Action == "attend" && old.CanAttend(now))
                return next with { Status = "attended" };
            if (!old.CanChange(now)) throw new ClubFailure("stale");
            if (cmd.Action == "cancel")
                return next with { Status = "cancelled", Payment = old.Payment != "paid"
                    ? old.Payment : old.FullRefund(now) ? "requested" : "review" };
            if (old.Status != "confirmed") throw new ClubFailure("invalid");
            if (cmd.Action == "pay" && old.Payment == "unpaid") return next with { Payment = "paid" };
            if (cmd.Action != "move") throw new ClubFailure("invalid");
        }

        var starts = SlotTime(cmd);
        if (starts <= now || starts >= Midnight(now).AddDays(7)) throw new ClubFailure("stale");

        bool repair = cmd.Action == "repair";
        long price = 0;
        if (!repair)
        {
            var rates = sheet?.Quote(Local(starts), cmd.Court!.Value) ?? (Court: Price(starts), Coach: Coaching);
            price = rates.Court + (cmd.Coach == true ? rates.Coach : 0);
            if (cmd.Price != price || old?.Payment == "paid" && price != old.Price ||
                cmd.ExpectedCourtPrice is { } expected && expected != rates.Court)
                throw new ClubFailure("stale");
        }
        return new(old?.Id ?? Guid.NewGuid(), old?.Number ?? 0, old?.Customer ?? cmd.Customer ?? actor,
            starts.ToUniversalTime(), cmd.Court!.Value, cmd.Coach ?? false, price, repair ? "maintenance" : "confirmed",
            old?.Payment ?? "unpaid", (old?.Version ?? 0) + 1, cmd.CoachId);
    }
}

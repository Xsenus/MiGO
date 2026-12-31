using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.LocalClub;

// Inclusive local dates, ISO weekdays (Monday = 1), half-open hours in the club time zone.
// Court 0 covers all courts. Both amounts are in kopecks per one-hour calendar slot.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RateBand(DateOnly From, DateOnly Through, int[] Days, int Start, int End,
    [property: JsonRequired] int Court, long Price, [property: JsonRequired] long Coach)
{
    internal void Validate(DateOnly earliest, DateOnly last)
    {
        if (From < earliest || Through < From || Through > last || Start < 9 || End > 21 || End <= Start ||
            Court is < 0 or > 3 || Price is < 1 or > 100_000_000 || Coach is < 0 or > 100_000_000 ||
            Days is not { Length: >= 1 and <= 7 } || Days.Any(d => d is < 1 or > 7) ||
            Days.Distinct().Count() != Days.Length || !HasDay(From,Through,Days))
            throw new ClubFailure("invalid");
    }

    private static int Weekday(DateOnly date) => ((int)date.DayOfWeek+6)%7+1;

    private static bool HasDay(DateOnly first, DateOnly last, int[] days)
    {
        // At most a week, even for an annual rule. Shared dates alone do not imply a collision.
        int span = last.DayNumber-first.DayNumber;
        for (int i=0; i<=span && i<7; i++)
            if (days.Contains(Weekday(first.AddDays(i)))) return true;
        return false;
    }

    internal bool AppliesBetween(DateOnly first, DateOnly last) =>
        HasDay(From>first ? From : first, Through<last ? Through : last, Days);

    internal bool Overlaps(RateBand other) =>
        (Court==0 || other.Court==0 || Court==other.Court) && Start<other.End && other.Start<End &&
        HasDay(From>other.From ? From : other.From, Through<other.Through ? Through : other.Through,
            Days.Intersect(other.Days).ToArray());

    internal bool Matches(DateOnly date, int hour, int court) =>
        (Court==0 || Court==court) && date>=From && date<=Through && hour>=Start && hour<End &&
        Days.Contains(Weekday(date));
}

internal sealed record ClubRate(Guid Id, RateBand Band);
internal sealed record TariffBaseline(long Day,long Evening,int EveningFrom,long Coach);
internal sealed record TariffSheet(int Revision, ClubRate[] Rules)
{
    internal TariffBaseline? HistoricalBase { get; init; }

    internal (long Court,long Coach) Quote(DateTimeOffset local, int court)
    {
        var date = DateOnly.FromDateTime(local.Date);
        var match = Rules.SingleOrDefault(r => r.Band.Matches(date,local.Hour,court));
        if (match is not null) return (match.Band.Price,match.Band.Coach);
        return HistoricalBase is { } saved
            ? (local.Hour < saved.EveningFrom ? saved.Day : saved.Evening,saved.Coach)
            : (ClubRules.Price(local),ClubRules.Coaching);
    }

    internal long Total(DateTimeOffset local, int court, bool coach)
    {
        var rates = Quote(local,court);
        return rates.Court + (coach ? rates.Coach : 0);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TariffPolicy([property: JsonRequired] bool AdminEdit,[property: JsonRequired] bool SameDay);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TariffRequest(string Actor, string Action, Guid? Run, int? Revision, Guid? Key,
    TariffPolicy? Policy, RateBand? Band, Guid? Id)
{
    // Keep the serialized bytes of existing request fingerprints unchanged.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public RateBand[]? Bands { get; init; }
}

internal sealed record TariffPlan(TariffSheet Sheet, TariffPolicy Policy)
{
    internal bool CanEdit(string actor) => actor=="owner" || actor=="admin" && Policy.AdminEdit;

    internal TariffPlan Change(TariffRequest cmd, DateOnly today)
    {
        if (!CanEdit(cmd.Actor) || cmd.Action=="policy" && cmd.Actor!="owner") throw new ClubFailure("denied");
        if (cmd.Revision!=Sheet.Revision) throw new ClubFailure("stale");
        if (cmd.Bands is not null && (cmd.Action!="add" || cmd.Band is not null))
            throw new ClubFailure("invalid");
        var first = Policy.SameDay ? today : today.AddDays(1);
        var rules = Sheet.Rules.Where(r=>r.Band.AppliesBetween(today,r.Band.Through)).ToList();
        var policy = Policy;
        switch (cmd)
        {
            case { Action:"policy", Policy: not null, Band:null, Id:null }:
                policy = cmd.Policy;
                break;
            case { Action:"add", Policy:null, Id:null }:
                // There are twelve hourly slots in the club day. Append in request order
                // to a private copy so a later conflict discards the entire proposal.
                RateBand[] additions = cmd.Band is { } one ? [one] :
                    cmd.Bands is { Length: >=2 and <=12 } group ? group : throw new ClubFailure("invalid");
                foreach (var band in additions)
                {
                    if (band is null) throw new ClubFailure("invalid");
                    band.Validate(first,today.AddDays(365));
                    var scope = additions[0];
                    if (band.From!=scope.From || band.Through!=scope.Through || band.Court!=scope.Court ||
                        !band.Days.SequenceEqual(scope.Days)) throw new ClubFailure("invalid");
                    if (rules.Any(r=>r.Band.Overlaps(band))) throw new ClubFailure("overlap");
                    if (rules.Count>=32) throw new ClubFailure("limit");
                    rules.Add(new(Guid.NewGuid(),band with { Days = [.. band.Days] }));
                }
                break;
            case { Action:"reprice", Id: not null, Policy:null, Band: not null }:
                var existing = rules.SingleOrDefault(r=>r.Id==cmd.Id);
                if (existing is null) throw new ClubFailure("stale");
                var original = existing.Band;
                var replacement = cmd.Band;
                replacement.Validate(first,today.AddDays(365));
                if (replacement.From<original.From || replacement.Through!=original.Through ||
                    replacement.Start!=original.Start || replacement.End!=original.End ||
                    replacement.Court!=original.Court || !replacement.Days.SequenceEqual(original.Days) ||
                    replacement.Price==original.Price && replacement.Coach==original.Coach)
                    throw new ClubFailure("invalid");
                // The old interval and the new price appear in a single published revision.
                rules.Remove(existing);
                var until = replacement.From.AddDays(-1);
                if (original.AppliesBetween(today,until))
                {
                    if (rules.Count>=31) throw new ClubFailure("limit");
                    rules.Add(new(Guid.NewGuid(),original with { Through=until }));
                }
                rules.Add(existing with { Band=replacement });
                break;
            case { Action:"stop", Id: not null, Policy:null, Band:null }:
                var rule = rules.SingleOrDefault(r=>r.Id==cmd.Id);
                if (rule is null || rule.Band.Through<first) throw new ClubFailure("stale");
                rules.Remove(rule);
                if (first>today && rule.Band.Matches(today,rule.Band.Start,rule.Band.Court))
                    rules.Add(rule with { Band=rule.Band with { From=today, Through=today } });
                break;
            default: throw new ClubFailure("invalid");
        }
        return new(new(Sheet.Revision+1,rules.ToArray()),policy);
    }
}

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
            Days.Distinct().Count() != Days.Length || FirstDay(From,Through,Days) is null)
            throw new ClubFailure("invalid");
    }

    private static int Weekday(DateOnly date) => ((int)date.DayOfWeek+6)%7+1;

    private static DateOnly? FirstDay(DateOnly first, DateOnly last, int[] days)
    {
        // At most a week, even for an annual rule. Shared dates alone do not imply a collision.
        int span = last.DayNumber-first.DayNumber;
        for (int i=0; i<=span && i<7; i++)
        {
            var day = first.AddDays(i);
            if (days.Contains(Weekday(day))) return day;
        }
        return null;
    }

    internal bool AppliesBetween(DateOnly first, DateOnly last) =>
        FirstDay(From>first ? From : first, Through<last ? Through : last, Days) is not null;

    internal DateOnly FirstApplicableDate() => FirstOnOrAfter(From);

    internal DateOnly FirstOnOrAfter(DateOnly date) =>
        FirstDay(date>From ? date : From,Through,Days) ?? throw new ClubFailure("invalid");

    internal bool Overlaps(RateBand other) => FirstOverlap(other) is not null;

    internal DateOnly? FirstOverlap(RateBand other)
    {
        if ((Court!=0 && other.Court!=0 && Court!=other.Court) || Start>=other.End || other.Start>=End)
            return null;
        return FirstDay(From>other.From ? From : other.From, Through<other.Through ? Through : other.Through,
            Days.Intersect(other.Days).ToArray());
    }

    internal bool Matches(DateOnly date, int hour, int court) =>
        (Court==0 || Court==court) && date>=From && date<=Through && hour>=Start && hour<End &&
        Days.Contains(Weekday(date));
}

internal sealed record ClubRate(Guid Id, RateBand Band);
internal sealed record RateConflict(int Row, DateOnly Date, int Court, int Start, int End, int RuleStart, int RuleEnd);
internal sealed record HourPrice(long Court, long Coach)
{
    public long Total => Court + Coach;
}
internal sealed record HourComparison(int Row, int Start, int End, HourPrice Current, HourPrice Proposed);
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

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? HistoryThrough { get; init; }

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? Compare { get; init; }

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public RateBand? Original { get; init; }

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? StopFrom { get; init; }

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? Lookup { get; init; }

    // Match a journal entry, never re-create an old edit from browser storage.
    internal Guid ReceiptKey()
    {
        if (this is not { Action:"lookup", Actor:"owner" or "admin", Lookup:"policy" or "add" or "reprice" or "stop",
                Revision: >0 and <int.MaxValue, Key:Guid key, Run:Guid run, Policy:null, Id:null, Band:null,
                Bands:null, Compare:null, HistoryThrough:null, Original:null, StopFrom:null } ||
            key==Guid.Empty || run==Guid.Empty || Actor=="admin" && Lookup=="policy")
            throw new ClubFailure("invalid");
        return key;
    }

    // Revision pins the visible plan. HistoryThrough selects an inclusive upper
    // bound inside that plan's immutable log. Revision 1 is the initial seed.
    internal int HistoryEnd(int current)
    {
        if (this is not { Action:"history", Revision: >1, HistoryThrough: >=2,
            Key:null, Id:null, Policy:null, Band:null, Bands:null, Compare:null, Original:null, StopFrom:null } || HistoryThrough>Revision)
            throw new ClubFailure("invalid");
        if (Revision!=current) throw new ClubFailure("stale");
        return HistoryThrough.Value;
    }
}

internal sealed record TariffPlan(TariffSheet Sheet, TariffPolicy Policy)
{
    internal bool CanEdit(string actor) => actor=="owner" || actor=="admin" && Policy.AdminEdit;

    private List<ClubRate> ActiveRules(DateOnly today) =>
        Sheet.Rules.Where(r=>r.Band.AppliesBetween(today,r.Band.Through)).ToList();

    internal RateConflict? Preview(TariffRequest cmd, DateOnly today) => Preview(cmd,today,out _);

    internal RateConflict? Preview(TariffRequest cmd, DateOnly today, out HourComparison[]? prices)
    {
        prices = null;
        if (!CanEdit(cmd.Actor)) throw new ClubFailure("denied");
        if (cmd is not { Action:"preview", Key:null, Policy:null, Id:null, Revision: >0, HistoryThrough:null, Original:null, StopFrom:null })
            throw new ClubFailure("invalid");
        RateBand[] additions = cmd switch {
            { Band: { } one, Bands:null } => [one],
            { Band:null, Bands:{ Length: >=2 and <=12 } group } => group,
            _ => throw new ClubFailure("invalid")
        };
        if (cmd.Revision!=Sheet.Revision) throw new ClubFailure("stale");
        var conflict = CheckAdditions(ActiveRules(today),additions,today);
        if (conflict is null && cmd.Compare is true) prices = CompareHours(additions);
        return conflict;
    }

    // A validated addition overlaps no special rate on ANY selected day or court.
    // Stopping is the reverse comparison against the shortened sheet.
    // D2 base rates depend only on the local hour. Quote one applicable date, at
    // most twelve hours in total, and keep the original input order and boundaries.
    private HourComparison[] CompareHours(RateBand[] additions, TariffSheet? afterStop=null)
    {
        var rows = new List<HourComparison>();
        var date = additions[0].FirstApplicableDate();
        for (int i=0; i<additions.Length; i++)
        {
            var band = additions[i];
            var special = new HourPrice(band.Price,band.Coach);
            for (int h=band.Start; h<band.End; h++)
            {
                var quote = (afterStop ?? Sheet).Quote(ClubRules.SlotTime(date,h),band.Court==0 ? 1 : band.Court);
                var other = new HourPrice(quote.Court,quote.Coach);
                var (before,after) = afterStop is null ? (other,special) : (special,other);
                if (rows.Count>0 && rows[^1].Row==i+1 && rows[^1].Current==before && rows[^1].Proposed==after)
                    rows[^1] = rows[^1] with { End=h+1 };
                else rows.Add(new(i+1,h,h+1,before,after));
            }
        }
        return rows.ToArray();
    }

    // Both paths check the current sheet. A preview never allocates rule IDs or reserves a revision.
    private RateConflict? CheckAdditions(List<ClubRate> rules, RateBand[] additions, DateOnly today)
    {
        var first = Policy.SameDay ? today : today.AddDays(1);
        var scope = additions[0];
        for (int i=0; i<additions.Length; i++)
        {
            var band = additions[i] ?? throw new ClubFailure("invalid");
            band.Validate(first,today.AddDays(365));
            if (band.From!=scope.From || band.Through!=scope.Through || band.Court!=scope.Court ||
                !band.Days.SequenceEqual(scope.Days)) throw new ClubFailure("invalid");
            if (additions.Take(i).Any(band.Overlaps)) throw new ClubFailure("overlap");
        }
        for (int i=0; i<additions.Length; i++)
        {
            var band = additions[i];
            var hit = rules.Select(r=>r.Band)
                .Select(rule=>(rule,date:band.FirstOverlap(rule))).Where(x=>x.date.HasValue)
                .OrderBy(x=>x.date).ThenBy(x=>Math.Max(band.Start,x.rule.Start)).ThenBy(x=>x.rule.Court)
                .FirstOrDefault();
            if (hit.date is DateOnly date)
                return new(i+1,date,hit.rule.Court,Math.Max(band.Start,hit.rule.Start),
                    Math.Min(band.End,hit.rule.End),hit.rule.Start,hit.rule.End);
        }
        if (rules.Count+additions.Length>32) throw new ClubFailure("limit");
        return null;
    }

    internal (RateBand? Retained, RateConflict? Conflict) PreviewReplacement(TariffRequest cmd, DateOnly today)
    {
        if (!CanEdit(cmd.Actor)) throw new ClubFailure("denied");
        if (cmd is not { Action:"preview", Key:null, Revision: >0 }) throw new ClubFailure("invalid");
        if (cmd.Revision!=Sheet.Revision) throw new ClubFailure("stale");
        return CheckReplacement(cmd,today,ActiveRules(today));
    }

    // Work on a private copy. Exclude only the exact rule being superseded.
    // Its surviving prefix cannot intersect the new band, but counts towards the limit.
    private (RateBand? Retained, RateConflict? Conflict) CheckReplacement(
        TariffRequest cmd, DateOnly today, List<ClubRate> rules)
    {
        if (cmd is not { Id:Guid id, Original:{ } expected, Band:{ } next, Bands:null, StopFrom:null,
                Policy:null, Compare:null, HistoryThrough:null }) throw new ClubFailure("invalid");
        var old = TakeOriginal(rules,id,expected);
        var conflict = CheckAdditions(rules,[next],today);
        if (next.From<old.From || !old.AppliesBetween(next.From,old.Through) ||
            (next with { From=old.From, Days=old.Days })==old && next.Days.Order().SequenceEqual(old.Days.Order()))
            throw new ClubFailure("invalid");
        var until = next.From.AddDays(-1);
        RateBand? retained = old.AppliesBetween(today,until) ? old with { Through=until } : null;
        if (retained is not null && rules.Count>=31) throw new ClubFailure("limit");
        return (retained,conflict);
    }

    private static RateBand TakeOriginal(List<ClubRate> rules, Guid id, RateBand expected)
    {
        var existing = rules.SingleOrDefault(r=>r.Id==id) ?? throw new ClubFailure("stale");
        var old = existing.Band;
        if (expected.Days is null || !expected.Days.SequenceEqual(old.Days) ||
            (expected with { Days=old.Days })!=old) throw new ClubFailure("stale");
        rules.Remove(existing);
        return old;
    }

    // Both operations shorten the same private copy. No new rule, ID or override is needed.
    private (DateOnly Effective, RateBand? Retained) ScheduleStop(TariffRequest cmd, DateOnly today, List<ClubRate> rules)
    {
        if (cmd is not { Id:Guid id, Original:{ } expected, StopFrom:DateOnly from,
                Band:null, Bands:null, Policy:null, Compare:null, HistoryThrough:null })
            throw new ClubFailure("invalid");
        var old = TakeOriginal(rules,id,expected);
        if (from<old.From || from<(Policy.SameDay ? today : today.AddDays(1))) throw new ClubFailure("invalid");
        var effective = old.FirstOnOrAfter(from);
        var until = from.AddDays(-1);
        if (!old.AppliesBetween(today,until)) return (effective,null);
        var kept = old with { Through=until };
        rules.Add(new(id,kept));
        return (effective,kept);
    }

    internal (DateOnly Effective, RateBand? Retained, HourComparison[] Prices) PreviewStop(TariffRequest cmd, DateOnly today)
    {
        if (!CanEdit(cmd.Actor)) throw new ClubFailure("denied");
        if (cmd is not { Action:"preview", Key:null, Revision: >0 }) throw new ClubFailure("invalid");
        if (cmd.Revision!=Sheet.Revision) throw new ClubFailure("stale");
        var rules = ActiveRules(today);
        var (effective,kept) = ScheduleStop(cmd,today,rules);
        var removed = cmd.Original! with { From=effective };
        return (effective,kept,CompareHours([removed],Sheet with { Rules=rules.ToArray() }));
    }

    internal TariffPlan Change(TariffRequest cmd, DateOnly today)
    {
        if (!CanEdit(cmd.Actor) || cmd.Action=="policy" && cmd.Actor!="owner") throw new ClubFailure("denied");
        if (cmd.Lookup is not null || cmd.Compare.HasValue || cmd.HistoryThrough.HasValue ||
            (cmd.StopFrom.HasValue ? cmd.Action!="stop" : cmd.Original is not null && cmd.Action!="reprice"))
            throw new ClubFailure("invalid");
        if (cmd.Revision!=Sheet.Revision) throw new ClubFailure("stale");
        if (cmd.Bands is not null && (cmd.Action!="add" || cmd.Band is not null))
            throw new ClubFailure("invalid");
        var first = Policy.SameDay ? today : today.AddDays(1);
        var rules = ActiveRules(today);
        var policy = Policy;
        switch (cmd)
        {
            case { Action:"policy", Policy: not null, Band:null, Id:null }:
                policy = cmd.Policy;
                break;
            case { Action:"add", Policy:null, Id:null }:
                RateBand[] additions = cmd.Band is { } one ? [one] :
                    cmd.Bands is { Length: >=2 and <=12 } group ? group : throw new ClubFailure("invalid");
                if (CheckAdditions(rules,additions,today) is not null) throw new ClubFailure("overlap");
                foreach (var band in additions)
                    rules.Add(new(Guid.NewGuid(),band with { Days = [.. band.Days] }));
                break;
            case { Action:"reprice", Id:Guid id, Original:not null, Band:{ } next }:
                var (retained,conflict) = CheckReplacement(cmd,today,rules);
                if (conflict is not null) throw new ClubFailure("overlap");
                if (retained is not null) rules.Add(new(Guid.NewGuid(),retained));
                rules.Add(new(id,next with { Days=[..next.Days] }));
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
            case { Action:"stop", StopFrom:not null }:
                ScheduleStop(cmd,today,rules);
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

using System.Text.Json.Serialization;

namespace MiGO.Api.Modules.LocalClub;

// RUB minor units. A percentage is supplied in hundredths of one percent.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CoachRate(string Kind, int Value)
{
    internal void Validate()
    {
        if (Value <= 0 || Kind switch
        {
            "fixed" => Value > 100_000_000,
            "percent" => Value > 10_000,
            _ => true
        }) throw new ClubFailure("invalid");
    }

    internal long Amount(long fee)
    {
        Validate();
        if (fee is < 0 or > 100_000_000) throw new ClubFailure("invalid");
        return Kind == "fixed" ? Value : (fee * Value + 5_000) / 10_000;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CoachTerms(CoachRate Lesson, string Trigger = "paid_attended",
    CoachRate? Cancellation = null, CoachRate? NoShow = null)
{
    internal void Validate()
    {
        if (Lesson is null || Trigger is not ("paid_attended" or "attended" or "paid"))
            throw new ClubFailure("invalid");
        Lesson.Validate();
        Cancellation?.Validate();
        NoShow?.Validate();
    }
}

// A null policy ends an override from this day. It does not erase the previous version.
internal sealed record CoachPolicy(ClubSite Site, int Revision, int? CoachId, DateOnly From, CoachTerms? Terms)
{
    internal static CoachPolicy? At(IEnumerable<CoachPolicy> history, ClubSite site, int coachId, DateOnly day)
    {
        var applicable = history.Where(p => p.Site == site && p.From <= day)
            .OrderByDescending(p => p.From).ThenByDescending(p => p.Revision).ToArray();
        var personal = applicable.FirstOrDefault(p => p.CoachId == coachId);
        return personal?.Terms is not null ? personal : applicable.FirstOrDefault(p => p.CoachId is null);
    }
}

internal sealed record CoachEstimate(int? RuleRevision, long Fee, string Reason, long? Amount);

internal static class CoachCompensation
{
    internal static CoachEstimate Estimate(ClubSite site, ClubEntry entry, int tariffRevision, TariffSheet historical,
        IEnumerable<CoachPolicy> policies, DateTimeOffset now, bool noShow = false)
    {
        if (!entry.Coach || entry.CoachId is not > 0 || entry.Customer is not ("player" or "guest") ||
            entry.Status is not ("confirmed" or "attended" or "cancelled") ||
            noShow && (entry.Status != "confirmed" || now < entry.Starts.AddHours(1)))
            throw new ClubFailure("invalid");

        // Require the last book/move revision even when two editions have the same total.
        if (tariffRevision <= 0 || historical.Revision != tariffRevision || historical.HistoricalBase is null)
            throw new ClubFailure("inconsistent");
        var local = ClubRules.Local(entry.Starts);
        var (court, fee) = historical.Quote(local, entry.Court);
        if (entry.Price != court + fee) throw new ClubFailure("inconsistent");
        var rule = CoachPolicy.At(policies, site, entry.CoachId.Value, DateOnly.FromDateTime(local.Date));
        return Calculate(entry,rule,fee,noShow);
    }

    // Reproduce sequence 1 only. Later corrections deliberately replace the
    // amount and a newer personal policy must never reprice the original.
    internal static void VerifyOriginal(ClubSite site, ClubEntry entry, CoachPolicy saved, long fee,
        DateTimeOffset recordedAt, string outcome, long amount)
    {
        var day = DateOnly.FromDateTime(ClubRules.Local(entry.Starts).Date);
        if (entry.CoachId is not int coach || saved.Site != site || saved.From > day ||
            saved.CoachId is int personal && personal != coach ||
            entry.Status=="confirmed" && recordedAt < entry.Starts.AddHours(1) ||
            outcome=="no_show" && entry.Status!="confirmed")
            throw new ClubFailure("inconsistent");
        CoachEstimate expected;
        try { expected = Calculate(entry,saved,fee,outcome=="no_show"); }
        catch (ClubFailure e) when (e.Code=="invalid") { throw new ClubFailure("inconsistent"); }
        if (expected.Reason != outcome || expected.Amount != amount)
            throw new ClubFailure("inconsistent");
    }

    private static CoachEstimate Calculate(ClubEntry entry, CoachPolicy? rule, long fee, bool noShow)
    {
        if (rule?.Terms is not { } terms) return new(rule?.Revision, fee, "unconfigured", null);
        terms.Validate();

        CoachEstimate Apply(string reason, CoachRate? rate) => new(rule.Revision, fee, reason, rate?.Amount(fee));
        if (entry.Status == "cancelled") return Apply("cancelled", terms.Cancellation);
        if (noShow) return Apply("no_show", terms.NoShow);
        if (terms.Trigger != "attended" && entry.Payment != "paid") return Apply("awaiting_payment", null);
        if (terms.Trigger != "paid" && entry.Status != "attended") return Apply("awaiting_attendance", null);
        return Apply("lesson", terms.Lesson);
    }
}

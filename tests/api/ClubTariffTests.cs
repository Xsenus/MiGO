using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ClubTariffTests
{
    private static readonly DateOnly Monday = new(2027,1,4);
    private static readonly RateBand Work = new(Monday,Monday.AddDays(6),[1,2,3,4,5],9,17,1,123456,20000);
    private static readonly TariffPlan Initial = new(new(1,[]),new(false,false));

    [Theory]
    [InlineData("owner","policy")]
    [InlineData("admin","add")]
    [InlineData("owner","reprice")]
    [InlineData("admin","stop")]
    public void ReadReceiptAcceptsOnlyAnEditorAndReference(string actor,string action)
    {
        var key=Guid.NewGuid();
        var check=new TariffRequest(actor,"lookup",Guid.NewGuid(),1,key,null,null,null) { Lookup=action };
        Assert.Equal(key,check.ReceiptKey());
        foreach (var bad in new[] { check with { Key=null },check with { Key=Guid.Empty },check with { Actor="player" },
            check with { Run=Guid.Empty },check with { Revision=0 },check with { Revision=int.MaxValue },
            check with { Lookup="read" },check with { Lookup="policy",Actor="admin" },check with { Band=Work },
            check with { Original=Work },check with { StopFrom=Monday },check with { Policy=new(true,true) },
            check with { Compare=false },check with { HistoryThrough=1 },check with { Id=key },check with { Bands=[] } })
            Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>bad.ReceiptKey()).Code);
    }

    [Fact]
    public void LookupNeverBecomesAPublicationOrChangesOldFingerprintBytes()
    {
        var edit = new TariffRequest("owner","add",Guid.NewGuid(),1,Guid.NewGuid(),null,Work,null);
        var json = JsonSerializer.Serialize(edit);
        Assert.DoesNotContain("Lookup",json);
        var mixed = JsonSerializer.Deserialize<TariffRequest>(json[..^1]+",\"Lookup\":\"add\"}")!;
        Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Initial.Change(mixed,Monday.AddDays(-1))).Code);
    }

    [Fact]
    public void HistoryRequiresAPinnedRevisionAndNeverAcceptsAMutation()
    {
        var page = new TariffRequest("admin","history",Guid.NewGuid(),15,null,null,null,null) { HistoryThrough=3 };
        Assert.Equal(3,page.HistoryEnd(15));
        Assert.Equal(2,(page with { HistoryThrough=2 }).HistoryEnd(15));
        Assert.Equal(15,(page with { HistoryThrough=15 }).HistoryEnd(15));
        Assert.Equal("stale",Assert.Throws<ClubFailure>(()=>page.HistoryEnd(16)).Code);
        foreach (var invalid in new[] { page with { HistoryThrough=null }, page with { HistoryThrough=1 },
            page with { HistoryThrough=16 }, page with { Revision=null }, page with { Action="read" },
            page with { Key=Guid.NewGuid() }, page with { Id=Guid.NewGuid() }, page with { Band=Work },
            page with { Bands=[Work] }, page with { Policy=new(false,false) } })
            Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>invalid.HistoryEnd(15)).Code);
    }

    [Fact]
    public void SeparateAddsCannotPublishTwoRatesFromOneRevision()
    {
        var day = new TariffRequest("owner","add",null,1,Guid.NewGuid(),null,Work,null);
        Assert.Equal(JsonSerializer.Serialize(new { day.Actor,day.Action,day.Run,day.Revision,day.Key,
            day.Policy,day.Band,day.Id }),JsonSerializer.Serialize(day));
        var evening = day with { Key=Guid.NewGuid(), Band=Work with { Start=17,End=21,Price=228000,Coach=0 } };
        var saved = Initial.Change(day,Monday.AddDays(-1));
        Assert.Equal("stale",Assert.Throws<ClubFailure>(()=>saved.Change(evening,Monday.AddDays(-1))).Code);
        var slot = new DateTimeOffset(2027,1,4,16,0,0,TimeSpan.FromHours(7));
        Assert.Equal(123456,saved.Sheet.Total(slot,1,false));
        Assert.Equal(180000,saved.Sheet.Total(slot.AddHours(1),1,false));
    }

    private static readonly RateBand Evening = Work with { Start=17,End=21,Price=228000,Coach=0 };

    private static readonly DateOnly Sunday = Monday.AddDays(-1);
    private static readonly TariffPlan Schedule = Initial.Change(
        new("owner","add",null,1,Guid.NewGuid(),null,Work,null),Sunday);
    private static readonly TariffRequest Move = new("owner","preview",null,2,null,null,
        Work with { From=Monday.AddDays(2),Through=Monday.AddDays(10),Days=[3,4],Court=2,Start=15,End=18 },
        Schedule.Sheet.Rules.Single().Id) { Original=Work with { Days=[..Work.Days] } };

    [Fact]
    public void ReplacementPreservesOnlyTheLivePrefixAndPublishesOneRevision()
    {
        var (prefix,hit) = Schedule.PreviewReplacement(Move,Sunday);
        Assert.Null(hit);
        Assert.Equivalent(Work with { Through=Monday.AddDays(1) },prefix,strict:true);
        var before = ClubRules.SlotTime(Monday.AddDays(1),15);
        var after = before.AddDays(1);
        var cmd = Move with { Action="reprice",Key=Guid.NewGuid(),Band=Move.Band! with { Days=[3,4] } };
        var saved = Schedule.Change(cmd,Sunday);
        cmd.Band!.Days[0]=6;
        Assert.Equal(3,saved.Sheet.Revision);
        Assert.Equal(prefix,saved.Sheet.Rules[0].Band);
        Assert.NotEqual(Move.Id,saved.Sheet.Rules[0].Id);
        Assert.Equal(Move.Id,saved.Sheet.Rules[1].Id);
        Assert.Equal(123456,saved.Sheet.Total(before,1,false));
        Assert.Equal(120000,saved.Sheet.Total(after,1,false));
        Assert.Equal(143456,saved.Sheet.Total(after,2,true));
        Assert.Equal(123456,saved.Sheet.Total(after.AddDays(7),2,false));
        Assert.Equal(123456,Schedule.Sheet.Total(after,1,false));
        Assert.Single(Schedule.Sheet.Rules);
        Assert.Null(Schedule.PreviewReplacement(Move with { Band=Move.Band! with { From=Monday } },Sunday).Retained);
    }

    [Fact]
    public void ReplacementRequiresAnExactCurrentRuleAndRealChanges()
    {
        void Reject(TariffRequest cmd,string code="invalid")
        {
            Assert.Equal(code,Assert.Throws<ClubFailure>(()=>Schedule.PreviewReplacement(cmd,Sunday)).Code);
            Assert.Equal(code,Assert.Throws<ClubFailure>(()=>Schedule.Change(
                cmd with { Action="reprice",Key=Guid.NewGuid() },Sunday)).Code);
        }
        Reject(Move with { Actor="admin" },"denied");
        Reject(Move with { Revision=1 },"stale");
        Reject(Move with { Id=Guid.NewGuid() },"stale");
        Reject(Move with { Original=Work with { Coach=0 } },"stale");
        Reject(Move with { Original=Work with { Days=[1,2] } },"stale");
        Reject(Move with { Compare=false });
        Reject(Move with { Id=null });
        Reject(Move with { Policy=Initial.Policy });
        Reject(Move with { Bands=[Work,Evening] });
        Reject(Move with { HistoryThrough=2 });
        Reject(Move with { Band=Work with { Days=[5,4,3,2,1],From=Monday.AddDays(1) } });
        Reject(Move with { Band=Work with { Days=[6],From=Monday.AddDays(5) } });
        Reject(Move with { Band=Work with { Start=17 } });
        Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Schedule.PreviewReplacement(Move,Move.Band!.From)).Code);
        Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Schedule.PreviewReplacement(
            Move with { Key=Guid.NewGuid() },Sunday)).Code);
        Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Schedule.Change(
            Move with { Action="stop",Band=null },Sunday)).Code);
    }

    [Fact]
    public void ReplacementExcludesOnlyItselfAndChecksTheRetainedRuleAgainstCapacity()
    {
        var plan = Schedule.Change(new("owner","add",null,2,Guid.NewGuid(),null,Evening,null),Sunday);
        var draft = Move with { Revision=3, Band=Move.Band! with { Court=0 } };
        Assert.Equal(new RateConflict(1,Monday.AddDays(2),1,17,18,17,21),
            plan.PreviewReplacement(draft,Sunday).Conflict);
        Assert.Equal("overlap",Assert.Throws<ClubFailure>(()=>plan.Change(
            draft with { Action="reprice",Key=Guid.NewGuid() },Sunday)).Code);
        Assert.Null(plan.PreviewReplacement(draft with { Band=draft.Band! with { End=17 } },Sunday).Conflict);
        var others = Enumerable.Range(20,31).Select(i=>new ClubRate(Guid.NewGuid(),
            Work with { From=Monday.AddDays(i),Through=Monday.AddDays(i),Days=[1,2,3,4,5,6,7] }));
        var full = Schedule with { Sheet=new(2,[..Schedule.Sheet.Rules,..others]) };
        Assert.Equal("limit",Assert.Throws<ClubFailure>(()=>full.PreviewReplacement(Move,Sunday)).Code);
        Assert.Equal("limit",Assert.Throws<ClubFailure>(()=>full.Change(Move with { Action="reprice" },Sunday)).Code);
        var noPrefix = Move with { Action="reprice",Band=Move.Band! with { From=Monday } };
        Assert.Equal(32,full.Change(noPrefix,Sunday).Sheet.Rules.Length);
    }
    private static readonly TariffRequest Group = new("owner","add",null,1,Guid.NewGuid(),null,null,null)
        { Bands=[Work,Evening] };

    private static readonly RateBand Afternoon = Work with { Court=2,Start=16,End=18 };
    private static readonly RateBand Late = Afternoon with { Start=18,End=19 };
    private static readonly TariffRequest TuesdayGroup = Group with { Revision=2,Bands=[Afternoon,Late] };
    private static readonly TariffPlan Tuesdays = Initial.Change(Group with {
        Bands=null,Band=Work with { Court=0,Days=[2],Start=18,End=20 } },Monday.AddDays(-1));

    [Fact]
    public void TuesdayAllCourtsRejectsOnlyTheSecondWindowButSavesNeither()
    {
        var today = Monday.AddDays(-1);
        Assert.Equal("overlap",Assert.Throws<ClubFailure>(()=>Tuesdays.Change(TuesdayGroup,today)).Code);
        Assert.Single(Tuesdays.Sheet.Rules);
        var corrected = TuesdayGroup with { Bands=[Afternoon,Late with { Start=20,End=21 }] };
        Assert.Equal(3,Tuesdays.Change(corrected,today).Sheet.Rules.Length);
        var later = TuesdayGroup with { Bands=TuesdayGroup.Bands!.Select(b=>b with { From=Monday.AddDays(2) }).ToArray() };
        Assert.Equal(3,Tuesdays.Change(later,today).Sheet.Rules.Length);
    }

    [Fact]
    public void OneBandSpanningDayAndEveningMatchesOriginalAndNewBookingQuotes()
    {
        var today = Monday.AddDays(-1);
        var band = Afternoon with { Start=14,End=21,Court=0,Price=150000,Coach=50000 };
        var request = Group with { Action="preview",Band=band,Bands=null,Key=null,Compare=true };
        Assert.Null(Initial.Preview(request,today,out var rows));
        Assert.Equal(new HourComparison[] {
            new(1,14,17,new(120000,80000),new(150000,50000)),
            new(1,17,21,new(180000,80000),new(150000,50000))
        },rows);
        Assert.Empty(Initial.Sheet.Rules);
        Assert.Equal(1,Initial.Sheet.Revision);
        var saved = Initial.Change(Group with { Band=band,Bands=null },today);
        foreach (var row in rows!)
            for (int h=row.Start;h<row.End;h++)
                foreach (int court in new[] {1,2,3})
                {
                    var slot = ClubRules.SlotTime(Monday,h);
                    Assert.Equal(Initial.Sheet.Total(slot,court,false),row.Current.Court);
                    Assert.Equal(Initial.Sheet.Total(slot,court,true),row.Current.Total);
                    Assert.Equal(saved.Sheet.Total(slot,court,false),row.Proposed.Court);
                    Assert.Equal(saved.Sheet.Total(slot,court,true),row.Proposed.Total);
                }
        Assert.Equal("stale",Assert.Throws<ClubFailure>(()=>saved.Preview(request,today)).Code);
    }

    [Fact]
    public void CompareUsesSelectedWeekdayAndKeepsAdjacentRowsEvenWithIdenticalPrices()
    {
        var today = Monday.AddDays(-1);
        var later = Late with { Start=19,End=21,Days=[3],Coach=0,Price=100_000_000 };
        var request = TuesdayGroup with { Action="preview",Key=null,Compare=true,
            Bands=[later,later with { Start=17,End=19 }] };
        Assert.Null(Tuesdays.Preview(request,today,out var rows));
        Assert.Equal(new HourComparison[] {
            new(1,19,21,new(180000,80000),new(100_000_000,0)),
            new(2,17,19,new(180000,80000),new(100_000_000,0))
        },rows);
        Assert.Null(Tuesdays.Preview(request with { Compare=null },today,out var legacy));
        Assert.Null(legacy);
        var one = request with { Bands=null,Band=Late };
        Assert.Equal(new RateConflict(1,Monday.AddDays(1),0,18,19,18,20),Tuesdays.Preview(one,today,out var denied));
        Assert.Null(denied);
        Assert.NotNull(Tuesdays.Preview(request with { Bands=TuesdayGroup.Bands },today,out denied));
        Assert.Null(denied);
    }

    [Fact]
    public void HourlyPreviewRequiresEditAccessAndNoWriteFields()
    {
        var today = Monday.AddDays(-1);
        var request = Group with { Action="preview",Band=Work,Bands=null,Key=null,Compare=true };
        var admin = request with { Actor="admin" };
        Assert.Equal("denied",Assert.Throws<ClubFailure>(()=>Initial.Preview(admin,today)).Code);
        var allowed = Initial with { Policy=new(true,false) };
        Assert.Null(allowed.Preview(admin,today,out var rows));
        Assert.Single(rows!);
        foreach (var bad in new[] { request with { Band=null }, request with { Bands=[Work,Evening] },
            request with { HistoryThrough=1 }, request with { Id=Guid.NewGuid() }, request with { Key=Group.Key },
            request with { Band=Work with { Days=[] } } })
            Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Initial.Preview(bad,today)).Code);
        Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Initial.Change(Group with { Compare=true },today)).Code);
        Assert.DoesNotContain("Compare",JsonSerializer.Serialize(Group));
    }

    [Fact]
    public void PreviewIdentifiesFirstCommonLocalDateAndTheAffectedRowWithoutPublishing()
    {
        var today = Monday.AddDays(-1);
        var request = TuesdayGroup with { Action="preview",Key=null };
        Assert.Equal(new RateConflict(2,Monday.AddDays(1),0,18,19,18,20),Tuesdays.Preview(request,today));
        Assert.Null(Tuesdays.Preview(request with { Bands=[Afternoon,Late with { Start=20,End=21 }] },today));
        Assert.Null(Tuesdays.Preview(request with {
            Bands=request.Bands!.Select(b=>b with { From=Monday.AddDays(2) }).ToArray() },today));
        Assert.Single(Tuesdays.Sheet.Rules);
        Assert.Equal(2,Tuesdays.Sheet.Revision);
        Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Tuesdays.Change(request,today)).Code);
    }

    [Fact]
    public void PreviewPicksFirstRowThenEarliestCollisionRegardlessOfRuleOrder()
    {
        var today = Monday.AddDays(-1);
        var request = Group with { Action="preview",Key=null,
            Bands=[Evening with { Court=0 },Work with { Court=0 }] };
        var rules = new[] { Work, Evening with { Days=[4] }, Evening with { Start=19,Days=[2] },
            Evening with { Court=2,Start=18,Days=[2] }, Evening with { Court=3,Start=18,Days=[2] } };
        var plan = Initial with { Sheet=new(1,rules.Select(r=>new ClubRate(Guid.NewGuid(),r)).ToArray()) };
        var expected = new RateConflict(1,Monday.AddDays(1),2,18,21,18,21);
        Assert.Equal(expected,plan.Preview(request,today));
        Array.Reverse(plan.Sheet.Rules);
        Assert.Equal(expected,plan.Preview(request,today));
        Assert.Null(plan.Preview(request with { Bands=[Afternoon with { Start=9,End=12 },Afternoon] },today));
    }

    [Fact]
    public void PreviewRequiresCurrentEditorAndAValidGroupWithoutAWriteKey()
    {
        var today = Monday.AddDays(-1);
        var preview = Group with { Action="preview",Key=null };
        void Refuse(string code,TariffRequest request) =>
            Assert.Equal(code,Assert.Throws<ClubFailure>(()=>Initial.Preview(request,today)).Code);
        Refuse("denied",preview with { Actor="admin" });
        Refuse("denied",preview with { Actor="coach" });
        Refuse("invalid",preview with { Key=Group.Key });
        Refuse("invalid",preview with { Band=Work });
        Refuse("invalid",preview with { Bands=[Work] });
        Refuse("invalid",preview with { Bands=[Work,null!] });
        Refuse("invalid",preview with { Bands=[Work,Evening with { Court=2 }] });
        Refuse("invalid",preview with { Revision=null });
        Refuse("overlap",preview with { Bands=[Work,Evening with { Start=16 }] });
        Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Initial.Preview(preview,Monday)).Code);
        var admin = Initial with { Policy=new(true,false) };
        Assert.Null(admin.Preview(preview with { Actor="admin" },today));
        var changed = admin.Change(Group,today);
        Assert.Equal("stale",Assert.Throws<ClubFailure>(()=>changed.Preview(preview,today)).Code);
        Assert.Equal("stale",Assert.Throws<ClubFailure>(()=>changed.Change(Group,today)).Code);
    }

    [Fact]
    public void AdjacentHoursGetIndependentIdsAndOneRevision()
    {
        var days = Work.Days.ToArray();
        var saved = Initial.Change(Group with { Bands=[Work with { Days=days },Evening] },Monday.AddDays(-1));
        days[0]=7;
        var slot = new DateTimeOffset(2027,1,4,16,0,0,TimeSpan.FromHours(7));
        Assert.Equal(2,saved.Sheet.Revision);
        Assert.Equal(2,saved.Sheet.Rules.Select(r=>r.Id).Distinct().Count());
        Assert.Equal(143456,saved.Sheet.Total(slot,1,true));
        Assert.Equal(228000,saved.Sheet.Total(slot.AddHours(1),1,true));
        Assert.Equal(180000,saved.Sheet.Total(slot.AddHours(1),2,false));
        Assert.Equal(120000,saved.Sheet.Total(slot.AddDays(5),1,false));
        Assert.Equal("stale",Assert.Throws<ClubFailure>(()=>saved.Change(Group,Monday)).Code);
        var stop = new TariffRequest("owner","stop",null,2,Guid.NewGuid(),null,null,saved.Sheet.Rules[1].Id);
        var next = saved.Change(stop,Monday.AddDays(-1));
        Assert.Equal(saved.Sheet.Rules[0],Assert.Single(next.Sheet.Rules));
        Assert.Equal(180000,next.Sheet.Total(slot.AddHours(1),1,false));
    }

    [Fact]
    public void RejectsMixedRequestsAndMismatchedScopes()
    {
        void Invalid(TariffRequest cmd) =>
            Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Initial.Change(cmd,Monday.AddDays(-1))).Code);
        Invalid(Group with { Bands=[] });
        Invalid(Group with { Bands=[Work] });
        Invalid(Group with { Bands=[null!,Evening] });
        Invalid(Group with { Bands=[Work,null!] });
        Invalid(Group with { Bands=Enumerable.Repeat(Work,13).ToArray() });
        Invalid(Group with { Band=Work });
        Invalid(Group with { Id=Guid.NewGuid() });
        Invalid(Group with { Action="stop",Id=Guid.NewGuid() });
        Invalid(Group with { Action="policy",Policy=new(true,true) });
        Invalid(Group with { Action="reprice",Id=Guid.NewGuid(),Band=Work });
        foreach (var bad in new[] { Evening with { Court=2 }, Evening with { From=Monday.AddDays(1) },
            Evening with { Through=Monday.AddDays(5) }, Evening with { Days=[2] },
            Evening with { Coach=-1 }, Evening with { Price=0 } })
            Invalid(Group with { Bands=[Work,bad] });
        Assert.Equal("denied",Assert.Throws<ClubFailure>(()=>Initial.Change(Group with { Actor="admin" },Monday)).Code);
        Assert.Empty(Initial.Sheet.Rules);
    }

    [Fact]
    public void LastConflictOrCapacityFailureDoesNotPublishTheFirstRule()
    {
        var today = Monday.AddDays(-1);
        Assert.Equal("overlap",Assert.Throws<ClubFailure>(()=>Initial.Change(
            Group with { Bands=[Work,Evening with { Start=16 }] },today)).Code);
        var existing = Initial.Change(Group with { Bands=null,Band=Evening with { Court=0 } },today);
        Assert.Equal("overlap",Assert.Throws<ClubFailure>(()=>existing.Change(Group with { Revision=2 },today)).Code);
        Assert.Single(existing.Sheet.Rules);
        var rates = Enumerable.Range(1,31).Select(n=>new ClubRate(Guid.NewGuid(),Work with {
            From=Monday.AddDays(7*n),Through=Monday.AddDays(7*n+6) })).ToArray();
        var full = Initial with { Sheet=new(1,rates) };
        Assert.Equal("limit",Assert.Throws<ClubFailure>(()=>full.Change(Group,today)).Code);
        Assert.Equal("limit",Assert.Throws<ClubFailure>(()=>full.Preview(Group with { Action="preview",Key=null },today)).Code);
        Assert.Equal(31,full.Sheet.Rules.Length);
        var hours = Enumerable.Range(9,12).Select(h=>Work with { Start=h,End=h+1 }).ToArray();
        Assert.Equal(12,Initial.Change(Group with { Bands=hours },today).Sheet.Rules.Length);
    }

    [Theory]
    [InlineData(0,16,19,1,true)]
    [InlineData(1,17,20,1,false)]
    [InlineData(2,9,17,3,false)]
    [InlineData(1,9,17,6,false)]
    [InlineData(1,9,10,5,true)]
    public void OverlapRequiresCommonCourtDateWeekdayAndHour(int court, int start, int end, int weekday, bool overlap)
    {
        var b = Work with { Court=court, Start=start, End=end, Days=[weekday] };
        Assert.Equal(overlap,Work.Overlaps(b));
        Assert.Equal(overlap,b.Overlaps(Work));
    }

    [Fact]
    public void IntersectingDatesCanHaveNoCommonOccurrence()
    {
        var first = Work with { Days=[1], Through=Monday.AddDays(4) };
        var second = first with { From=Monday.AddDays(1), Through=Monday.AddDays(7) };
        Assert.False(first.Overlaps(second));
        Assert.True((first with { Through=Monday.AddDays(7) }).Overlaps(second));
        Assert.Throws<ClubFailure>(()=>(second with { Through=Monday.AddDays(5) }).Validate(Monday,Monday.AddYears(1)));
    }

    [Fact]
    public void ScheduledStopQuotesTheFirstAffectedWeekdayAndKeepsTheOriginalIdUntilThen()
    {
        var old = Work with { Court=0,Days=[1,3,5],Start=15,End=20,Coach=0,Price=200000 };
        var plan = Initial.Change(new("owner","add",null,1,Guid.NewGuid(),null,old,null),Sunday);
        var cmd = Move with { Id=plan.Sheet.Rules.Single().Id, Original=old, Band=null, StopFrom=Monday.AddDays(1) };
        var (effective,retained,prices) = plan.PreviewStop(cmd,Sunday);
        Assert.Equal(Monday.AddDays(2),effective);
        Assert.Equivalent(old with { Through=Monday },retained,strict:true);
        Assert.Equal(new HourComparison[] {
            new(1,15,17,new(200000,0),new(120000,80000)),
            new(1,17,20,new(200000,0),new(180000,80000))
        },prices);
        var write = cmd with { Action="stop", Key=Guid.NewGuid() };
        var next = plan.Change(write,Sunday);
        Assert.Equal(3,next.Sheet.Revision);
        Assert.Equal(cmd.Id,next.Sheet.Rules.Single().Id);
        Assert.Equivalent(retained,next.Sheet.Rules.Single().Band,strict:true);
        Assert.Equal(JsonSerializer.Serialize(old),JsonSerializer.Serialize(plan.Sheet.Rules.Single().Band));
        foreach (int court in new[]{1,2,3})
        {
            Assert.Equal(200000,next.Sheet.Total(ClubRules.SlotTime(Monday,18),court,true));
            Assert.Equal(260000,next.Sheet.Total(ClubRules.SlotTime(effective,18),court,true));
        }
        Assert.Equal("stale",Assert.Throws<ClubFailure>(()=>next.Change(write,Sunday)).Code);
        Assert.Empty(plan.Change(write with { StopFrom=Monday },Sunday).Sheet.Rules);
        Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>plan.PreviewStop(
            cmd with { StopFrom=Monday.AddDays(5) },Sunday)).Code);
        Assert.NotEqual(JsonSerializer.Serialize(write),JsonSerializer.Serialize(write with { StopFrom=Monday }));
    }

    [Fact]
    public void ScheduledStopChecksTheExactTargetPolicyAndCommandBeforePreviewAndWrite()
    {
        var cmd = Move with { Band=null,StopFrom=Monday };
        void Refuse(TariffRequest request,string reason)
        {
            Assert.Equal(reason,Assert.Throws<ClubFailure>(()=>Schedule.PreviewStop(request,Monday)).Code);
            Assert.Equal(reason,Assert.Throws<ClubFailure>(()=>Schedule.Change(
                request with { Action="stop",Key=Guid.NewGuid() },Monday)).Code);
        }
        Refuse(cmd,"invalid");
        var valid = cmd with { StopFrom=Monday.AddDays(1) };
        Refuse(valid with { Actor="admin" },"denied");
        Refuse(valid with { Id=Guid.NewGuid() },"stale");
        Refuse(valid with { Revision=1 },"stale");
        Refuse(valid with { Original=Work with { Coach=0 } },"stale");
        Refuse(valid with { Original=Work with { Days=[2] } },"stale");
        Refuse(valid with { Original=null },"invalid");
        Refuse(valid with { StopFrom=Monday.AddDays(7) },"invalid");
        Refuse(valid with { Band=Work },"invalid");
        Refuse(valid with { Bands=[Work,Evening] },"invalid");
        Refuse(valid with { Policy=new(true,true) },"invalid");
        Refuse(valid with { Compare=true },"invalid");
        Refuse(valid with { HistoryThrough=2 },"invalid");
        var allowed = Schedule with { Policy=new(true,true) };
        var admin = cmd with { Actor="admin" };
        Assert.Null(allowed.PreviewStop(admin,Monday).Retained);
        Assert.Empty(allowed.Change(admin with { Action="stop",Key=Guid.NewGuid() },Monday).Sheet.Rules);
        Assert.Throws<ClubFailure>(()=>allowed.PreviewStop(admin with { Key=Guid.NewGuid() },Monday));
        Assert.Throws<ClubFailure>(()=>allowed.PreviewReplacement(Move with { StopFrom=Monday },Sunday));
        Assert.Throws<ClubFailure>(()=>allowed.Change(Move with { Action="reprice",StopFrom=Monday },Sunday));
    }

    [Fact]
    public void StopKeepsTodayWhenChangesMustStartTomorrow()
    {
        var key = Guid.NewGuid();
        var add = new TariffRequest("owner","add",null,1,key,null,Work,null);
        var plan = Initial.Change(add,Monday.AddDays(-1));
        var stop = add with { Action="stop", Key=Guid.NewGuid(), Id=plan.Sheet.Rules.Single().Id, Band=null, Revision=2 };
        var stopped = plan.Change(stop,Monday);
        var time = new DateTimeOffset(2027,1,4,16,0,0,TimeSpan.FromHours(7));
        Assert.Equal(143456,stopped.Sheet.Total(time,1,true));
        Assert.Equal(200000,stopped.Sheet.Total(time.AddDays(1),1,true));
        Assert.Equal(143456,plan.Sheet.Total(time.AddDays(1),1,true));
        Assert.Equal(180000,plan.Sheet.Total(time.AddHours(1),1,false));
        Assert.Equal(120000,plan.Sheet.Total(time,2,false));
        Assert.Equal("stale",Assert.Throws<ClubFailure>(()=>stopped.Change(stop,Monday)).Code);
        Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>Initial.Change(add,Monday)).Code);
    }

    [Fact]
    public void StopDoesNotLeaveAnInactiveDayBehind()
    {
        var add = new TariffRequest("owner","add",null,1,Guid.NewGuid(),null,Work with { Days=[2] },null);
        var plan = Initial.Change(add,Monday.AddDays(-1));
        var stop = add with { Action="stop", Key=Guid.NewGuid(), Id=plan.Sheet.Rules.Single().Id, Band=null, Revision=2 };
        Assert.Empty(plan.Change(stop,Monday).Sheet.Rules);
    }

    [Fact]
    public void PriceCutoverPreservesEarlierSlotsAndRejectsOtherEdits()
    {
        var add = new TariffRequest("owner","add",null,1,Guid.NewGuid(),null,Work,null);
        var plan = Initial.Change(add,Monday.AddDays(-1));
        var newPrice = Work with { From=Monday.AddDays(2), Price=90000, Coach=0 };
        var update = add with { Action="reprice", Id=plan.Sheet.Rules.Single().Id, Revision=2,
            Key=Guid.NewGuid(), Band=newPrice };
        var next = plan.Change(update,Monday);
        var time = new DateTimeOffset(2027,1,4,16,0,0,TimeSpan.FromHours(7));
        Assert.Equal(3,next.Sheet.Revision);
        Assert.Equal(2,next.Sheet.Rules.Length);
        Assert.Equal(143456,next.Sheet.Total(time.AddDays(1),1,true));
        Assert.Equal(90000,next.Sheet.Total(time.AddDays(2),1,true));
        Assert.Equal(143456,plan.Sheet.Total(time.AddDays(2),1,true));
        foreach (var bad in new[] { newPrice with { Court=2 }, newPrice with { Start=12 },
            newPrice with { Days=[3] }, newPrice with { From=Monday }, newPrice with { Through=Monday.AddDays(4) } })
            Assert.Equal("invalid",Assert.Throws<ClubFailure>(()=>plan.Change(update with { Band=bad },Monday)).Code);
    }

    [Fact]
    public void AdminCannotSelfDelegateOrChangePolicy()
    {
        var grant = new TariffRequest("admin","policy",null,1,Guid.NewGuid(),new(true,true),null,null);
        Assert.Equal("denied",Assert.Throws<ClubFailure>(()=>Initial.Change(grant,Monday)).Code);
        var delegated = Initial.Change(grant with { Actor="owner" },Monday);
        Assert.Equal("denied",Assert.Throws<ClubFailure>(()=>delegated.Change(grant with { Revision=2 },Monday)).Code);
        Assert.Equal(3,delegated.Change(grant with { Revision=2,Action="add",Policy=null,Band=Work },Monday).Sheet.Revision);
        Assert.False(delegated.CanEdit("finance"));
    }

    [Fact]
    public void MissingCourtCannotImplicitlySelectAllCourts()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Throws<JsonException>(()=>JsonSerializer.Deserialize<RateBand>(
            """{"from":"2027-01-04","through":"2027-01-05","days":[1],"start":10,"end":11,"price":2000,"coach":0}""",options));
    }
}

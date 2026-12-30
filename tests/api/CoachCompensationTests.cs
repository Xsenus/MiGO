using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class CoachCompensationTests
{
    private static readonly ClubSite Home = ClubSite.Home;
    private static readonly DateOnly Day = new(2027,1,4);
    private static readonly DateTimeOffset Start = new(2027,1,4,10,0,0,TimeSpan.FromHours(7));
    private static readonly ClubEntry Lesson = new(Guid.NewGuid(),1,"player",Start.ToUniversalTime(),1,true,
        200_000,"attended","paid",3,5);
    private static readonly CoachTerms Terms = new(new("percent",3750));
    private static readonly CoachPolicy Standard = new(Home,1,null,Day,Terms);
    private static readonly TariffSheet Original = new(1,[]) { HistoricalBase=new(120000,180000,17,80000) };

    private static CoachEstimate Calculate(ClubEntry lesson, CoachTerms terms, bool noShow = false) =>
        CoachCompensation.Estimate(Home,lesson,1,Original,[Standard with { Terms=terms }], Start.AddHours(1),noShow);

    [Fact]
    public void SameTotalMoveUsesTheNewCoachAndHistoricalFeeEvenAfterRepricing()
    {
        var next = Original with { Revision=2, Rules=[new(Guid.NewGuid(),new(Day,Day,[1],11,12,2,149999,50001))] };
        var later = Original with { Revision=3, Rules=[new(Guid.NewGuid(),new(Day,Day,[1],11,12,2,100000,100000))] };
        var previous = Lesson with { Status="confirmed",Version=2 };
        var move = new ClubCommand(Guid.NewGuid(),"move",previous.Id,2,"2027-01-04","11:00",2,true,
            200000,null,CoachId:6);
        var moved = ClubRules.Apply(move,"admin",previous,Start.AddDays(-1),next);
        var attend = new ClubCommand(Guid.NewGuid(),"attend",moved.Id,3,null,null,null,null,null,null);
        var row = ClubRules.Apply(attend,"admin",moved,moved.Starts);
        CoachPolicy[] policies = [Standard, new(Home,2,6,Day,new(new("percent",5000)))];
        Assert.Equal(30000,Calculate(Lesson,Terms).Amount);
        Assert.Equal(new CoachEstimate(2,50001,"lesson",25001),
            CoachCompensation.Estimate(Home,row,2,next,policies,row.Starts));
        Assert.Throws<ClubFailure>(()=>CoachCompensation.Estimate(Home,row,2,later,policies,row.Starts));
        Assert.Throws<ClubFailure>(()=>CoachCompensation.Estimate(Home,row with { Price=1 },2,next,policies,row.Starts));
    }

    [Fact]
    public void FallbackUsesTheStoredSplitAndCutoverOrStopsWithoutEvidence()
    {
        var history = Original with { HistoricalBase=new(140000,180000,11,60000) };
        Assert.Equal(22500,CoachCompensation.Estimate(Home,Lesson,1,history,[Standard],Start).Amount);
        Assert.Equal((180000L,60000L),history.Quote(Start.AddHours(1),1));
        Assert.Throws<ClubFailure>(()=>CoachCompensation.Estimate(Home,Lesson,1,new(1,[]),[Standard],Start));
        Assert.Throws<ClubFailure>(()=>CoachCompensation.Estimate(Home,Lesson,0,history,[Standard],Start));
    }

    [Fact]
    public void VersionAndStartDateOnlyAffectTheirOwnClubVenueAndCoach()
    {
        CoachPolicy[] rules = [Standard, new(Home,2,5,Day,new(new("fixed",59400))),
            new(Home,3,5,Day.AddDays(2),null),new(Home,4,null,Day.AddDays(1),new(new("fixed",42000))),
            new(new(2,1),5,5,Day,Terms),new(new(1,2),6,5,Day,Terms),new(Home,7,6,Day,Terms)];
        Assert.Null(CoachPolicy.At(rules,Home,5,Day.AddDays(-1)));
        Assert.Equal(2,CoachPolicy.At(rules,Home,5,Day.AddDays(1))?.Revision);
        Assert.Equal(4,CoachPolicy.At(rules,Home,5,Day.AddDays(2))?.Revision);
        Assert.Equal(5,CoachPolicy.At(rules,new(2,1),5,Day)?.Revision);
        Assert.Equal(6,CoachPolicy.At(rules,new(1,2),5,Day)?.Revision);
        Assert.Equal(7,CoachPolicy.At(rules,Home,6,Day)?.Revision);
        Assert.Null(CoachPolicy.At(rules,new(2,2),5,Day));
        Assert.Null(CoachCompensation.Estimate(Home,Lesson,1,Original,[],Start).Amount);
    }

    [Theory]
    [InlineData("attended","paid","paid_attended",30000)]
    [InlineData("attended","unpaid","paid_attended",null)]
    [InlineData("confirmed","paid","paid_attended",null)]
    [InlineData("confirmed","paid","paid",30000)]
    [InlineData("attended","unpaid","attended",30000)]
    [InlineData("confirmed","unpaid","attended",null)]
    [InlineData("cancelled","requested","paid",null)]
    [InlineData("cancelled","review","attended",null)]
    public void TriggersDoNotOverrideCancellations(string status,string payment,string trigger,int? expected)
    {
        var estimate = Calculate(Lesson with { Status=status,Payment=payment },Terms with { Trigger=trigger });
        Assert.Equal((long?)expected,estimate.Amount);
    }

    [Fact]
    public void SeparateExceptionsRequireAnExplicitOutcome()
    {
        var waiting = Lesson with { Status="confirmed" };
        var exceptions = Terms with { Cancellation=new("fixed",15000), NoShow=new("percent",2500) };
        Assert.Null(Calculate(waiting,exceptions).Amount);
        Assert.Null(Calculate(waiting,Terms,true).Amount);
        Assert.Equal(20000,Calculate(waiting,exceptions,true).Amount);
        Assert.Equal(15000,Calculate(Lesson with { Status="cancelled",Payment="requested" },exceptions).Amount);
        Assert.Throws<ClubFailure>(()=>Calculate(Lesson,exceptions,true));
        Assert.Throws<ClubFailure>(()=>CoachCompensation.Estimate(Home,waiting,1,Original,[Standard],Start,true));
        Assert.Throws<ClubFailure>(()=>Calculate(Lesson with { Customer="openplay" },Terms));
        Assert.Throws<ClubFailure>(()=>Calculate(Lesson with { CoachId=null },Terms));
    }

    [Fact]
    public void OriginalPostingUsesTheStoredPersonalRuleAndRoundedFee()
    {
        var saved = Standard with { CoachId=5,Terms=new(new("percent",5000)) };
        var current = saved with { Revision=2,Terms=new(new("fixed",7000)) };
        Assert.Equal(7000,CoachCompensation.Estimate(Home,Lesson,1,Original,[saved,current],Start).Amount);
        CoachCompensation.VerifyOriginal(Home,Lesson,saved,50001,Start,"lesson",25001);
        CoachCompensation.VerifyOriginal(Home,Lesson,saved,0,Start,"lesson",0);
        var wrong = Assert.Throws<ClubFailure>(()=>
            CoachCompensation.VerifyOriginal(Home,Lesson,saved,50001,Start,"lesson",25000));
        Assert.Equal("inconsistent",wrong.Code);
    }

    [Fact]
    public void EqualAmountsCannotReplaceTheOriginalRuleScopeDateOrOutcome()
    {
        var saved = Standard with { Terms=Terms with { Cancellation=new("fixed",30000),NoShow=new("fixed",30000) } };
        void Refuse(ClubEntry entry,CoachPolicy rule,string reason)
        {
            var failure = Assert.Throws<ClubFailure>(()=>
                CoachCompensation.VerifyOriginal(Home,entry,rule,80000,Start.AddHours(1),reason,30000));
            Assert.Equal("inconsistent",failure.Code);
        }
        foreach (var other in new[] { saved with { Site=new(1,2) },saved with { Site=new(2,1) },
            saved with { CoachId=6 },saved with { From=Day.AddDays(1) },saved with { Terms=null },
            saved with { Terms=Terms with { Trigger="unknown" } } })
            Refuse(Lesson,other,"lesson");
        Refuse(Lesson,saved,"cancelled");
        Refuse(Lesson,saved,"no_show");
        Refuse(Lesson with { Payment="unpaid" },saved,"lesson");
        var cancelled = Lesson with { Status="cancelled",Payment="requested" };
        Refuse(cancelled,saved,"lesson");
        CoachCompensation.VerifyOriginal(Home,cancelled,saved,80000,Start.AddDays(-1),"cancelled",30000);
    }

    [Theory]
    [InlineData("no_show")]
    [InlineData("lesson")]
    public void OriginalUnattendedPostingRequiresTheHourToHaveEndedAtRecording(string reason)
    {
        var entry = Lesson with { Status="confirmed" };
        var rule = Standard with { Terms=Terms with { Trigger="paid",NoShow=new("fixed",30000) } };
        var end = Start.AddHours(1);
        var early = Assert.Throws<ClubFailure>(() =>
            CoachCompensation.VerifyOriginal(Home,entry,rule,80000,end.AddTicks(-1),reason,30000));
        Assert.Equal("inconsistent",early.Code);
        CoachCompensation.VerifyOriginal(Home,entry,rule,80000,end,reason,30000);
    }

    [Fact]
    public void IntegerArithmeticAndStrictInput()
    {
        Assert.Equal(100_000_000,new CoachRate("percent",10000).Amount(100_000_000));
        Assert.Equal(0,new CoachRate("percent",3750).Amount(0));
        Assert.Equal(999,new CoachRate("fixed",999).Amount(0));
        foreach (var rate in new CoachRate[] { new("percent",10001),new("percent",0),new("fixed",-1),
            new("fixed",100_000_001),new("other",1) })
            Assert.Throws<ClubFailure>(()=>rate.Validate());
        Assert.Throws<ClubFailure>(()=>(Terms with { Trigger="unknown" }).Validate());
        Assert.Throws<JsonException>(()=>JsonSerializer.Deserialize<CoachTerms>("""{"Tenant":2}"""));
        Assert.Equal("paid_attended",JsonSerializer.Deserialize<CoachTerms>(
            """{"Lesson":{"Kind":"fixed","Value":123}}""")!.Trigger);
    }
}

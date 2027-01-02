using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class OwnerDecisionTests
{
    [Fact]
    public void CountRecordsOnceEvenWhenPaymentsAndReceiptsOverlap()
    {
        new OwnerDecisions(0,0,0,0).Validate(0,0,0);
        new OwnerDecisions(1,1,0,0).Validate(1,1,2);
        new OwnerDecisions(2,0,1,1).Validate(3,0,4);
        new OwnerDecisions(3,1,1,1).Validate(3,2,1);
    }

    [Fact]
    public void RejectImpossibleOrIncompleteDecisionCounts()
    {
        foreach (var totals in new[] {
            new OwnerDecisions(3,1,1,0), new OwnerDecisions(3,1,1,2), new OwnerDecisions(3,4,0,-1),
            new OwnerDecisions(3,-1,2,2), new OwnerDecisions(3,2,-1,2), new OwnerDecisions(3,0,long.MaxValue,0),
            new OwnerDecisions(4,4,0,0), new OwnerDecisions(1,1,0,0) })
            Assert.Throws<ClubFailure>(() => totals.Validate(3,2,1));
        Assert.Throws<ClubFailure>(() => new OwnerDecisions(0,0,0,0).Validate(1,0,1));
        Assert.Throws<ClubFailure>(() => new OwnerDecisions(3,1,1,1).Validate(5,1,1));
    }
}

using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class RefundReportTests
{
    [Fact]
    public void TheRemainderExcludesPendingAndUnknownRefundsAndPreservesCents()
    {
        var row = new ClubRefundTotals(300,50001,1,1,2,1);
        Assert.Equal(69699, row.Remainder(120000,120000,50001,3));
        Assert.Equal(0, new ClubRefundTotals(0,120000,0,0,2,3).Remainder(120000,120000,120000,3));
        Assert.Equal(120000, new ClubRefundTotals(0,0,0,0,0,1).Remainder(120000,120000,0,1));
    }

    [Fact]
    public void IncompleteOrConflictingAmountsAreNeverDisplayed()
    {
        var row = new ClubRefundTotals(1,50001,1,0,2,0);
        foreach (var invalid in new[] {
            row with { Reserved = 0 }, row with { Reserved = -1 }, row with { Reserved = 70000 },
            row with { Returned = 50000 }, row with { Unknown = 1 }, row with { Pending = -1 },
            row with { Declined = -1 }, row with { Unknown = long.MaxValue }, row with { Confirmed = 1 } })
            Assert.Throws<ClubFailure>(() => invalid.Remainder(120000,120000,50001,3));
        Assert.Throws<ClubFailure>(() => row.Remainder(120000,120001,50001,3));
        Assert.Throws<ClubFailure>(() => row.Remainder(long.MaxValue,long.MaxValue,50001,3));
        Assert.Throws<ClubFailure>(() => row.Remainder(120000,120000,50001,2));
    }
}

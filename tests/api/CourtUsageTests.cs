using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class CourtUsageTests
{
    private static readonly string[] Days = Enumerable.Range(0,7)
        .Select(i => new DateOnly(2028,2,27).AddDays(i).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
        .ToArray();

    private static object Day(params (string, int, CourtUsage)[] rows) =>
        ClubStore.CourtReport(new ReportFilter("owner", Days[2]), Days, 2, 1, rows);

    [Fact]
    public void NoHiddenCourtDayOrDuplicateCanContributeToTheOwnerTotal()
    {
        var item = new CourtUsage(1, 0, 0, 1);
        foreach (var row in new[] { (Days[1],1,item), (Days[3],1,item), (Days[2],0,item), (Days[2],4,item) })
            Assert.Equal("unavailable", Assert.Throws<ClubFailure>(() => Day((Days[2],1,item),row)).Code);
        Assert.Throws<ClubFailure>(() => Day((Days[2],1,item),(Days[2],1,item)));
    }

    [Fact]
    public void RejectImpossibleCountsBeforeCreatingTheReport()
    {
        foreach (var bad in new[] { new CourtUsage(-1), new CourtUsage(1,-1), new CourtUsage(1,2),
            new CourtUsage(1,1,12), new CourtUsage(0,0,13), new CourtUsage(0,0,-1),
            new CourtUsage(0,0,0,-1), new CourtUsage(0,0,int.MinValue) })
            Assert.Throws<ClubFailure>(() => Day((Days[2],1,bad)));
    }

    [Fact]
    public void ResalesAreNotLimitedByCapacityAndTheExportUsesTheSelectedDay()
    {
        var result = Day((Days[2],3,new CourtUsage(0,0,12,int.MaxValue)), (Days[2],1,new CourtUsage(11,10,1,13)));
        var report = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web);
        var total = report.GetProperty("total");
        Assert.Equal(11, total.GetProperty("booked").GetInt32());
        Assert.Equal(10, total.GetProperty("attended").GetInt32());
        Assert.Equal(23, total.GetProperty("capacity").GetInt32());
        Assert.Equal(13L + int.MaxValue, total.GetProperty("cancelled").GetInt64());
        Assert.Equal(3, report.GetProperty("rows").GetArrayLength());
        Assert.EndsWith("2028-02-29;1;11;10;1;13;11\r\n2028-02-29;2;0;0;0;0;12\r\n2028-02-29;3;0;0;12;2147483647;0\r\n",
            report.GetProperty("csv").GetString());
    }
}

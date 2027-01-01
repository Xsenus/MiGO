using System.Text.Json;
using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ServiceLessonReadTests
{
    private const string Id = "12340000-0000-0000-0000-000000000001";
    private const string From = "2044-10-30T02:15:00.123456+02:00";
    private const string To = "2044-10-30T02:45:00.123456+01:00";

    [Fact]
    public void QueryHasNoPlacementAndSelectionPreservesMoneyAndBothOffsets()
    {
        Assert.Null(ServiceLessonRead.Parse(JsonSerializer.SerializeToElement(Array.Empty<int>())));
        var option = ServiceLessonRead.Parse(JsonSerializer.SerializeToElement(
            new object[] { Id, From, To, 90, "9223372036854775807" }));
        Assert.Equal(new ServiceLessonRead.Option(Guid.Parse(Id), From, To, 90, "9223372036854775807"), option);
    }

    [Fact]
    public void RejectsMixedIntervalsCorruptNumbersAndAnyCallerSuppliedAuthority()
    {
        foreach (object data in new object[] {
            new { actor = "admin" }, new object[] { Id, From, To, 90, "1000", 1 },
            new object[] { Id, From, To, 30, "1000" }, new object[] { Id, From, To, 90, "01" },
            new object[] { Id, From, To, 90, 1000 }, new object[] { Id, From, To, 90, "9223372036854775808" },
            new object[] { Id, From, To.Replace("456", "457"), 90, "0" },
            new object[] { Id, From, To, 90, "-1" }, new object[] { Guid.Empty, From, To, 90, "0" } })
            Assert.Throws<JsonException>(() => ServiceLessonRead.Parse(JsonSerializer.SerializeToElement(data)));
    }
}

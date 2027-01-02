using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ClubReceiptSearchTests
{
    [Fact]
    public void ClientLookupKeepsTheRunAndSelectorInsideTheQuery()
    {
        var query = new ClubReceiptSearch(Guid.NewGuid(), "MG-0042", null, null, null);
        var input = new ClientReceiptSearch("guest", query);
        var json = $$"""{"actor":"guest","query":{"run":"{{query.Run}}","number":"MG-0042"} }""";
        Assert.Equal(input, JsonSerializer.Deserialize<ClientReceiptSearch>(json, ClubReceiptSearch.Settings));
        foreach (var invalid in new[] {
            """{"actor":"player","actor":"guest","query":{}}""",
            """{"actor":"player","query":{"number":"MG-0042","tenant":2}}""",
            """{"actor":"player","query":{},"clientPartition":"untrusted"}""",
            """{"actor":"player","query":{},"command":{}}"""
        }) Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ClientReceiptSearch>(invalid, ClubReceiptSearch.Settings));
    }

    [Fact]
    public void ParseOnlyOneExactReferenceOrLocalSlot()
    {
        var query = new ClubReceiptSearch(Guid.NewGuid(), "MG-0042", null, null, null);
        var slot = query with { Number = null, Date = "2044-01-15", Start = "09:00", Court = 3 };
        Assert.Equal(42, query.Parse().Number);
        Assert.Equal(long.MaxValue, (query with { Number = "MG-9223372036854775807" }).Parse().Number);
        Assert.Equal(new DateTimeOffset(2044, 1, 15, 2, 0, 0, TimeSpan.Zero), slot.Parse().Time);
        foreach (var bad in new[] {
            query with { Run = Guid.Empty }, query with { Number = null }, query with { Number = "MG-0000" },
            query with { Number = "MG-42" }, query with { Number = "MG-00042" }, query with { Number = "BB-0042" },
            query with { Number = "MG-9223372036854775808" }, query with { Court = 1 },
            slot with { Number = "MG-0042" }, slot with { Start = "10:01" }, slot with { Start = "21:00" },
            slot with { Court = 4 }, slot with { Date = "2044-02-31" }, slot with { Court = null }
        }) Assert.Throws<ClubFailure>(() => bad.Parse());
    }

    [Theory]
    [InlineData("{\"number\":\"MG-0042\",\"number\":\"MG-0043\"}")]
    [InlineData("{\"actor\":\"admin\"}")]
    [InlineData("{\"staffId\":5}")]
    [InlineData("{\"tenant\":2}")]
    [InlineData("{\"command\":{}}")]
    [InlineData("{\"court\":\"1\"}")]
    public void RejectsMixedAuthorityDuplicateKeysAndCommands(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ClubReceiptSearch>(json, ClubReceiptSearch.Settings));
}

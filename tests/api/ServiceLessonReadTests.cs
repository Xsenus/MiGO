using System.Text.Json;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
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
    public void ShowOnlyChargedTimeAcrossTheRepeatedHourWithAnExplicitDiscount()
    {
        var start = DateTimeOffset.Parse(From, System.Globalization.CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(To, System.Globalization.CultureInfo.InvariantCulture);
        var edge = start.AddMinutes(25);
        var rates = new HourlyRate[] { new(new(start.AddHours(-1), start), 999),
            new(new(start, edge), 1200), new(new(edge, end.AddHours(1)), 1800) };
        var parts = Price(start, end, rates, 150);
        Assert.Equal("2450", parts.BasePrice);
        Assert.Equal("150", parts.Discount);
        Assert.Equal(new ServiceLessonRead.RatePart("15000000000", "1200"), parts.Parts[0]);
        Assert.Equal(new ServiceLessonRead.RatePart("39000000000", "1800"), parts.Parts[1]);
        Assert.Equal(2, parts.Parts.Length);
    }

    [Fact]
    public void FractionalPartsAreNotRoundedSeparatelyOrTruncatedToMinutes()
    {
        var start = DateTimeOffset.Parse(From, System.Globalization.CultureInfo.InvariantCulture);
        var edge = start.AddMinutes(15).AddTicks(1);
        var end = start.AddMinutes(30);
        var parts = Price(start, end, [new(new(start, edge), 1), new(new(edge, end), 1)], null);
        Assert.Equal("1", parts.BasePrice);
        Assert.Equal("0", parts.Discount);
        Assert.Equal(["9000000001", "8999999999"], parts.Parts.Select(p => p.DurationTicks));
    }

    private static ServiceLessonRead.Breakdown Price(DateTimeOffset start, DateTimeOffset end,
        HourlyRate[] rates, long? discount)
    {
        var scope = new TariffScope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var plan = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", rates);
        var quote = QuoteSnapshot.Issue(new QuoteScope(scope, Guid.NewGuid()), Guid.NewGuid(), plan,
            new(start, end), start.AddHours(-1), start.AddMinutes(-55),
            discount.HasValue ? new ApprovedQuoteDiscount("XXX", discount.Value) : null);
        return ServiceLessonRead.Breakdown.From(Assert.IsType<QuoteSnapshot>(quote.Snapshot));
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

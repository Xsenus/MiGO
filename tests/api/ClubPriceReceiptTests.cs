using System.Text.Json;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ClubPriceReceiptTests
{
    private static readonly ClubSite Site = new(7, 9);
    private static readonly TariffSheet Sheet = new(4, []);
    private static readonly ClubCommand Book = new(Guid.NewGuid(), "book", null, null, "2044-01-15",
        "10:00", 2, true, 200000, null);
    private static readonly DateTimeOffset Now = ClubRules.SlotTime(Book).AddDays(-1);
    private static readonly ClubEntry Entry = ClubRules.Apply(Book, "player", null, Now, Sheet);

    private static ClubReceiptPrice Capture() =>
        Assert.IsType<ClubReceiptPrice>(ClubReceiptPrice.Capture(Site, Book, Entry, Sheet));

    private static string Encode(ClubReceiptPrice price)
    {
        using var document = JsonDocument.Parse(ClubReceiptPrice.Extension(price));
        return document.RootElement.GetProperty("pricing").GetRawText();
    }

    private static ClubAmounts? Read(string? json) =>
        ClubReceiptPrice.Read(json, Site, Book, Entry.Id, 1, 4, true);

    private static void Reject(Action action) => Assert.Equal("inconsistent", Assert.Throws<ClubFailure>(action).Code);

    [Fact]
    public void SameTotalAfterMoveDoesNotReplaceEitherQuote()
    {
        var original = Encode(Capture());
        var transfer = Book with { Key = Guid.NewGuid(), Action = "move", Id = Entry.Id, Version = 1, Start = "11:00" };
        var day = new DateOnly(2044, 1, 15);
        var rates = new TariffSheet(5, [new(Guid.NewGuid(), new(day, day, [1,2,3,4,5,6,7], 11, 12, 2, 150000, 50000))]);
        var moved = ClubRules.Apply(transfer, "player", Entry, Now, rates);
        var price = Assert.IsType<ClubReceiptPrice>(ClubReceiptPrice.Capture(Site, transfer, moved, rates));
        var json = Encode(price);
        Assert.Equal(new ClubAmounts("RUB", 150000, 50000, 200000),
            ClubReceiptPrice.Read(json, Site, transfer, moved.Id, 2, 5, true));
        Assert.Equal(new ClubAmounts("RUB", 120000, 80000, 200000), Read(original));
        Reject(() => Read(json));
        Reject(() => ClubReceiptPrice.Read(original, Site, transfer, moved.Id, 2, 5, true));
    }

    [Fact]
    public void LegacyReceiptHasNoInferredPrice()
    {
        Assert.Equal("{}", ClubReceiptPrice.Extension(null));
        Assert.Null(ClubReceiptPrice.Read(null, Site, Book, Entry.Id, 1, null, false));
        Assert.Null(Read(null));
    }

    [Theory]
    [InlineData("attend")]
    [InlineData("pay")]
    [InlineData("cancel")]
    [InlineData("repair")]
    public void OtherActionsDoNotCreateOrReplayAnAmount(string action)
    {
        var cmd = Book with { Action = action };
        Assert.Null(ClubReceiptPrice.Capture(Site, cmd, Entry, null));
        Reject(() => ClubReceiptPrice.Read(Encode(Capture()), Site, cmd, Entry.Id, 1, 4, true));
    }

    [Fact]
    public void CaptureChecksTheServerEntryAndTariffBeforeStoringAnything()
    {
        Reject(() => ClubReceiptPrice.Capture(Site, Book, Entry, null));
        Reject(() => ClubReceiptPrice.Capture(Site, Book, Entry with { Court = 1 }, Sheet));
        Reject(() => ClubReceiptPrice.Capture(Site, Book, Entry with { Starts = Entry.Starts.AddHours(1) }, Sheet));
        Reject(() => ClubReceiptPrice.Capture(Site, Book, Entry with { Customer = "openplay" }, Sheet));
        Reject(() => ClubReceiptPrice.Capture(Site, Book with { Price = 1 }, Entry with { Price = 1 }, Sheet));
    }

    [Fact]
    public void MatchReceiptIdentityAndScope()
    {
        var json = Encode(Capture());
        Reject(() => ClubReceiptPrice.Read(json, new(7,8), Book, Entry.Id, 1, 4, true));
        Reject(() => ClubReceiptPrice.Read(json, new(8,9), Book, Entry.Id, 1, 4, true));
        Reject(() => ClubReceiptPrice.Read(json, Site, Book, Guid.NewGuid(), 1, 4, true));
        Reject(() => ClubReceiptPrice.Read(json, Site, Book, Entry.Id, 1, null, true));
        Reject(() => ClubReceiptPrice.Read(json, Site, Book, Entry.Id, 1, 3, true));
        Reject(() => ClubReceiptPrice.Read(json, Site, Book, Entry.Id, 1, 4, false));
        Reject(() => ClubReceiptPrice.Read(json, Site, Book with { Coach = false }, Entry.Id, 1, 4, true));
    }

    [Fact]
    public void PresentButUnreadablePriceIsNotLegacy()
    {
        var price = Capture();
        var json = Encode(price);
        foreach (var invalid in new[] { "{}", "null", "{", json + new string(' ', 1024),
            json.Replace("\"coach\":80000,", ""), json.Replace("\"coach\":80000", "\"coach\":80000,\"coach\":80000"),
            json.Replace("\"court\":120000", "\"court\":120000,\"extra\":1"), Encode(price with { Format = 2 }) })
            Reject(() => Read(invalid));
    }

    [Fact]
    public void AmountsMustAgreeWithTheAcceptedPriceAndCoachChoice()
    {
        var price = Capture();
        foreach (var invalid in new ClubAmounts[] { new("EUR", 120000, 80000, 200000), new("RUB", 120000, 80001, 200000),
            new("RUB", 200000, null, 200000), new("RUB", 0, 200000, 200000), new("RUB", 200001, -1, 200000),
            new("RUB", 100000, 80000, 180000), new("RUB", long.MaxValue, long.MaxValue, 200000) })
            Reject(() => Read(Encode(price with { Amounts = invalid })));
    }
}

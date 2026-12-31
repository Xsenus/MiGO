using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private sealed record DraftHistory(DraftDesk Desk, PreparedServicePrice Document, byte[] Proof)
    {
        internal ServiceHistoryQuery ByTime => new(Venue, null, Court, Desk.Choice.Displayed.Window.Start);
        internal ServiceHistoryQuery ById => new(Venue, Receipt.Booking, null, null);

        internal bool Add(ServiceHistoryMatch match, Guid booking, string key = PriceKey) =>
            match.Inspect(booking, key, Proof, Document.Checksum, Document.Payload);

        internal ServiceTariffPreview.Pending Begin() =>
            Assert.IsType<ServiceTariffPreview.Pending>(ServiceTariffPreview.Pending.Begin(
                Context, Venue, Desk.Editor, Desk.Owner, Desk.Prepare()));
    }

    private async Task<DraftHistory> OpenHistoryAsync(string variant = "", DateTimeOffset? expiresAt = null,
        ServicePriceTerms? terms = null, DateTimeOffset? startsAt = null)
    {
        var (prepared, view) = await PrepareAsync(terms ?? Terms(), expiresAt, startsAt);
        var command = ServiceBooking.Command(prepared.Source.Offer.Window, First.Service, PriceKey);
        var proof = (command with { PriceChecksum = prepared.Checksum }).Fingerprint();
        var price = PreparedServicePrice.FromReceipt(Context, command, proof, prepared.Checksum, prepared.Payload);
        Assert.NotNull(price);
        return new(OpenDraftDesk(Claim(view), price, variant), prepared, proof);
    }

    [Fact]
    public async Task OriginalReceiptByNumberAndExactTimeUsesTheSameRatesWithoutTheTab()
    {
        var history = await OpenHistoryAsync("no receipt");
        var desk = history.Desk;
        var journal = desk.Audit.Capture(Tenant)!;
        clock.Now = Deadline.AddMinutes(1);
        foreach (var query in new[] { history.ByTime, history.ById })
        {
            var pending = history.Begin();
            var match = new ServiceHistoryMatch(Context, query);
            Assert.True(history.Add(match, Receipt.Booking));
            var preview = match.Preview(pending, default);
            Assert.NotNull(preview);
            Assert.Same(match.Result, preview.Receipt);
            Assert.Equal(Receipt.Booking, preview.Receipt.Booking);
            Assert.Equal(1400, preview.Receipt.MinorUnits);
            Assert.Equal(new ServiceTariffPreview.Agreed(1, "XXX", 1500, 100, 1400), preview.Rates.History);
            Assert.Equal(1500, preview.Rates.Current.Amount!.MinorUnits);
            Assert.Equal(1950, preview.Rates.Proposed.Amount!.MinorUnits);
        }
        Assert.Equal(0, desk.Reader.Calls);
        Assert.Equal(journal.Contents, desk.Audit.Capture(Tenant)!.Contents);
        Assert.Equal(1, desk.Rates.Read(desk.Policy.Scope)!.Revision);
    }

    [Fact]
    public async Task RepeatedLocalHourKeepsBothRateSlicesAndTheOriginalDiscountWithoutTheTab()
    {
        // Berlin, 02:30 +02:00 until 02:30 +01:00. The rate changes at the clock transition.
        var begin = new DateTimeOffset(2044, 10, 30, 0, 30, 0, TimeSpan.Zero);
        var split = begin.AddMinutes(30);
        var end = begin.AddHours(1);
        var terms = Terms();
        HourlyRate[] slices = [new(new(begin, split), 1200), new(new(split, end), 1800)];
        var version = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX", slices);
        Assert.NotNull(version);
        clock.Now = begin.AddMinutes(-65);
        source.RepeatedHour = true;
        source.Indices = [0];
        var history = await OpenHistoryAsync("no receipt", begin.AddHours(-1), terms with { Version = version }, begin);
        clock.Now = begin.AddMinutes(-10);
        var desk = history.Desk;
        var journal = desk.Audit.Capture(Tenant)!;
        var first = begin.ToOffset(TimeSpan.FromHours(2));
        var second = end.ToOffset(TimeSpan.FromHours(1));
        var expected = new ServiceHistoryEntry(Venue, Receipt.Booking, Court, null, first, second, "Europe/Berlin", "XXX", 1400);
        foreach (var query in new[] { history.ByTime with { Start = first }, history.ById })
        {
            var pending = history.Begin();
            var match = new ServiceHistoryMatch(Context, query);
            Assert.True(history.Add(match, Receipt.Booking));
            var preview = match.Preview(pending, default);
            Assert.NotNull(preview);
            Assert.Equal(expected, preview.Receipt);
            Assert.True(first.EqualsExact(preview.Receipt.Start));
            Assert.True(second.EqualsExact(preview.Receipt.End));
            Assert.Equal(new ServiceTariffPreview.Agreed(1, "XXX", 1500, 100, 1400), preview.Rates.History);
            Assert.Equal(1500, preview.Rates.Current.Amount!.MinorUnits);
            Assert.Equal(slices, preview.Rates.Current.Amount.Slices);
            Assert.Equal(1950, preview.Rates.Proposed.Amount!.MinorUnits);
            Assert.Equal(new[] { slices[0] with { MinorUnitsPerHour = 2100 }, slices[1] },
                preview.Rates.Proposed.Amount.Slices);
        }
        var other = new ServiceHistoryMatch(Context, history.ByTime with { Start = second });
        Assert.True(history.Add(other, Receipt.Booking));
        Assert.Null(other.Result);
        Assert.Null(other.Preview(history.Begin(), default));
        Assert.Equal(0, desk.Reader.Calls);
        Assert.Equal(1, desk.Rates.Read(desk.Policy.Scope)!.Revision);
        Assert.Equal(journal.Contents, desk.Audit.Capture(Tenant)!.Contents);
    }

    [Fact]
    public async Task DraftComparisonRequiresOneCompleteExactHistoryMatch()
    {
        var history = await OpenHistoryAsync();
        var pending = history.Begin();
        var byTime = history.ByTime;
        foreach (var query in new[] { history.ById with { Booking = Guid.NewGuid() },
                     byTime with { Start = byTime.Start!.Value.ToUniversalTime() },
                     byTime with { Court = Guid.NewGuid() }, byTime with { Start = byTime.Start!.Value.AddMinutes(-1) } })
        {
            var other = new ServiceHistoryMatch(Context, query);
            Assert.True(history.Add(other, Receipt.Booking));
            Assert.Null(other.Preview(pending, default));
        }
        foreach (var key in new[] { PriceKey, "wrong-key" })
        {
            var duplicate = new ServiceHistoryMatch(Context, byTime);
            Assert.Null(duplicate.Preview(pending, default));
            Assert.True(history.Add(duplicate, Receipt.Booking));
            Assert.False(history.Add(duplicate, Guid.NewGuid(), key));
            Assert.Null(duplicate.Preview(pending, default));
        }
        var many = new ServiceHistoryMatch(Context, history.ById);
        Assert.True(history.Add(many, Receipt.Booking));
        for (int i = 1; i < ServiceHistoryMatch.Limit; i++) Assert.True(history.Add(many, Guid.NewGuid()));
        Assert.False(history.Add(many, Guid.NewGuid()));
        Assert.Null(many.Preview(pending, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalMidnightDuringBothReadsRespectsTheSameDayRuleWithoutChangingTheReceipt(bool sameDay)
    {
        var midnight = new DateTimeOffset(2044, 1, 15, 0, 0, 0, TimeSpan.FromHours(1)).ToUniversalTime();
        clock.Now = midnight.AddMinutes(-10);
        var history = await OpenHistoryAsync(expiresAt: midnight.AddMinutes(-5));
        var desk = history.Desk;
        Assert.True(desk.Editor.TryRefresh(desk.Policy with { Revision = 2, SameDay = sameDay }));
        var journal = desk.Audit.Capture(Tenant)!;
        clock.Now = midnight.AddTicks(-1);
        var draft = desk.Prepare();
        var pending = ServiceTariffPreview.Pending.Begin(Context, Venue, desk.Editor, desk.Owner, draft);
        Assert.NotNull(pending);
        var match = new ServiceHistoryMatch(Context, history.ByTime);
        desk.Reader.Wait = () => clock.Now = midnight;
        var tab = await desk.Preview(draft);
        Assert.Equal(1, desk.Reader.Calls);
        Assert.True(clock.Now < Start);
        Assert.True(history.Add(match, Receipt.Booking));
        var restored = match.Preview(pending, default);
        Assert.Equal(sameDay, tab is not null);
        Assert.Equal(sameDay, restored is not null);
        Assert.Equal(1400, match.Result!.MinorUnits);
        if (!sameDay)
        {
            Assert.Null(desk.Editor.Publish(desk.Owner, draft));
            Assert.True(desk.Editor.TryRefresh(desk.Policy with { Revision = 3, SameDay = true }));
            Assert.Null(match.Preview(pending, default));
        }
        var retry = history.Begin();
        var reread = new ServiceHistoryMatch(Context, history.ById);
        Assert.True(history.Add(reread, Receipt.Booking));
        var fresh = reread.Preview(retry, default);
        Assert.NotNull(fresh);
        Assert.Equal(match.Result, fresh.Receipt);
        Assert.Equal(1400, fresh.Rates.History.BookedMinorUnits);
        Assert.Equal(1950, fresh.Rates.Proposed.Amount!.MinorUnits);
        Assert.Equal(journal.Contents, desk.Audit.Capture(Tenant)!.Contents);
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("version")]
    [InlineData("slices")]
    [InlineData("authority")]
    [InlineData("revision")]
    [InlineData("session")]
    [InlineData("route")]
    [InlineData("start")]
    public async Task OrdinaryReceiptDoesNotAuthorizeADifferentDraftOrActor(string change)
    {
        var history = await OpenHistoryAsync(change);
        var pending = history.Begin();
        var desk = history.Desk;
        var actor = change switch
        {
            "session" => Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } },
            "route" => Context with { RegisteredPublicId = "fixture-other" },
            _ => Context
        };
        var match = new ServiceHistoryMatch(actor, history.ById);
        Assert.True(history.Add(match, Receipt.Booking));
        switch (change)
        {
            case "authority":
                Assert.True(desk.Editor.TryRefresh(desk.Policy with { Revision = 2, Editors = [] }));
                break;
            case "revision":
                Assert.NotNull(desk.Editor.Publish(desk.Owner, desk.Prepare(2700)));
                break;
            case "start": clock.Now = Start; break;
        }
        Assert.NotNull(match.Result);
        Assert.Null(match.Preview(pending, default));
    }

    [Fact]
    public async Task DraftHistoryDeniesOtherClubsAndStaleAuthorsBeforeReading()
    {
        var history = await OpenHistoryAsync();
        var desk = history.Desk;
        var draft = desk.Prepare();
        var other = Context with { Session = Context.Session with { Scope = new(Guid.NewGuid(), Account) } };
        Assert.Null(ServiceTariffPreview.Pending.Begin(other, Venue, desk.Editor, desk.Owner, draft));
        Assert.Null(ServiceTariffPreview.Pending.Begin(Context, Guid.NewGuid(), desk.Editor, desk.Owner, draft));
        var match = new ServiceHistoryMatch(other, history.ById);
        Assert.False(history.Add(match, Receipt.Booking));
        Assert.Null(match.Preview(history.Begin(), default));
        var original = new ServiceHistoryMatch(Context, history.ByTime);
        Assert.True(history.Add(original, Receipt.Booking));
        var pending = history.Begin();
        Assert.ThrowsAny<OperationCanceledException>(() => original.Preview(pending, new(true)));
        Assert.NotNull(original.Preview(pending, default));
        desk.Sessions.RevokeSession(Context.Session.SessionId);
        Assert.Null(original.Preview(pending, default));
        Assert.Null(ServiceTariffPreview.Pending.Begin(Context, Venue, desk.Editor, desk.Owner, draft));
    }
}

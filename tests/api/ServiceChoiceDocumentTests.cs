using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private sealed class TabReader(SubmittedServiceChoice expected, PricedConfirmationResult result) : IServiceSelectionLookup
    {
        internal Action? Wait;
        internal int Calls;
        internal SubmittedServiceChoice Read;

        public ValueTask<PricedConfirmationResult> LookupSelectionAsync(VerifiedVenueCalendarContext context,
            SubmittedServiceChoice choice, CancellationToken ct)
        {
            Calls++;
            Read = choice;
            Wait?.Invoke();
            return ValueTask.FromResult(context == Context && choice == expected &&
                choice.Displayed.MatchesDisplay(expected.Selection.Start, expected.Displayed.Window.End) ? result : default);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheExactTabSelectionWithCurrentAuthorityCanReturnABooking(bool repeated)
    {
        source.RepeatedHour = repeated;
        var (_, claim, price) = await StoredAsync();
        var request = new SubmittedServiceChoice(First with { Start = claim.Window.Start }, PriceKey, claim);
        var document = ServiceChoiceDocument.Encode(request);
        Assert.NotNull(document);
        Assert.Contains("\"coach\":null", document);
        Assert.DoesNotContain(Context.Session.SessionId.ToString(), document);
        Assert.DoesNotContain(Tenant.ToString(), document);
        Assert.DoesNotContain(Account.ToString(), document);
        var matched = PricedConfirmationResult.Match(Observed(ConfirmBookingPhase.Reconciled), price, claim);
        var reader = new TabReader(request, matched);
        Assert.Equal("{\"booking\":\"" + Receipt.Booking + "\",\"choice\":" + document + "}",
            await ServiceChoiceDocument.CheckAsync(reader, Context, document, default));
        Assert.Null(await ServiceChoiceDocument.CheckAsync(reader, Context with
            { Session = Context.Session with { Scope = new(Guid.NewGuid(), Account) } }, document, default));
        Assert.Null(await ServiceChoiceDocument.CheckAsync(reader, Context,
            document.Replace(PriceKey, "another"), default));
        Assert.Null(await ServiceChoiceDocument.CheckAsync(reader, Context,
            document.Replace(claim.QuoteId.ToString(), Guid.NewGuid().ToString()), default));
        Assert.Null(await ServiceChoiceDocument.CheckAsync(new TabReader(request, default), Context, document, default));
        using var cancel = new CancellationTokenSource();
        reader.Wait = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ServiceChoiceDocument.CheckAsync(reader, Context, document, cancel.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ServiceChoiceDocument.CheckAsync(reader, Context, document, cancel.Token).AsTask());
        Assert.Equal(5, reader.Calls);
    }

    [Fact]
    public async Task TabDocumentPreservesLongTotalsMicrosecondsAndRepeatedHourWithoutRounding()
    {
        var start = new DateTimeOffset(2044, 10, 30, 2, 15, 0, TimeSpan.FromHours(2)).AddTicks(1234560);
        var end = start.AddHours(1).ToOffset(TimeSpan.FromHours(1));
        var request = new SubmittedServiceChoice(First with { Start = start, Coach = Guid.NewGuid() },
            new string('_', 64), new(Guid.NewGuid(), new(start, end), "XXX", long.MaxValue));
        var document = ServiceChoiceDocument.Encode(request);
        Assert.NotNull(document);
        Assert.Contains("\"start\":\"2044-10-30T02:15:00.1234560+02:00\"", document);
        Assert.Contains("\"end\":\"2044-10-30T02:15:00.1234560+01:00\"", document);
        Assert.Contains("\"minorUnits\":\"9223372036854775807\"", document);
        var reader = new TabReader(request, default);
        Assert.Null(await ServiceChoiceDocument.CheckAsync(reader, Context, document, default));
        Assert.Equal(1, reader.Calls);
        Assert.Equal(request, reader.Read);
        Assert.True(reader.Read.Displayed.MatchesDisplay(start, end));
        Assert.Null(ServiceChoiceDocument.Encode(default));
        Assert.Null(ServiceChoiceDocument.Encode(request with { Key = " " }));
    }

    [Fact]
    public async Task DamagedOrExtendedTabDocumentsStopBeforeAnyRead()
    {
        var (_, claim, _) = await StoredAsync();
        var request = new SubmittedServiceChoice(First with { Start = claim.Window.Start }, PriceKey, claim);
        var data = ServiceChoiceDocument.Encode(request)!;
        var reader = new TabReader(request, default);
        string?[] damaged =
        [
            null, "", "null", "[]", data + " ", new string('x', 641), data[..^1],
            data.Replace("\"format\":1", "\"format\":2"), data.Replace("\"format\":1", "\"format\":1,\"format\":1"),
            data.Replace("\"coach\":null,", ""), data.Replace("\"coach\":null", "\"coach\":null,\"before\":0"),
            data.Replace("\"coach\":null", "\"coach\":null,\"session\":null"),
            data.Replace("\"coach\":null", "\"coach\":\"" + Court + "\""),
            data.Replace("\"minutes\":60", "\"minutes\":59"), data.Replace("\"minutes\":60", "\"minutes\":6e1"),
            data.Replace("\"1400\"", "1400"), data.Replace("\"1400\"", "\"01400\""),
            data.Replace("\"1400\"", "\"9223372036854775808\""), data.Replace("\"1400\"", "null"),
            data.Replace("\"start\":\"", "\"start\":\"bad"), data.Replace(".0000000", ".0000001"),
            data.Replace(PriceKey, "invalid key"), data.Replace(Venue.ToString(), Guid.Empty.ToString())
        ];
        foreach (var item in damaged)
        {
            Assert.NotEqual(data, item);
            Assert.Null(await ServiceChoiceDocument.CheckAsync(reader, Context, item, default));
        }
        Assert.Equal(0, reader.Calls);
    }
}

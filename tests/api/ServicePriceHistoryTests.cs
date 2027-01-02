using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private const string PriceKey = "fixture-original-confirmation";
    private static readonly ConfirmBookingReceipt Receipt = new(Guid.NewGuid(), Guid.NewGuid(), Venue);

    // Deliberately too permissive to make an independent mismatch in the price visible.
    private sealed class Lookup : IBookingConfirmationLookup
    {
        internal ConfirmBookingReceipt Confirmed = Receipt;
        internal ConfirmBookingPhase Phase = ConfirmBookingPhase.Reconciled;
        internal Action? Wait;
        internal int Calls;

        public ValueTask<ConfirmationLookupResult> LookupAsync(VerifiedVenueCalendarContext context,
            ConfirmBookingCommand original, CancellationToken cancellation)
        {
            Calls++;
            Wait?.Invoke();
            return ValueTask.FromResult(ConfirmationLookupResult.From(
                new(new(ConfirmBookingStatus.Confirmed, Confirmed), Phase), original.Venue));
        }
    }

    private async Task<(PreparedServicePrice Price, ServiceStartView View)> PrepareAsync(ServicePriceTerms terms,
        DateTimeOffset? expiresAt = null, DateTimeOffset? startsAt = null)
    {
        var book = Book(terms);
        var expiry = expiresAt ?? Deadline;
        var selection = First with { Start = startsAt ?? Start };
        var page = await book.SearchAsync(Context, selection, 3, 30, terms, expiry, default);
        var view = page![0];
        clock.Now = expiry.AddTicks(-1);
        var price = await book.PreparePriceAsync(Context, selection with { Start = view.Start }, terms,
            Claim(view), PriceKey, default);
        Assert.NotNull(price);
        Assert.True(book.TryPublishTariff(terms.Scope.Tariff, 1, null));
        return (price, view);
    }

    // Frozen v1 bytes. This path has no live book, original clock, tariff or application instance.
    [Fact]
    public async Task HistoryCanReadAPreviousInstallationWithoutTodaysTariff()
    {
        const string payload =
            "{\"format\":1,\"tenant\":\"41000000-0000-0000-0000-000000000001\",\"subject\":\"41000000-0000-0000-0000-000000000002\",\"venue\":\"41000000-0000-0000-0000-000000000003\"" +
            ",\"plan\":\"41000000-0000-0000-0000-000000000004\",\"tariff\":\"41000000-0000-0000-0000-000000000005\"" +
            ",\"quote\":\"41000000-0000-0000-0000-000000000006\"" +
            ",\"service\":{\"serviceId\":\"41000000-0000-0000-0000-000000000007\",\"versionId\":\"41000000-0000-0000-0000-000000000008\"}" +
            ",\"publication\":1,\"court\":{\"id\":\"41000000-0000-0000-0000-000000000009\",\"before\":300,\"after\":600}" +
            ",\"coach\":{\"id\":\"41000000-0000-0000-0000-000000000010\",\"before\":120,\"after\":180}" +
            ",\"start\":644720544000000000,\"end\":644720580000000000,\"zone\":\"Europe/Berlin\",\"startOffsetSeconds\":3600,\"endOffsetSeconds\":3600" +
            ",\"issued\":644720436000000000,\"checked\":644720472000000000,\"expires\":644720508000000000" +
            ",\"currency\":\"XXX\",\"base\":1200,\"discount\":200,\"total\":1000" +
            ",\"rates\":[{\"from\":644720544000000000,\"to\":644720580000000000,\"perHour\":1200}]}";
        const string checksum = "9849845F1186BBAE1A4A9B1B76019ADD16CDD9920EC0996EC27A00C49F31F1DA";
        static Guid Id(int n) => Guid.Parse($"41000000-0000-0000-0000-{n:D12}");
        var context = new VerifiedVenueCalendarContext("fixture-a", new(Guid.NewGuid(), new(Id(1), Id(2))));
        var calendar = BookingServiceTimes.Parse($$$"""
            [{"tenant":"{{{Id(1)}}}","venue":"{{{Id(3)}}}","service":"{{{Id(7)}}}","version":"{{{Id(8)}}}",
              "scheduleRevision":5,"from":"2044-01-01T00:00:00Z","minutes":[60],"range":null,
              "court":{"beforeSeconds":300,"afterSeconds":600},"coach":{"beforeSeconds":120,"afterSeconds":180}}]
            """);
        var request = new BookingSelectionRequest(Id(3), new(Id(7), Id(8)), Id(9), Id(10), Start, 60);
        var receipt = Receipt with { Venue = Id(3) };
        var lookup = new ServiceConfirmationLookup(calendar!, new Lookup { Confirmed = receipt });
        var result = await lookup.ReadPriceAsync(context, request, PriceKey, new(receipt, checksum), payload, default);
        Assert.NotNull(result);
        Assert.Equal(1000, result.MinorUnits);
        Assert.Equal(200, result.DiscountMinorUnits);
        Assert.Equal(1, result.Publication);
        Assert.Equal(9, result.Start.Hour);
        Assert.Equal(Id(6), result.QuoteId);
        Assert.Null(await lookup.ReadPriceAsync(context, request with { Coach = Id(11) }, PriceKey,
            new(receipt, checksum), payload, default));
    }

    [Fact]
    public async Task StoredPriceRequiresBothTheOriginalReceiptAndTheExactDocument()
    {
        var (stored, _) = await PrepareAsync(Terms());
        var command = ServiceBooking.Command(stored.Source.Offer.Window, First.Service, PriceKey);
        var priced = command with { PriceChecksum = stored.Checksum };
        var receipt = priced.Fingerprint();
        var history = PreparedServicePrice.FromReceipt(Context, command, receipt, stored.Checksum, stored.Payload);
        Assert.NotNull(history);
        Assert.Equal(stored.Source.Offer.Price.Id, history.QuoteId);
        Assert.Equal(history.QuoteId,
            PreparedServicePrice.FromReceipt(Context, priced, receipt, stored.Checksum, stored.Payload)?.QuoteId);
        Assert.Null(PreparedServicePrice.FromReceipt(Context, command, command.Fingerprint(), stored.Checksum, stored.Payload));
        Assert.Null(PreparedServicePrice.FromReceipt(Context, command, receipt, stored.Checksum, stored.Payload + " "));
        Assert.Null(PreparedServicePrice.FromReceipt(Context, command, receipt, new string('A', 64), stored.Payload));
        Assert.Null(PreparedServicePrice.FromReceipt(Context, command with { PriceChecksum = new string('A', 64) },
            receipt, stored.Checksum, stored.Payload));
        Assert.Null(PreparedServicePrice.FromReceipt(Context, command with { End = command.End.AddTicks(10) },
            receipt, stored.Checksum, stored.Payload));
        var foreign = Context with { Session = Context.Session with { Scope = new(Guid.NewGuid(), Context.Session.Scope.AccountId) } };
        Assert.Null(PreparedServicePrice.FromReceipt(foreign, command, receipt, stored.Checksum, stored.Payload));
        Assert.Null(PreparedServicePrice.FromReceipt(Context, command with { Key = "another" },
            receipt, stored.Checksum, stored.Payload));
    }

    [Fact]
    public async Task HistorySurvivesExpiryNewSessionAndPublicationWithoutReopeningAnOffer()
    {
        var terms = Terms();
        source.RepeatedHour = true;
        var (stored, view) = await PrepareAsync(terms);
        Assert.DoesNotContain(Context.Session.SessionId.ToString(), stored.Payload);
        Assert.DoesNotContain(PriceKey, stored.Payload);
        clock.Now = Deadline.AddDays(1);
        var next = Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } };
        var newer = BookingServiceTimes.Parse(Manifest.Replace("Revision\":1", "Revision\":2"))!;
        var lookup = new ServiceConfirmationLookup(newer, new Lookup());
        var history = await lookup.ReadPriceAsync(next, First, PriceKey, new(Receipt, stored.Checksum),
            Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(stored.Payload)), default);
        Assert.NotNull(history);
        Assert.Equal(1, history.Publication);
        Assert.Equal(terms.Version.Id, history.TariffVersionId);
        Assert.Equal(terms.Scope.Tariff.PlanId, history.PlanId);
        Assert.Equal(view.QuoteId, history.QuoteId);
        Assert.True(view.Start.EqualsExact(history.Start));
        Assert.True(view.End.EqualsExact(history.End));
        Assert.NotEqual(history.Start.Offset, history.End.Offset);
        Assert.Equal(Deadline.AddTicks(-1), history.CheckedAt);
        Assert.Equal(Deadline, history.ExpiresAt);
        Assert.Equal(1500, history.BaseMinorUnits);
        Assert.Equal(100, history.DiscountMinorUnits);
        Assert.Equal(1400, history.MinorUnits);
        Assert.Equal(2, history.Slices.Count);
        Assert.Equal(history.End, history.Slices[^1].Window.End);
        Assert.Equal(1, source.Checks);
        Assert.Null(await Book(terms).CheckAsync(next, First with { Start = view.Start }, terms, Claim(view), default));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1500)]
    public async Task HistoryDistinguishesAbsentZeroAndFullDiscount(int? discount)
    {
        var terms = Terms() with { Discount = discount is int d ? new("XXX", d) : null };
        var (stored, _) = await PrepareAsync(terms);
        var history = await new ServiceConfirmationLookup(calendar, new Lookup())
            .ReadPriceAsync(Context, First, PriceKey, new(Receipt, stored.Checksum), stored.Payload, default);
        Assert.NotNull(history);
        Assert.Equal((long?)discount, history.DiscountMinorUnits);
        Assert.Equal(1500 - (discount ?? 0), history.MinorUnits);
    }

    [Fact]
    public async Task HistoryRequiresMatchingOperatorIntentKeyAndCurrentReceipt()
    {
        var terms = Terms();
        var (stored, _) = await PrepareAsync(terms);
        var reader = new Lookup();
        var lookup = new ServiceConfirmationLookup(calendar, reader);
        var reference = new ServicePriceReference(Receipt, stored.Checksum);
        Assert.Null(await lookup.ReadPriceAsync(Context, First, "other", reference, stored.Payload, default));
        Assert.Null(await lookup.ReadPriceAsync(Context, First, PriceKey, reference, null, default));
        Assert.Null(await lookup.ReadPriceAsync(Context, First, PriceKey, reference, new string('x', 65537), default));
        Assert.Null(await lookup.ReadPriceAsync(Context, First, PriceKey, reference,
            stored.Payload.Replace("1200", "1800"), default));
        Assert.Equal(0, reader.Calls);
        var another = Context with { Session = Context.Session with { Scope = new(Tenant, Guid.NewGuid()) } };
        Assert.Null(await lookup.ReadPriceAsync(another, First, PriceKey, reference, stored.Payload, default));
        Assert.Null(await lookup.ReadPriceAsync(Context, First with { Court = Guid.NewGuid() },
            PriceKey, reference, stored.Payload, default));
        Assert.Null(await lookup.ReadPriceAsync(Context, First with { Start = Start.AddMinutes(1) },
            PriceKey, reference, stored.Payload, default));
        var different = Receipt with { Snapshot = Guid.NewGuid() };
        Assert.Null(await lookup.ReadPriceAsync(Context, First, PriceKey, new(different, stored.Checksum), stored.Payload, default));
        foreach (var phase in new[] { ConfirmBookingPhase.NoAccess, ConfirmBookingPhase.PostWriteAccessDenied,
                     ConfirmBookingPhase.MissingReceipt, ConfirmBookingPhase.ReceiptMismatch, ConfirmBookingPhase.UnknownCommit })
        {
            reader.Phase = phase;
            Assert.Null(await lookup.ReadPriceAsync(Context, First, PriceKey, reference, stored.Payload, default));
        }
        reader.Phase = ConfirmBookingPhase.Reconciled;
        using var cts = new CancellationTokenSource();
        reader.Wait = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lookup.ReadPriceAsync(Context, First, PriceKey, reference, stored.Payload, cts.Token).AsTask());
    }

    [Fact]
    public async Task HistoryValidatesEvenAnInternallyConsistentChecksum()
    {
        var (stored, _) = await PrepareAsync(Terms());
        var lookup = new ServiceConfirmationLookup(calendar, new Lookup());
        async Task Reject(string payload)
        {
            var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"service-price:v1\n{PriceKey}\n{payload}")));
            Assert.Null(await lookup.ReadPriceAsync(Context, First, PriceKey, new(Receipt, checksum), payload, default));
        }
        await Reject(stored.Payload[..^1]);
        await Reject(stored.Payload.Insert(1, "\"format\":1,"));
        await Reject(stored.Payload.Insert(1, "\"extra\":0,"));
        Action<JsonNode>[] changes = [
            d => d["format"] = 2, d => d["publication"] = 0, d => d["checked"] = Deadline.UtcTicks,
            d => d["checked"] = 1, d => d["expires"] = long.MaxValue, d => d["issued"] = -1,
            d => d["currency"] = "xxx", d => d["total"] = 1500, d => d["base"] = 1600,
            d => d["discount"] = -1, d => d["discount"] = null, d => d["quote"] = Guid.Empty,
            d => d["startOffsetSeconds"] = 45, d => d["endOffsetSeconds"] = 60000,
            d => d["court"]!["before"] = 301, d => d["service"]!["versionId"] = Guid.NewGuid(),
            d => d["rates"]![0] = null, d => d["rates"]![0]!["from"] = Start.AddTicks(-1).UtcTicks,
            d => d["rates"]![0]!["to"] = Start.AddMinutes(30).AddTicks(-1).UtcTicks,
            d => d["rates"]![1]!["from"] = Start.AddMinutes(30).AddTicks(-1).UtcTicks,
            d => d["rates"]![1]!["to"] = long.MaxValue, d => d["rates"]![0]!["perHour"] = -1
        ];
        foreach (var change in changes)
        {
            var data = JsonNode.Parse(stored.Payload)!;
            change(data);
            await Reject(data.ToJsonString());
        }
    }

    [Fact]
    public async Task HistoryComparesExactBytesEvenForEqualTotalAndSameWindow()
    {
        var (stored, _) = await PrepareAsync(Terms());
        var data = JsonNode.Parse(stored.Payload)!;
        data["rates"]![0]!["perHour"] = 1800;
        data["rates"]![1]!["perHour"] = 1200;
        Assert.Null(await new ServiceConfirmationLookup(calendar, new Lookup()).ReadPriceAsync(Context, First,
            PriceKey, new(Receipt, stored.Checksum), data.ToJsonString(), default));
    }

    [Fact]
    public async Task HistoryHandlesMaximumSlicesAndAmount()
    {
        source.Indices = [0];
        var terms = Terms(discount: 0);
        var interval = TimeSpan.TicksPerHour / TariffVersion.MaxRates;
        var rates = Enumerable.Range(0, TariffVersion.MaxRates).Select(i =>
            new HourlyRate(new(Start.AddTicks(i * interval), Start.AddTicks((i + 1) * interval)), long.MaxValue));
        var tariff = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX", rates.ToArray());
        var (stored, _) = await PrepareAsync(terms with { Version = tariff! });
        var history = await new ServiceConfirmationLookup(calendar, new Lookup())
            .ReadPriceAsync(Context, First, PriceKey, new(Receipt, stored.Checksum), stored.Payload, default);
        Assert.NotNull(history);
        Assert.Equal(TariffVersion.MaxRates, history.Slices.Count);
        Assert.Equal(long.MaxValue, history.MinorUnits);
    }

    [Fact]
    public async Task CannotPrepareUnverifiedStaleOrUnavailablePrice()
    {
        var terms = Terms();
        var book = Book(terms);
        var view = (await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))![0];
        var choice = First with { Start = view.Start };
        var claim = Claim(view);
        Assert.Null(await book.PreparePriceAsync(Context, choice, terms, claim, "bad key", default));
        Assert.Null(await book.PreparePriceAsync(Context, choice, terms, claim with { MinorUnits = 1 }, PriceKey, default));
        source.Decision = AvailabilityDecision.Occupied;
        Assert.Null(await book.PreparePriceAsync(Context, choice, terms, claim, PriceKey, default));
        source.Decision = AvailabilityDecision.Eligible;
        source.Wait = () => clock.Now = Deadline;
        Assert.Null(await book.PreparePriceAsync(Context, choice, terms, claim, PriceKey, default));
    }
}

using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    // Match the D4 receipt rule for two reads with the same account, operation and key.
    private sealed class FirstIntent : IBookingConfirmationLookup
    {
        private byte[]? first;
        public ValueTask<ConfirmationLookupResult> LookupAsync(VerifiedVenueCalendarContext context,
            ConfirmBookingCommand original, CancellationToken cancellation)
        {
            var fingerprint = original.Fingerprint();
            first ??= fingerprint;
            return ValueTask.FromResult(ConfirmationLookupResult.From(first.SequenceEqual(fingerprint)
                ? new(new(ConfirmBookingStatus.Confirmed, Receipt), ConfirmBookingPhase.Reconciled)
                : new(new(ConfirmBookingStatus.Indeterminate), ConfirmBookingPhase.ReceiptMismatch), original.Venue));
        }
    }

    [Fact]
    public async Task OriginalReceiptRejectsAnotherValidPriceEvenWithItsOwnChecksum()
    {
        var (original, view) = await PrepareAsync(Terms());
        clock.Now = Deadline.AddMinutes(-5);
        var (other, second) = await PrepareAsync(Terms());
        Assert.NotEqual(view.QuoteId, second.QuoteId);
        Assert.Equal(view.MinorUnits, second.MinorUnits);
        var lookup = new ServiceConfirmationLookup(calendar, new FirstIntent());
        ValueTask<HistoricalServicePrice?> Read(PreparedServicePrice price) =>
            lookup.ReadPriceAsync(Context, First, PriceKey, new(Receipt, price.Checksum), price.Payload, default);
        Assert.Equal(view.QuoteId, (await Read(original))?.QuoteId);
        Assert.Null(await Read(other));
        Assert.Equal(view.QuoteId, (await Read(original))?.QuoteId);
    }

    private async Task<(ServiceOfferBook Book, BookingSelectionRequest Request, PreparedServicePrice Price)>
        ReadyAsync(ServicePriceTerms terms, ServiceOfferBook? shared = null)
    {
        var book = shared ?? Book(terms);
        var page = await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default);
        var view = page![0];
        var request = First with { Start = view.Start };
        var price = await book.PreparePriceAsync(Context, request, terms, Claim(view), PriceKey, default);
        Assert.NotNull(price);
        return (book, request, price);
    }

    [Fact]
    public async Task SelectionRequiresTheIssuingBookServiceAndOperator()
    {
        var terms = Terms();
        var (book, request, price) = await ReadyAsync(terms);
        ServiceOfferBook.PriceConfirmation? Begin(BookingSelectionRequest selection,
            VerifiedVenueCalendarContext? actor = null, ServiceOfferBook? issuer = null,
            BookingServiceTimes? rules = null, Source? reader = null, string key = PriceKey) =>
            ServiceOfferBook.PriceConfirmation.Begin(issuer ?? book, rules ?? calendar, reader ?? source,
                actor ?? Context, selection, key, price);

        var b = Context with { Session = Context.Session with { Scope = new(Guid.NewGuid(), Account) } };
        Assert.Null(Begin(request, actor: b));
        Assert.Null(Begin(request, actor: Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } }));
        Assert.Null(Begin(request, actor: Context with { RegisteredPublicId = "fixture-b" }));
        Assert.Null(Begin(request, issuer: Book(terms)));
        Assert.Null(Begin(request, rules: BookingServiceTimes.Parse(Manifest)));
        Assert.Null(Begin(request, reader: new Source()));
        Assert.Null(Begin(request, key: "another"));
        Assert.Null(Begin(request, key: "bad key"));
        Assert.Null(Begin(request with { Court = Guid.NewGuid() }));
        Assert.Null(Begin(request with { Coach = Guid.NewGuid() }));
        Assert.Null(Begin(request with { Start = Start }));
        Assert.Null(Begin(request with { Service = new(Service, Guid.NewGuid()) }));
        Assert.Null(Begin(request with { Minutes = 30 }));
        Assert.Null(Begin(request with { Venue = Guid.NewGuid() }));
        using var valid = Begin(request);
        Assert.NotNull(valid);
        Assert.True(valid.Current());
        Assert.Equal(price.Checksum, valid.Command.PriceChecksum);
        Assert.Equal(Context, valid.Context);
        valid.Dispose();
        Assert.False(valid.Current());
        Assert.False(valid.Seal());
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("backwards")]
    [InlineData("tariff")]
    [InlineData("pause")]
    [InlineData("schedule")]
    public async Task PriceMustStillBeCurrentAtTheLastCheck(string change)
    {
        var terms = Terms();
        var (book, request, price) = await ReadyAsync(terms);
        ServiceOfferBook.PriceConfirmation? Begin() =>
            ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source, Context, request, PriceKey, price);
        using var pending = Begin();
        Assert.NotNull(pending);
        Assert.True(pending.Current());
        // Only the final sample observes the change, after an earlier successful check.
        clock.OnSample = _ =>
        {
            clock.OnSample = null;
            if (change == "tariff")
            {
                var same = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX", terms.Version.Rates);
                Assert.NotNull(same);
                Assert.True(book.TryPublishTariff(terms.Scope.Tariff, 1, same));
            }
            if (change == "pause")
                Assert.True(book.TryPublishTariff(terms.Scope.Tariff, 1, null));
            if (change == "schedule")
                Assert.Equal(ServiceReload.Applied, calendar.TryReload(Manifest.Replace("Revision\":1", "Revision\":2")));
        };
        if (change == "expiry") clock.Now = Deadline;
        if (change == "backwards") clock.Now = price.CheckedAt.AddTicks(-1);
        Assert.False(pending.Seal());
        Assert.False(pending.Current());
        Assert.Null(Begin());
    }

    [Fact]
    public async Task ExpiryWhilePinningScheduleStillRollsBack()
    {
        var (book, request, price) = await ReadyAsync(Terms());
        using (var pending = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, price))
        {
            Assert.NotNull(pending);
            clock.Now = Deadline.AddTicks(-1);
            clock.Step = TimeSpan.FromTicks(1);
            Assert.False(pending.Seal());
        }
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(Manifest.Replace("Revision\":1", "Revision\":2")));
    }

    [Fact]
    public async Task CommitPinsOnlyItsPlanAndScheduleUntilBothAttemptsReturn()
    {
        var terms = Terms();
        var other = Terms();
        var book = Book(terms, other);
        var (_, request, price) = await ReadyAsync(terms, book);
        ServiceOfferBook.PriceConfirmation StartAttempt() =>
            ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source, Context, request, PriceKey, price)!;
        using var first = StartAttempt();
        using var second = StartAttempt();
        Assert.True(first.Seal());
        Assert.False(first.Seal());
        Assert.True(second.Seal());
        Assert.True(book.TryPublishTariff(other.Scope.Tariff, 1, null));
        var next = Manifest.Replace("Revision\":1", "Revision\":2");
        Assert.Equal(ServiceReload.InUse, calendar.TryReload(next));
        Assert.False(book.TryPublishTariff(terms.Scope.Tariff, 1, null));
        first.Dispose();
        first.Dispose();
        Assert.Equal(ServiceReload.InUse, calendar.TryReload(next));
        Assert.False(book.TryPublishTariff(terms.Scope.Tariff, 1, null));
        second.Dispose();
        Assert.True(book.TryPublishTariff(terms.Scope.Tariff, 1, null));
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(next));
    }

    [Fact]
    public async Task SealAndTariffPublicationCannotBothWin()
    {
        for (int i = 0; i < 32; i++)
        {
            var terms = Terms();
            var (book, request, price) = await ReadyAsync(terms);
            using var attempt = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source, Context,
                request, PriceKey, price);
            Assert.NotNull(attempt);
            var results = await Task.WhenAll(Task.Run(attempt.Seal),
                Task.Run(() => book.TryPublishTariff(terms.Scope.Tariff, 1, null)));
            Assert.NotEqual(results[0], results[1]);
            attempt.Dispose();
            Assert.Equal(results[0], book.TryPublishTariff(terms.Scope.Tariff, 1, null));
        }
    }

    [Fact]
    public async Task PricedIntentsPreserveV2AndRequireACanonicalDigest()
    {
        var (_, _, price) = await ReadyAsync(Terms());
        var window = price.Source.Offer.Window;
        var plain = ServiceBooking.Command(window, First.Service, PriceKey);
        var priced = plain with { PriceChecksum = price.Checksum };
        var frame = FormattableString.Invariant($"confirm_booking:v2\nService={Service:D}\nEdition={Version:D}\nVenue={Venue:D}\nCourt={Court:D}:300:600\nCoach=none\nFrom={Start.UtcTicks / 10}\nTo={Start.AddHours(1).UtcTicks / 10}\n");
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(frame)),
            plain.Fingerprint());
        Assert.True(priced.Valid);
        Assert.NotEqual(plain.Fingerprint(), priced.Fingerprint());
        Assert.Equal(priced.Fingerprint(), (priced with { ExpectedPublication = 77 }).Fingerprint());
        Assert.NotEqual(priced.Fingerprint(), (priced with { PriceChecksum = new string('A', 64) }).Fingerprint());
        Assert.False((priced with { Service = null, ExpectedPublication = null }).Valid);
        foreach (var invalid in new[] { "", new string('a', 64), new string('G', 64),
            new string('1', 63), new string('1', 65), new string('1', 63) + "\n" })
            Assert.False((priced with { PriceChecksum = invalid }).Valid);
    }
}

using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class PricedServiceStartsTests
{
    private static readonly Guid Tenant = Guid.NewGuid(), Venue = Guid.NewGuid(), Court = Guid.NewGuid(),
        Service = Guid.NewGuid(), Version = Guid.NewGuid(), Account = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2044, 1, 15, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Deadline = Start.AddHours(-1);
    private static readonly VerifiedVenueCalendarContext Context =
        new("fixture-a", new(Guid.NewGuid(), new(Tenant, Account)));
    private static readonly BookingSelectionRequest First = new(Venue, new(Service, Version), Court, null, Start, 60);
    private static readonly string Manifest = $$$"""
        [{"tenant":"{{{Tenant}}}","venue":"{{{Venue}}}","service":"{{{Service}}}","version":"{{{Version}}}",
          "scheduleRevision":1,"from":"2044-01-01T00:00:00Z","minutes":[60],"range":null,
          "court":{"beforeSeconds":300,"afterSeconds":600},"coach":null}]
        """;
    private readonly BookingServiceTimes calendar = BookingServiceTimes.Parse(Manifest)!;
    private readonly Source source = new();
    private readonly Clock clock = new();

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = Deadline.AddMinutes(-5);
        internal TimeSpan Step;
        internal Action<DateTimeOffset>? OnSample;
        public override DateTimeOffset GetUtcNow()
        {
            var value = Now;
            Now += Step;
            OnSample?.Invoke(value);
            return value;
        }
    }

    private sealed class Source : IServiceStartReader, IBookingAvailability
    {
        internal Action? Wait;
        internal int[] Indices = [0, 2];
        internal bool RepeatedHour;
        internal int Searches, Checks;
        internal AvailabilityDecision Decision = AvailabilityDecision.Eligible;

        public ValueTask<ServiceSlot[]?> ReadStartsAsync(VerifiedVenueCalendarContext context,
            ServiceStarts page, CancellationToken ct)
        {
            Interlocked.Increment(ref Searches);
            Wait?.Invoke();
            return ValueTask.FromResult<ServiceSlot[]?>(Indices.Select(i =>
                ServiceSlot.Project(page[i], "Europe/Berlin", RepeatedHour && i == 0 ? 7200 : 3600, 3600)!).ToArray());
        }

        public ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext context,
            BookingWindow window, CancellationToken ct)
        {
            Checks++;
            return ValueTask.FromResult(Decision);
        }
    }

    private static ServicePriceTerms Terms(int minutes = 120, int discount = 100, Guid? tenant = null)
    {
        var scope = new TariffScope(tenant ?? Tenant, Venue, Guid.NewGuid());
        var version = TariffVersion.Create(scope, Guid.NewGuid(), "XXX",
            [new(new(Start, Start.AddMinutes(30)), 1200),
             new(new(Start.AddMinutes(30), Start.AddMinutes(minutes)), 1800)]);
        return new(new(scope, Account), First.Service, Court, null, version!, new("XXX", discount));
    }

    private ValueTask<ServicePriceOffer.PricedStart[]?> Issue(ServicePriceTerms terms, CancellationToken ct = default) =>
        new ServicePriceOffer.StartReader(calendar, source, clock)
            .IssueAsync(Context, First, 3, 30, terms, Deadline, ct);

    [Fact]
    public async Task OneReadForAllStartsAndSeparateQuotesForPlayOnly()
    {
        var results = await Issue(Terms());
        Assert.NotNull(results);
        Assert.Equal(1, source.Searches);
        Assert.Equal(0, source.Checks);
        Assert.Equal(new long[] { 1400, 1700 }, results.Select(x => x.Offer.Price.MinorUnits));
        Assert.NotEqual(results[0].Offer.Price.Id, results[1].Offer.Price.Id);
        Assert.All(results, item =>
        {
            Assert.Equal(Deadline, item.Offer.Price.ExpiresAt);
            Assert.Equal(clock.Now, item.Offer.Price.IssuedAt);
            Assert.Equal(TimeSpan.FromHours(1), item.Slot.Start.Offset);
            Assert.Equal(new ScheduleWindow(item.Slot.Start, item.Slot.End), item.Offer.Price.Window);
        });
    }

    [Fact]
    public async Task MissingRateOrExcessDiscountCannotLeavePartialQuotes()
    {
        Assert.Null(await Issue(Terms(minutes: 119)));
        Assert.Null(await Issue(Terms(discount: 1501)));
        var free = await Issue(Terms(discount: 1500));
        Assert.Equal(0, free![0].Offer.Price.MinorUnits);
        source.Indices = [];
        Assert.Empty((await Issue(Terms()))!);
    }

    [Fact]
    public async Task RequiresExactLocalOccurrenceAndFreshAvailabilityForTheChosenQuote()
    {
        var terms = Terms();
        var results = (await Issue(terms))!;
        var item = results[1];
        var chosen = First with { Start = item.Slot.Start };
        var reader = new ServicePriceOffer.Reader(calendar, source, clock);
        var price = item.Offer.Price;
        var claim = new QuoteClaim(price.Id, price.Window, price.Currency, price.MinorUnits);
        Assert.Null(await item.CheckAsync(reader, Context, chosen with { Start = chosen.Start.ToUniversalTime() },
            terms, claim, default));
        Assert.Null(await item.CheckAsync(reader, Context, chosen, terms,
            claim with { QuoteId = results[0].Offer.Price.Id }, default));
        Assert.Equal(0, source.Checks);
        Assert.Same(item.Offer, await item.CheckAsync(reader, Context, chosen, terms, claim, default));
        source.Decision = AvailabilityDecision.Occupied;
        Assert.Null(await item.CheckAsync(reader, Context, chosen, terms, claim, default));
        Assert.Equal(2, source.Checks);
    }

    [Fact]
    public async Task RejectsOtherClubSubjectOrResourceBeforeReading()
    {
        var terms = Terms();
        var other = terms.Scope.Tariff with { TenantId = Guid.NewGuid() };
        var rates = TariffVersion.Create(other, terms.Version.Id, "XXX", terms.Version.Rates);
        Assert.Null(await Issue(terms with { Scope = new(other, Account), Version = rates! }));
        Assert.Null(await Issue(terms with { Scope = terms.Scope with { SubjectId = Guid.NewGuid() } }));
        Assert.Null(await Issue(terms with { Court = Guid.NewGuid() }));
        Assert.Null(await Issue(terms with { Coach = Guid.NewGuid() }));
        Assert.Equal(0, source.Searches);
    }

    [Fact]
    public async Task WaitOrCalculationCannotExtendTheAbsoluteDeadline()
    {
        source.Wait = () => clock.Now = Deadline;
        Assert.Null(await Issue(Terms()));
        source.Wait = null;
        clock.Now = Deadline.AddSeconds(-2);
        clock.Step = TimeSpan.FromSeconds(1);
        Assert.Null(await Issue(Terms()));
        Assert.Equal(2, source.Searches);
    }

    [Fact]
    public async Task ReloadDuringSearchRemovesEvenUnchangedPriceAndEmptyAnswers()
    {
        source.Wait = () => Assert.Equal(ServiceReload.Applied,
            calendar.TryReload(Manifest.Replace("Revision\":1", "Revision\":2")));
        Assert.Null(await Issue(Terms()));
        source.Indices = [];
        source.Wait = () => Assert.Equal(ServiceReload.Applied,
            calendar.TryReload(Manifest.Replace("Revision\":1", "Revision\":3")));
        Assert.Null(await Issue(Terms()));
    }

    [Fact]
    public async Task RejectsDuplicateOrReorderedStartsAndLateCancellation()
    {
        source.Indices = [0, 0];
        Assert.Null(await Issue(Terms()));
        source.Indices = [2, 0];
        Assert.Null(await Issue(Terms()));
        using var cancelled = new CancellationTokenSource();
        source.Wait = cancelled.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Issue(Terms(), cancelled.Token).AsTask());
    }

    private static QuoteClaim Claim(ServiceStartView view) =>
        new(view.QuoteId, new(view.Start, view.End), view.Currency, view.MinorUnits);

    private ServiceOfferBook Book() => new(calendar, source, source, clock);

    [Fact]
    public async Task OnlyTheOriginalSessionAndOriginalTermsCanRecheckASelection()
    {
        var book = Book();
        var terms = Terms();
        var page = (await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))!;
        var view = page[0];
        var selected = First with { Start = view.Start };
        var claim = Claim(view);
        page[0] = default; // Mutating the display copy cannot mutate the stored price.
        var otherClub = Context with { Session = Context.Session with { Scope = new(Guid.NewGuid(), Account) } };
        var otherSession = Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } };
        foreach (var other in new[] { otherClub, otherSession, Context with { RegisteredPublicId = "fixture-b" } })
            Assert.Null(await book.CheckAsync(other, selected, terms, claim, default));
        Assert.Null(await Book().CheckAsync(Context, selected, terms, claim, default));
        Assert.Null(await book.CheckAsync(Context, selected, Terms(), claim, default));
        Assert.Null(await book.CheckAsync(Context, selected, terms, claim with { MinorUnits = 0 }, default));
        Assert.Null(await book.CheckAsync(Context, selected, terms, claim with
            { Window = new(view.Start, view.End.ToUniversalTime()) }, default));
        Assert.Equal(0, source.Checks);
        var original = await book.CheckAsync(Context, selected, terms, claim, default);
        Assert.NotNull(original);
        Assert.Equal(view.QuoteId, original.Price.Id);
        Assert.Same(original, await book.CheckAsync(Context, selected, terms, claim, default));
        source.Decision = AvailabilityDecision.Unavailable;
        Assert.Null(await book.CheckAsync(Context, selected, terms, claim, default));
        Assert.Equal(3, source.Checks);
    }

    [Fact]
    public async Task TwoEqualLocalTimesAtTheSamePriceStillRequireDistinctSelections()
    {
        var instant = new DateTimeOffset(2044, 10, 30, 0, 30, 0, TimeSpan.Zero);
        var first = First with { Start = instant };
        source.RepeatedHour = true;
        var book = Book();
        var terms = Terms();
        terms = terms with { Version = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX",
            [new(new(instant, instant.AddHours(2)), 1800)])! };
        var page = (await book.SearchAsync(Context, first, 3, 30, terms, Deadline, default))!;
        Assert.Equal(page[0].Start.DateTime, page[1].Start.DateTime);
        Assert.NotEqual(page[0].Start.Offset, page[1].Start.Offset);
        Assert.Equal(page[0].MinorUnits, page[1].MinorUnits);
        for (int i = 0; i < 2; i++)
        {
            var selected = first with { Start = page[i].Start };
            Assert.Null(await book.CheckAsync(Context, selected, terms, Claim(page[1-i]), default));
            Assert.NotNull(await book.CheckAsync(Context, selected, terms, Claim(page[i]), default));
        }
    }

    [Fact]
    public async Task AFullAccountCannotEvictLiveOffersOrSavePartOfAPage()
    {
        var book = Book();
        var terms = Terms();
        var first = (await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))![0];
        source.Indices = [0, 1, 2];
        for (int i = 0; i < 127; i++)
            Assert.NotNull(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        var secondSession = Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } };
        Assert.Null(await book.SearchAsync(secondSession, First, 3, 30, terms, Deadline, default));
        source.Indices = [0];
        Assert.Single((await book.SearchAsync(Context, First, 1, 30, terms, Deadline, default))!);
        var selected = First with { Start = first.Start };
        Assert.NotNull(await book.CheckAsync(Context, selected, terms, Claim(first), default));
        clock.Now = Deadline;
        Assert.Null(await book.CheckAsync(Context, selected, terms, Claim(first), default));
        Assert.NotNull(await book.SearchAsync(Context, First, 1, 30, terms, Deadline.AddMinutes(1), default));
        clock.Now = Deadline.AddMinutes(-1);
        Assert.Null(await book.CheckAsync(Context, selected, terms, Claim(first), default));
    }

    [Fact]
    public async Task NewPublicationFreesTheAccountLimitAcrossSessionsButNotAnotherClubsOffers()
    {
        var otherTenant = Guid.NewGuid();
        var other = Context with { Session = Context.Session with { Scope = new(otherTenant, Account) } };
        var second = Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } };
        var otherManifest = Manifest.Replace(Tenant.ToString(), otherTenant.ToString());
        string Both(string first) => first[..^1] + "," + otherManifest[1..];
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(Both(Manifest)));
        var book = Book();
        var terms = Terms();
        var otherTerms = Terms(tenant: otherTenant);
        var control = (await book.SearchAsync(other, First, 3, 30, otherTerms, Deadline, default))![0];
        source.Indices = [0, 1, 2];
        var old = (await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))![0];
        for (int i = 1; i < 128; i++)
            Assert.NotNull(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.Null(await book.SearchAsync(second, First, 3, 30, terms, Deadline, default));
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(Both(Manifest.Replace("Revision\":1", "Revision\":2"))));

        // No time elapsed. The previous edition can never be selected again.
        var fresh = await book.SearchAsync(second, First, 3, 30, terms, Deadline, default);
        Assert.NotNull(fresh);
        Assert.Equal(3, fresh.Length);
        Assert.NotEqual(old.QuoteId, fresh[0].QuoteId);
        var selection = First with { Start = old.Start };
        Assert.Null(await book.CheckAsync(Context, selection, terms, Claim(old), default));
        Assert.Null(await book.CheckAsync(Context, selection, terms, Claim(fresh[0]), default));
        Assert.NotNull(await book.CheckAsync(second, selection, terms, Claim(fresh[0]), default));
        Assert.NotNull(await book.CheckAsync(other, selection, otherTerms, Claim(control), default));
        Assert.Equal(2, source.Checks);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ReloadAtFinalBookSampleRejectsSearchAndSelection(bool recheck, bool empty)
    {
        var book = Book();
        var terms = Terms();
        var view = (await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))![0];
        if (empty) source.Indices = [];
        // Advance the publication only at the book's clock sample under the lock,
        // after the reader has already validated its answer against the old schedule.
        var reloadAt = clock.Now.AddSeconds(3);
        clock.Step = TimeSpan.FromSeconds(1);
        bool applied = false;
        clock.OnSample = instant =>
        {
            if (instant != reloadAt) return;
            Assert.Equal(ServiceReload.Applied, calendar.TryReload(Manifest.Replace("Revision\":1", "Revision\":2")));
            applied = true;
        };
        if (recheck)
            Assert.Null(await book.CheckAsync(Context, First with { Start = view.Start }, terms, Claim(view), default));
        else
            Assert.Null(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.True(applied);
    }

    [Fact]
    public async Task ParallelReadersCannotPublishMoreThanTheAccountLimit()
    {
        var book = Book();
        var terms = Terms();
        source.Indices = [0, 1, 2];
        var replies = await Task.WhenAll(Enumerable.Range(0, 140).Select(_ => Task.Run(async () =>
            await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))));
        var accepted = replies.OfType<ServiceStartView[]>().ToArray();
        Assert.Equal(128, accepted.Length);
        Assert.Equal(384, accepted.SelectMany(a => a).Select(v => v.QuoteId).Distinct().Count());
    }
}

using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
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
        internal Func<BookingWindow, ServiceSlot>? Project;
        internal int Searches, Checks;
        internal AvailabilityDecision Decision = AvailabilityDecision.Eligible;

        public ValueTask<ServiceSlot[]?> ReadStartsAsync(VerifiedVenueCalendarContext context,
            ServiceStarts page, CancellationToken ct)
        {
            Interlocked.Increment(ref Searches);
            Wait?.Invoke();
            return ValueTask.FromResult<ServiceSlot[]?>(Indices.Select(i => Project?.Invoke(page[i]) ??
                ServiceSlot.Project(page[i], "Europe/Berlin", RepeatedHour && i == 0 ? 7200 : 3600, 3600)!).ToArray());
        }

        public ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext context,
            BookingWindow window, CancellationToken ct)
        {
            Checks++;
            Wait?.Invoke();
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
    public async Task MixedDurationsAreIndividuallyPricedAndOnlyTheChosenEndCanBeConfirmed()
    {
        var flexible = BookingServiceTimes.Parse(Manifest.Replace("[60]", "[30,60,90]"))!;
        var terms = Terms();
        var book = new ServiceOfferBook(flexible, source, source, clock, [terms.Version]);
        source.Indices = [0, 1, 2, 3, 5];
        var search = new ServiceStartSearch(First, 2, 30, [90, 30]);
        var rows = await book.SearchAsync(Context, search, terms, Deadline, default);
        Assert.NotNull(rows);
        Assert.Equal(1, source.Searches);
        Assert.Equal(0, source.Checks);
        Assert.Equal(new long[] { 500, 1400, 2300, 800, 2600 }, rows.Select(x => x.MinorUnits));
        Assert.Equal(5, rows.Select(x => x.QuoteId).Distinct().Count());
        var chosen = First with { Start = rows[0].Start, Minutes = 30 };
        Assert.Null(await book.CheckAsync(Context, chosen, terms, Claim(rows[1]), default));
        Assert.Null(await book.CheckAsync(Context, chosen, terms,
            Claim(rows[0]) with { QuoteId = rows[1].QuoteId }, default));
        Assert.Equal(0, source.Checks);
        Assert.NotNull(await book.CheckAsync(Context, chosen, terms, Claim(rows[0]), default));
        Assert.NotNull(await book.CheckAsync(Context, chosen with { Minutes = 90 }, terms, Claim(rows[2]), default));
        Assert.Equal(2, source.Checks);
    }

    [Fact]
    public async Task NoPartialPriceListForAnInvalidDurationRateGapOrOutOfOrderResponse()
    {
        var flexible = BookingServiceTimes.Parse(Manifest.Replace("[60]", "[30,60,90]"))!;
        var reader = new ServicePriceOffer.StartReader(flexible, source, clock);
        var search = new ServiceStartSearch(First, 1, 15, [30, 90]);
        Assert.Null(await reader.IssueAsync(Context, search with { AdditionalMinutes = [75] }, Terms(), Deadline, default));
        Assert.Equal(0, source.Searches);
        source.Indices = [0, 1, 2];
        Assert.Null(await reader.IssueAsync(Context, search, Terms(minutes: 89), Deadline, default));
        Assert.Null(await reader.IssueAsync(Context, search, Terms(discount: 601), Deadline, default));
        foreach (var indices in new int[][] { [0, 0], [1, 0], [2, 1, 0] })
        {
            source.Indices = indices;
            Assert.Null(await reader.IssueAsync(Context, search, Terms(), Deadline, default));
        }
        source.Indices = [];
        source.Wait = () => Assert.Equal(ServiceReload.Applied, flexible.TryReload(
            Manifest.Replace("[60]", "[30,60,90]").Replace("\"scheduleRevision\":1", "\"scheduleRevision\":2")));
        Assert.Null(await reader.IssueAsync(Context, search, Terms(), Deadline, default));
    }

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

    private ServiceOfferBook Book(params ServicePriceTerms[] plans) =>
        new(calendar, source, source, clock, plans.Select(p => p.Version).ToArray());

    [Fact]
    public async Task StaffBreakdownRequiresTheVerifiedDiscountedOfferAndAFreeSlotThroughTheLastWait()
    {
        var terms = Terms();
        var plan = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1, new(First, 3, 30, []), terms);
        var read = new ServiceLessonRead(Book(terms), clock, _ => plan);
        var page = await read.ReadAsync(Context, Venue, JsonSerializer.SerializeToElement(Array.Empty<int>()), default);
        Assert.NotNull(page);
        Assert.Null(page.Calculation);
        Assert.False(JsonSerializer.SerializeToElement(page, JsonSerializerOptions.Web).TryGetProperty("calculation", out _));
        var option = page.Options[0];
        Assert.Equal("1400", option.MinorUnits);
        var claim = JsonSerializer.SerializeToElement(new object[] {
            option.Quote, option.Start, option.End, option.Minutes, option.MinorUnits
        });
        var result = await read.ReadAsync(Context, Venue, claim, default);
        Assert.NotNull(result);
        Assert.Equal(option, Assert.Single(result.Options));
        var calculation = Assert.IsType<ServiceLessonRead.Breakdown>(result.Calculation);
        Assert.Equal("1500", calculation.BasePrice);
        Assert.Equal("100", calculation.Discount);
        Assert.Equal(["1200", "1800"], calculation.Parts.Select(p => p.HourlyRate));
        Assert.All(calculation.Parts, p => Assert.Equal("18000000000", p.DurationTicks));

        var other = Context with { Session = new(Guid.NewGuid(), Context.Session.Scope) };
        Assert.Null(await read.ReadAsync(other, Venue, claim, default));
        Assert.Null(await read.ReadAsync(Context, Guid.NewGuid(), claim, default));
        source.Decision = AvailabilityDecision.Occupied;
        Assert.Null(await read.ReadAsync(Context, Venue, claim, default));
        source.Decision = AvailabilityDecision.Eligible;
        source.Wait = () => clock.Now = Deadline;
        Assert.Null(await read.ReadAsync(Context, Venue, claim, default));
        Assert.Equal(Deadline, clock.Now);
        Assert.Null(await read.ReadAsync(Context, Venue, claim, default));
    }

    [Fact]
    public async Task OnlyTheOriginalSessionAndOriginalTermsCanRecheckASelection()
    {
        var terms = Terms();
        var book = Book(terms);
        var page = (await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))!;
        var view = page[0];
        var selected = First with { Start = view.Start };
        var claim = Claim(view);
        page[0] = default; // Mutating the display copy cannot mutate the stored price.
        var otherClub = Context with { Session = Context.Session with { Scope = new(Guid.NewGuid(), Account) } };
        var otherSession = Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } };
        foreach (var other in new[] { otherClub, otherSession, Context with { RegisteredPublicId = "fixture-b" } })
            Assert.Null(await book.CheckAsync(other, selected, terms, claim, default));
        Assert.Null(await Book(terms).CheckAsync(Context, selected, terms, claim, default));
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
    public async Task RepeatedLocalEndAndEqualPriceDoNotMakeTwoDurationsInterchangeable()
    {
        var instant = new DateTimeOffset(2044, 10, 30, 0, 15, 0, TimeSpan.Zero);
        var first = First with { Start = instant, Minutes = 90 };
        var flexible = BookingServiceTimes.Parse(Manifest.Replace("[60]", "[30,90]"))!;
        var terms = Terms();
        var edge = instant.AddMinutes(30);
        terms = terms with { Version = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX",
            [new(new(instant, edge), 1200), new(new(edge, instant.AddMinutes(90)), 0)])! };
        var book = new ServiceOfferBook(flexible, source, source, clock, [terms.Version]);
        source.Indices = [0, 1];
        source.Project = game => ServiceSlot.Project(game, "Europe/Berlin", 7200, game.End == edge ? 7200 : 3600)!;
        var rows = await book.SearchAsync(Context, new(first, 1, 1, [30]), terms, Deadline, default);
        Assert.NotNull(rows);
        Assert.Equal(new[] { 30, 90 }, rows.Select(r => r.Minutes));
        Assert.True(rows[0].Start.EqualsExact(rows[1].Start));
        Assert.Equal(rows[0].End.DateTime, rows[1].End.DateTime);
        Assert.NotEqual(rows[0].End.Offset, rows[1].End.Offset);
        Assert.Equal(rows[0].MinorUnits, rows[1].MinorUnits);
        for (int i = 0; i < 2; i++)
        {
            var selection = first with { Start = rows[i].Start, Minutes = rows[i].Minutes };
            Assert.NotNull(await book.CheckAsync(Context, selection, terms, Claim(rows[i]), default));
            Assert.Null(await book.CheckAsync(Context, selection, terms, Claim(rows[1 - i]), default));
            Assert.Null(await book.CheckAsync(Context, selection, terms,
                Claim(rows[i]) with { Window = new(rows[i].Start, rows[1 - i].End) }, default));
        }
    }

    [Fact]
    public async Task TwoEqualLocalTimesAtTheSamePriceStillRequireDistinctSelections()
    {
        var instant = new DateTimeOffset(2044, 10, 30, 0, 30, 0, TimeSpan.Zero);
        var first = First with { Start = instant };
        source.RepeatedHour = true;
        var terms = Terms();
        terms = terms with { Version = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX",
            [new(new(instant, instant.AddHours(2)), 1800)])! };
        var book = Book(terms);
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
        var terms = Terms();
        var book = Book(terms);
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
        var terms = Terms();
        var otherTerms = Terms(tenant: otherTenant);
        var book = Book(terms, otherTerms);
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
        var terms = Terms();
        var book = Book(terms);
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RepricingDuringAvailabilityRejectsOldResponses(bool recheck, bool empty)
    {
        var terms = Terms();
        var replacement = terms with { Version = TariffVersion.Create(terms.Scope.Tariff, Guid.NewGuid(), "XXX",
            [new(new(Start, Start.AddMinutes(30)), 1800),
             new(new(Start.AddMinutes(30), Start.AddMinutes(120)), 1200)])! };
        var book = Book(terms);
        var original = (await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))![0];
        var selected = First with { Start = original.Start };
        if (empty) source.Indices = [];
        var current = terms;
        source.Wait = () =>
        {
            Assert.True(book.TryPublishTariff(terms.Scope.Tariff, 1, replacement.Version));
            current = replacement;
        };
        object? result = recheck
            ? await book.CheckAsync(Context, selected, current, Claim(original), default)
            : await book.SearchAsync(Context, First, 3, 30, current, Deadline, default);
        Assert.Same(replacement, current);
        Assert.Null(result);
        source.Wait = null;
        source.Indices = [0];
        var fresh = Assert.Single((await book.SearchAsync(Context, First, 1, 1, current, Deadline, default))!);
        Assert.Equal(original.MinorUnits, fresh.MinorUnits);
        Assert.NotEqual(original.QuoteId, fresh.QuoteId);
        Assert.NotNull(await book.CheckAsync(Context, selected, current, Claim(fresh), default));
        Assert.Null(await book.CheckAsync(Context, selected, terms, Claim(original), default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TariffSuspensionAtFinalClockSampleCannotLeakAPrice(bool recheck)
    {
        var terms = Terms();
        var book = Book(terms);
        var view = (await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))![0];
        var changeAt = clock.Now.AddSeconds(3);
        clock.Step = TimeSpan.FromSeconds(1);
        bool applied = false;
        clock.OnSample = instant =>
        {
            if (instant == changeAt)
                applied = book.TryPublishTariff(terms.Scope.Tariff, 1, null);
        };
        if (recheck)
            Assert.Null(await book.CheckAsync(Context, First with { Start = view.Start }, terms, Claim(view), default));
        else
            Assert.Null(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.True(applied);
    }

    [Fact]
    public async Task RepricingIsScopedAndSuspensionCannotReviveAnOldSelection()
    {
        var tenantB = Guid.NewGuid();
        var venueB = Guid.NewGuid();
        string Extra(Guid tenant, Guid venue) =>
            Manifest[1..^1].Replace(Tenant.ToString(), tenant.ToString()).Replace(Venue.ToString(), venue.ToString());
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(
            $"[{Extra(Tenant, Venue)},{Extra(tenantB, Venue)},{Extra(Tenant, venueB)}]"));
        var initial = Terms();
        var scope = initial.Scope.Tariff;
        // The same version ID is valid in a different club, venue or plan.
        ServicePriceTerms Clone(TariffScope key) => initial with
        {
            Scope = new(key, Account),
            Version = TariffVersion.Create(key, initial.Version.Id, "XXX", initial.Version.Rates)!
        };
        var alternatives = new[]
        {
            Clone(scope with { TenantId = tenantB }), Clone(scope with { VenueId = venueB }),
            Clone(scope with { PlanId = Guid.NewGuid() })
        };
        var book = Book([initial, .. alternatives]);
        source.Indices = [0];
        var controls = new List<(VerifiedVenueCalendarContext Who, BookingSelectionRequest What,
            ServicePriceTerms Terms, ServiceStartView View)>();
        foreach (var terms in alternatives.Prepend(initial))
        {
            var key = terms.Scope.Tariff;
            var who = Context with { Session = Context.Session with { Scope = new(key.TenantId, Account) } };
            var what = First with { Venue = key.VenueId };
            var view = Assert.Single((await book.SearchAsync(who, what, 1, 1, terms, Deadline, default))!);
            controls.Add((who, what with { Start = view.Start }, terms, view));
        }

        Assert.False(book.TryPublishTariff(scope, 1, alternatives[0].Version));
        Assert.False(book.TryPublishTariff(scope, 2, null));
        Assert.False(book.TryPublishTariff(scope with { PlanId = Guid.NewGuid() }, 1, null));
        Assert.NotNull(await book.CheckAsync(Context, controls[0].What, initial, Claim(controls[0].View), default));
        Assert.True(book.TryPublishTariff(scope, 1, null));
        Assert.Null(await book.SearchAsync(Context, First, 1, 1, initial, Deadline, default));
        Assert.False(book.TryPublishTariff(scope, 2, null));
        Assert.False(book.TryPublishTariff(scope, 2, initial.Version));
        var next = initial with { Version = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", initial.Version.Rates)! };
        Assert.True(book.TryPublishTariff(scope, 2, next.Version));
        Assert.Null(await book.CheckAsync(Context, controls[0].What, next, Claim(controls[0].View), default));
        Assert.NotNull(await book.SearchAsync(Context, First, 1, 1, next, Deadline, default));
        foreach (var (who, what, terms, view) in controls.Skip(1))
            Assert.Equal(view.QuoteId, (await book.CheckAsync(who, what, terms, Claim(view), default))?.Price.Id);
    }

    [Fact]
    public async Task ReusedIdsAndUnpublishedPlansDoNotReachAvailability()
    {
        var terms = Terms();
        var book = Book(terms);
        var key = terms.Scope.Tariff;
        var id = terms.Version.Id;
        var changed = TariffVersion.Create(key, id, "XXX",
            [.. terms.Version.Rates, new(new(Start.AddDays(1), Start.AddDays(2)), 1234)])!;
        Assert.False(book.TryPublishTariff(key, 1, changed));
        foreach (var candidate in new[] { terms with { Version = changed }, Terms(),
                     terms with { Version = TariffVersion.Create(key, id, "YYY", terms.Version.Rates)! } })
            Assert.Null(await book.SearchAsync(Context, First, 3, 30, candidate, Deadline, default));
        Assert.Equal(0, source.Searches);
        var equivalent = terms with { Version = TariffVersion.Create(key, id, "XXX", terms.Version.Rates)! };
        Assert.NotNull(await book.SearchAsync(Context, First, 3, 30, equivalent, Deadline, default));
        Assert.Equal(1, source.Searches);
    }

    [Fact]
    public async Task OnlyOneConcurrentPublisherCanReplaceAPlan()
    {
        var terms = Terms();
        var book = Book(terms);
        var scope = terms.Scope.Tariff;
        var versions = Enumerable.Range(1, 8).Select(i =>
            TariffVersion.Create(scope, Guid.NewGuid(), "XXX", [new(new(Start, Start.AddHours(2)), 1200 + i)])!)
            .ToArray();
        var updates = await Task.WhenAll(versions.Select(version =>
            Task.Run(() => book.TryPublishTariff(scope, 1, version))));
        Assert.Single(updates, ok => ok);
        source.Indices = [0];
        for (int i = 0; i < versions.Length; i++)
        {
            var page = await book.SearchAsync(Context, First, 1, 1, terms with { Version = versions[i] },
                Deadline, default);
            if (updates[i])
                Assert.Equal(1101 + i, Assert.Single(page!).MinorUnits);
            else
                Assert.Null(page);
        }
        Assert.Equal(1, source.Searches);
        Assert.True(book.TryPublishTariff(scope, 2, versions[Array.IndexOf(updates, false)]));
    }

    [Fact]
    public async Task ParallelReadersCannotPublishMoreThanTheAccountLimit()
    {
        var terms = Terms();
        var book = Book(terms);
        source.Indices = [0, 1, 2];
        var replies = await Task.WhenAll(Enumerable.Range(0, 140).Select(_ => Task.Run(async () =>
            await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default))));
        var accepted = replies.OfType<ServiceStartView[]>().ToArray();
        Assert.Equal(128, accepted.Length);
        Assert.Equal(384, accepted.SelectMany(a => a).Select(v => v.QuoteId).Distinct().Count());
    }

    [Fact]
    public async Task ReclaimOnlySupersededPricesAtClubAndProcessLimits()
    {
        var clubs = new[] { Tenant, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var users = new[] { Account, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var manifests = clubs.Select(id => Manifest.Replace(Tenant.ToString(), id.ToString())).ToArray();
        string History() => "[" + string.Join(",", manifests.Select(m => m[1..^1])) + "]";
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(History()));
        VerifiedVenueCalendarContext Who(int club, int user) => Context with
        {
            Session = Context.Session with { Scope = new(clubs[club], users[user]) }
        };
        var prices = clubs.Select(c => Terms(minutes: 150, tenant: c)).ToArray();
        var book = Book(prices);
        ServicePriceTerms Price(int club, int user) => prices[club] with
        {
            Scope = prices[club].Scope with { SubjectId = users[user] }
        };
        ValueTask<ServiceStartView[]?> Search(int club, int user) =>
            book.SearchAsync(Who(club, user), First, 64, 1, Price(club, user), Deadline, default);
        ValueTask<ServicePriceOffer?> Check(int club, int user, ServiceStartView v) =>
            book.CheckAsync(Who(club, user), First with { Start = v.Start }, Price(club, user), Claim(v), default);

        var controls = new List<(int Club, int User, ServiceStartView View)>();
        for (int c = 0; c < 4; c++)
        {
            source.Indices = Enumerable.Range(0, 64).ToArray();
            for (int page = 0; page < 15; page++)
            {
                var issued = await Search(c, page % 4);
                Assert.NotNull(issued);
                Assert.Equal(64, issued.Length);
                controls.Add((c, page % 4, issued[^1]));
            }
            source.Indices = Enumerable.Range(0, 63).ToArray();
            Assert.Equal(63, (await Search(c, 3))!.Length);
            // 1023 in this club, 4095 in the process for the final club.
            source.Indices = [0, 1];
            Assert.Null(await Search(c, 0));
            source.Indices = [0];
            var last = Assert.Single((await Search(c, 0))!);
            controls.Add((c, 0, last));
            Assert.Null(await Search(c, 0));
        }

        Assert.Null(await Search(4, 0)); // Empty club cannot displace any live prices.
        foreach (var (c, u, v) in controls)
            Assert.Equal(v.QuoteId, (await Check(c, u, v))?.Price.Id);

        manifests[0] = manifests[0].Replace("Revision\":1", "Revision\":2");
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(History()));
        source.Indices = Enumerable.Range(0, 64).ToArray();
        var pages = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Task.Run(async () => await Search(4, i % 4))));
        var accepted = pages.OfType<ServiceStartView[]>().ToArray();
        Assert.Equal(16, accepted.Length);
        Assert.All(accepted, page => Assert.Equal(64, page.Length));
        Assert.Equal(1024, accepted.SelectMany(page => page).Select(v => v.QuoteId).Distinct().Count());
        for (int i = 0; i < pages.Length; i++)
            if (pages[i] is { } page)
                Assert.Equal(page[0].QuoteId, (await Check(4, i % 4, page[0]))?.Price.Id);
        foreach (var (c, u, v) in controls)
            if (c == 0)
                Assert.Null(await Check(c, u, v));
            else
                Assert.Equal(v.QuoteId, (await Check(c, u, v))?.Price.Id);
        source.Indices = [0];
        Assert.Null(await Search(0, 0));
    }
}

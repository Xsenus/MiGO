using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ServicePriceOfferTests
{
    private static readonly Guid Tenant = Guid.NewGuid(), Site = Guid.NewGuid(), Operator = Guid.NewGuid(),
        Court = Guid.NewGuid(), Coach = Guid.NewGuid(), Lesson = Guid.NewGuid(), Edition = Guid.NewGuid(),
        Plan = Guid.NewGuid(), Revision = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2044, 1, 15, 16, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Deadline = Start.AddHours(-2);
    private static readonly VerifiedVenueCalendarContext Context =
        new("fixture-a", new(Guid.NewGuid(), new(Tenant, Operator)));
    private static readonly BookingSelectionRequest Choice = new(Site, new(Lesson, Edition), Court, Coach, Start, 60);

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = Deadline.AddMinutes(-1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Availability : IBookingAvailability
    {
        internal AvailabilityDecision Decision { get; set; } = AvailabilityDecision.Eligible;
        internal Action? Wait { get; set; }
        internal List<BookingWindow> Seen { get; } = [];

        public ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext context,
            BookingWindow window, CancellationToken cancellation)
        {
            Seen.Add(window);
            Wait?.Invoke();
            return ValueTask.FromResult(Decision);
        }
    }

    private readonly Clock clock = new();
    private readonly Availability gate = new();

    private ServicePriceOffer.Reader Reader(Guid? edition = null, int padding = 300, bool coach = true)
    {
        string pad = coach ? """{"beforeSeconds":120,"afterSeconds":180}""" : "null";
        var config = BookingServiceTimes.Parse($$$"""
          [{"tenant":"{{{Tenant}}}","venue":"{{{Site}}}","service":"{{{Lesson}}}",
            "version":"{{{edition ?? Edition}}}","scheduleRevision":1,"from":"2044-01-01T00:00:00Z","minutes":[30,60],"range":null,
            "court":{"beforeSeconds":{{{padding}}},"afterSeconds":600},"coach":{{{pad}}}}]
          """);
        return new(config!, gate, clock);
    }

    private static ServicePriceTerms Terms(long first = 1200, long last = 1800, Guid? version = null,
        string currency = "XXX")
    {
        var scope = new TariffScope(Tenant, Site, Plan);
        var tariff = TariffVersion.Create(scope, version ?? Revision, currency,
            [new(new(Start, Start.AddMinutes(30)), first), new(new(Start.AddMinutes(30), Start.AddHours(1)), last)]);
        return new(new(scope, Operator), Choice.Service, Court, Coach, tariff!);
    }

    private static QuoteClaim Claim(ServicePriceOffer offer) =>
        new(offer.Price.Id, offer.Price.Window, offer.Price.Currency, offer.Price.MinorUnits);

    private async Task<ServicePriceOffer> Issue() =>
        Assert.IsType<ServicePriceOffer>(await Reader().IssueAsync(Context, Choice, Terms(), Deadline, default));

    [Fact]
    public async Task AcrossRatesOnlyPlayIsPricedAndBothPaddedResourcesAreCheckedAgain()
    {
        var saved = await Issue();
        var claim = Claim(saved);
        Assert.Equal(1500, claim.MinorUnits);
        Assert.Equal(2, saved.Price.BasePrice.Slices.Count);
        Assert.Equal(new ScheduleWindow(Start, Start.AddHours(1)), claim.Window);
        Assert.Equal(Deadline, saved.Price.ExpiresAt);
        Assert.Equal(clock.Now, saved.Price.IssuedAt);
        Assert.Same(saved, await Reader().CheckAsync(Context,
            Choice with { Start = Start.ToOffset(TimeSpan.FromHours(4)) }, Terms(), saved, claim, default));
        Assert.Equal(2, gate.Seen.Count);
        Assert.All(gate.Seen, w =>
        {
            Assert.Equal(saved.Window, w);
            Assert.Equal(new ConfirmResource(Court, 300, 600), w.Court);
            Assert.Equal(new ConfirmResource(Coach, 120, 180), w.Coach);
        });
    }

    [Fact]
    public async Task AnotherResourceVersionDurationOrBufferCannotReuseThePrice()
    {
        var saved = await Issue();
        var reader = Reader();
        var changed = new BookingServiceVersion(Lesson, Guid.NewGuid());
        var terms = Terms();
        var court = Guid.NewGuid();
        var coach = Guid.NewGuid();
        foreach (var (source, selection, current) in new[]
        {
            (reader, Choice with { Court = court }, terms with { Court = court }),
            (reader, Choice with { Coach = coach }, terms with { Coach = coach }),
            (reader, Choice with { Minutes = 30 }, terms),
            (Reader(padding:301), Choice, terms),
            (Reader(changed.VersionId), Choice with { Service = changed }, terms with { Service = changed }),
            (Reader(coach:false), Choice with { Coach = null }, terms with { Coach = null })
        })
            Assert.Null(await source.CheckAsync(Context, selection, current, saved, Claim(saved), default));
        Assert.Single(gate.Seen);
    }

    [Fact]
    public async Task WrongClubSiteAccountPlanAndUnboundTermsNeverReachOccupancy()
    {
        var reader = Reader();
        var terms = Terms();
        var saved = await Issue();
        foreach (var edited in new ServicePriceTerms?[]
        {
            null, terms with { Court = Coach }, terms with { Coach = null }, terms with { Service = default },
            terms with { Scope = new(terms.Scope.Tariff, Guid.NewGuid()) },
            terms with { Scope = new(terms.Scope.Tariff with { TenantId = Guid.NewGuid() }, Operator) },
            terms with { Scope = new(terms.Scope.Tariff with { VenueId = Guid.NewGuid() }, Operator) },
            terms with { Scope = new(terms.Scope.Tariff with { PlanId = Guid.NewGuid() }, Operator) }
        })
        {
            Assert.Null(await reader.IssueAsync(Context, Choice, edited, Deadline, default));
            Assert.Null(await reader.CheckAsync(Context, Choice, edited, saved, Claim(saved), default));
        }
        var other = Context with { Session = Context.Session with { Scope = new(Tenant, Guid.NewGuid()) } };
        Assert.Null(await reader.CheckAsync(other, Choice, terms with { Scope = new(terms.Scope.Tariff,
            other.Session.Scope.AccountId) }, saved, Claim(saved), default));
        Assert.Single(gate.Seen);
    }

    [Fact]
    public async Task EqualTotalCannotHideChangedRatesOrDiscountAndOriginalRemainsUnchanged()
    {
        var saved = await Issue();
        var reader = Reader();
        foreach (var changed in new[]
        {
            Terms(1800, 1200), Terms(version:Guid.NewGuid()), Terms(currency:"YYY"),
            Terms(1300, 1900) with { Discount = new("XXX", 100) }
        })
            Assert.Null(await reader.CheckAsync(Context, Choice, changed, saved, Claim(saved), default));
        var claim = Claim(saved);
        foreach (var wrong in new[] { claim with { QuoteId = Guid.NewGuid() }, claim with { MinorUnits = 1499 },
            claim with { Currency = "xxx" }, claim with { Window = new(Start, Start.AddMinutes(59)) } })
            Assert.Null(await reader.CheckAsync(Context, Choice, Terms(), saved, wrong, default));
        Assert.Single(gate.Seen);
        Assert.Equal(1500, saved.Price.MinorUnits);
        Assert.Equal(1200, saved.Price.BasePrice.Slices[0].MinorUnitsPerHour);
        Assert.Same(saved, await reader.CheckAsync(Context, Choice, Terms(), saved, claim, default));
    }

    [Fact]
    public async Task ReusingAVersionForDifferentRatesOutsideTheGameRequiresANewSelection()
    {
        var terms = Terms();
        var extra = new HourlyRate(new(Start.AddHours(1), Start.AddHours(2)), 2400);
        ServicePriceTerms WithExtra(HourlyRate rate) => terms with
        {
            Version = TariffVersion.Create(terms.Scope.Tariff, Revision, "XXX", [.. terms.Version.Rates, rate])!
        };
        var saved = await Reader().IssueAsync(Context, Choice, WithExtra(extra), Deadline, default);
        Assert.NotNull(saved);
        Assert.Equal(2, saved.Price.BasePrice.Slices.Count);
        Assert.Null(await Reader().CheckAsync(Context, Choice, terms, saved, Claim(saved), default));
        Assert.Null(await Reader().CheckAsync(Context, Choice, WithExtra(extra with { MinorUnitsPerHour = 2401 }),
            saved, Claim(saved), default));
        Assert.Single(gate.Seen);
        var same = WithExtra(extra);
        Assert.NotSame(same.Version, saved.Tariff);
        Assert.Same(saved, await Reader().CheckAsync(Context, Choice, same, saved, Claim(saved), default));
    }

    [Fact]
    public async Task IssueAndClaimExpireAtTheBoundaryAfterWaiting()
    {
        var reader = Reader();
        var saved = await Issue();
        gate.Wait = () => clock.Now = Deadline;
        Assert.Null(await reader.CheckAsync(Context, Choice, Terms(), saved, Claim(saved), default));
        clock.Now = Deadline.AddTicks(-1);
        Assert.Null(await reader.IssueAsync(Context, Choice, Terms(), Deadline, default));
        Assert.Equal(3, gate.Seen.Count);
        clock.Now = saved.Price.IssuedAt.AddTicks(-1);
        Assert.Null(await reader.CheckAsync(Context, Choice, Terms(), saved, Claim(saved), default));
        Assert.Equal(3, gate.Seen.Count);
    }

    [Fact]
    public async Task DeniedOrBusyNeverReturnsAPriceAndCancellationPropagates()
    {
        var saved = await Issue();
        var reader = Reader();
        foreach (var decision in Enum.GetValues<AvailabilityDecision>().Where(x => x != AvailabilityDecision.Eligible))
        {
            gate.Decision = decision;
            Assert.Null(await reader.IssueAsync(Context, Choice, Terms(), Deadline, default));
            Assert.Null(await reader.CheckAsync(Context, Choice, Terms(), saved, Claim(saved), default));
        }
        gate.Decision = AvailabilityDecision.Eligible;
        using var cts = new CancellationTokenSource();
        gate.Wait = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reader.CheckAsync(Context, Choice, Terms(), saved, Claim(saved), cts.Token).AsTask());
    }

    [Fact]
    public async Task CourtAloneCanUseAnExplicitDiscountButMissingRateNeverBecomesFree()
    {
        var reader = Reader(coach:false);
        var solo = Choice with { Coach = null };
        var terms = Terms() with { Coach = null, Discount = new("XXX", 100) };
        var saved = Assert.IsType<ServicePriceOffer>(await reader.IssueAsync(Context, solo, terms, Deadline, default));
        Assert.Equal(1400, saved.Price.MinorUnits);
        Assert.Same(saved, await reader.CheckAsync(Context, solo, terms, saved, Claim(saved), default));
        Assert.Null(await reader.IssueAsync(Context, solo with { Start = Start.AddMinutes(1) }, terms, Deadline, default));
        Assert.Null(await reader.IssueAsync(Context, solo, terms with { Discount = new("XXX", 1501) }, Deadline, default));
    }
}

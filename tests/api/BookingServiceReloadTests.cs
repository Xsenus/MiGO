using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class BookingServiceReloadTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), Venue = Guid.NewGuid(), Other = Guid.NewGuid(),
        Service = Guid.NewGuid(), Initial = Guid.NewGuid(), Next = Guid.NewGuid(), Last = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2044, 1, 15, 8, 0, 0, TimeSpan.Zero);
    private static readonly VerifiedVenueCalendarContext First =
        new("fixture-a", new(Guid.NewGuid(), new(A, Guid.NewGuid())));
    private static readonly VerifiedVenueCalendarContext Second =
        new("fixture-b", new(Guid.NewGuid(), new(B, First.Session.Scope.AccountId)));
    private static readonly BookingSelectionRequest Choice =
        new(Venue, new(Service, Initial), Guid.NewGuid(), Guid.NewGuid(), Start, 45);
    private static readonly BookingSelectionRequest Updated = Choice with { Service = new(Service, Next) };

    private static string Rule(Guid? tenant = null, Guid? site = null, Guid? version = null,
        string from = "2044-01-01T00:00:00Z", string minutes = "[45,90]", int buffer = 300,
        string coach = """{"beforeSeconds":120,"afterSeconds":75}""") => $$$"""
        {"tenant":"{{{tenant ?? A}}}","venue":"{{{site ?? Venue}}}","service":"{{{Service}}}",
         "version":"{{{version ?? Initial}}}","scheduleRevision":1,"from":"{{{from}}}","minutes":{{{minutes}}},"range":null,
         "court":{"beforeSeconds":{{{buffer}}},"afterSeconds":600},"coach":{{{coach}}}}
        """;
    private static string Change(Guid? tenant = null, Guid? site = null, Guid? version = null,
        string from = "2044-01-15T11:00:00+03:00") => Rule(tenant, site, version ?? Next, from, "[45,60]");
    private static string Config(params string[] rules) => "[" + string.Join(",", rules) + "]";
    private static string Published(long revision, params string[] rules) => string.Join(",", rules)
        .Replace("\"scheduleRevision\":1,", $"\"scheduleRevision\":{revision},");
    private static BookingServiceTimes Calendar(params string[] rules) => BookingServiceTimes.Parse(Config(rules))!;

    [Fact]
    public void FullHistoryIsImmutableAcrossReorderingAndAppend()
    {
        var calendar = Calendar(Rule(), Rule(B));
        var old = calendar.Current(First, Choice);
        var same = Rule(minutes:"[90,45]", from:"2044-01-01T03:00:00+03:00");
        Assert.Equal(ServiceReload.Unchanged, calendar.TryReload(Config(Rule(B), same)));
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(Config(Published(2, Change(), same), Rule(B), Rule(site:Other))));
        var rebound = old!.Value with { ExpectedPublication = 2 };
        Assert.Equal(rebound, calendar.Historical(First, Choice));
        Assert.Null(calendar.Current(First, Choice));
        Assert.Equal(rebound, calendar.Current(First, Updated));
        Assert.Equal(old, calendar.Current(Second, Choice));
        Assert.NotNull(calendar.Current(First, Choice with { Venue = Other }));
        Assert.NotNull(calendar.Current(First, Choice with { Start = Start.AddTicks(-10) }));
        Assert.Null(calendar.Current(First, Updated with { Start = Start.AddTicks(-10) }));
    }

    [Fact]
    public void MalformedTruncatedOrRewrittenEditionLeavesBothClubsUntouched()
    {
        var calendar = Calendar(Rule(), Rule(B), Change());
        foreach (var invalid in new[] { null, "{}", Config(Rule(), Rule(B), Change(), Change()), Config(Rule(buffer:-1)) })
            Assert.Equal(ServiceReload.Invalid, calendar.TryReload(invalid));
        foreach (var bad in new[]
        {
            Config(Rule(), Change()), Config(Rule(B), Rule()), Config(Rule(B), Rule(buffer:301), Change()),
            Config(Rule(B), Rule(minutes:"[45]"), Change()), Config(Rule(B), Rule(coach:"null"), Change()),
            Config(Rule(B), Rule(version:Last), Change()), Config(Rule(B), Rule(), Change(from:"2044-01-15T08:01:00Z")),
            Config(Rule(B), Rule(), Change(), Change(version:Last, from:"2044-01-10T00:00:00Z")),
            Config(Rule(B), Change(B), Rule(buffer:900), Change())
        })
            Assert.Equal(ServiceReload.HistoryChanged, calendar.TryReload(bad));
        Assert.NotNull(calendar.Historical(First, Choice));
        Assert.NotNull(calendar.Current(First, Updated));
        Assert.NotNull(calendar.Current(Second, Choice));
        Assert.Null(calendar.Current(Second, Updated));
    }

    [Fact]
    public void PendingConfirmationsBlockOnlyRelevantEditionsUntilTheLastOneFinishes()
    {
        var calendar = Calendar(Rule(), Rule(B), Rule(site:Other));
        using var left = calendar.BeginConfirmation(First, Choice);
        using var right = calendar.BeginConfirmation(First, Choice);
        Assert.NotNull(left);
        Assert.NotNull(right);
        var all = Config(Published(2, Rule(), Rule(B), Rule(site:Other), Change(B), Change(site:Other), Change()));
        Assert.Equal(ServiceReload.InUse, calendar.TryReload(all));
        Assert.NotNull(calendar.Current(Second, Choice));
        Assert.Equal(ServiceReload.Applied,
            calendar.TryReload(Config(Rule(), Published(2, Rule(B), Rule(site:Other), Change(B), Change(site:Other)))));
        Assert.NotNull(calendar.Current(Second, Updated));
        Assert.NotNull(calendar.Current(First, Updated with { Venue = Other }));
        left.Dispose();
        left.Dispose();
        Assert.Equal(ServiceReload.InUse, calendar.TryReload(all));
        right.Dispose();
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(all));
        Assert.Null(calendar.BeginConfirmation(First, Choice));
        Assert.Null(calendar.BeginConfirmation(default, Updated));
    }

    [Fact]
    public void FirstNewEditionControlsAnEntireBatchAndFutureOnlyChangesMayProceed()
    {
        var calendar = Calendar(Rule());
        using var selection = calendar.BeginConfirmation(First, Choice);
        Assert.NotNull(selection);
        var future = Change(version:Last, from:"2044-01-15T08:00:01Z");
        Assert.Equal(ServiceReload.InUse, calendar.TryReload(Config(Published(2, future, Rule(), Change()))));
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(Config(Published(2, future, Rule()))));
        Assert.Equal(selection.Window with { ExpectedPublication = 2 }, calendar.Current(First, Choice));
    }

    [Fact]
    public async Task ConcurrentFullConfigurationsCannotLoseAnAcceptedEdition()
    {
        var calendar = Calendar(Rule(), Rule(B));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ServiceReload> Apply(string json)
        {
            await start.Task;
            return calendar.TryReload(json);
        }
        var a = Apply(Config(Published(2, Rule(), Change()), Rule(B)));
        var b = Apply(Config(Rule(), Published(2, Rule(B), Change(B))));
        start.SetResult();
        var results = await Task.WhenAll(a, b);
        Assert.Single(results, x => x == ServiceReload.Applied);
        Assert.Single(results, x => x == ServiceReload.HistoryChanged || x == ServiceReload.Conflict);
        Assert.NotNull(calendar.Current(results[0] == ServiceReload.Applied ? First : Second, Updated));
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(Config(Published(2, Rule(), Rule(B), Change(), Change(B)))));
        Assert.NotNull(calendar.Current(First, Updated));
        Assert.NotNull(calendar.Current(Second, Updated));
    }

    [Fact]
    public async Task DeclineAndFailedConnectionReleaseTheEdition()
    {
        var calendar = Calendar(Rule());
        var source = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        var target = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        await source.DisposeAsync();
        await target.DisposeAsync();
        var booking = new ServiceBooking(calendar, source, target);
        Assert.Equal(ConfirmBookingStatus.Unavailable,
            (await booking.ConfirmAsync(First, Choice, "invalid key", default)).Status);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            booking.ConfirmAsync(First, Choice, "valid-key", default).AsTask());
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(Config(Published(2, Rule(), Change()))));
    }

    [Fact]
    public void PublicationIsExplicitAndConsistentPerTenantAndVenue()
    {
        const string field = "\"scheduleRevision\":1,";
        var first = Rule();
        foreach (var malformed in new[] { "", "\"scheduleRevision\":0,", "\"scheduleRevision\":-1,",
            "\"scheduleRevision\":null,", "\"scheduleRevision\":1.5,", field + field })
            Assert.Null(BookingServiceTimes.Parse(Config(first.Replace(field, malformed))));
        Assert.Null(BookingServiceTimes.Parse(Config(first, Published(2, Change()))));
        var calendar = Calendar(first, Published(3, Rule(B)), Published(7, Rule(site:Other)));
        Assert.Equal(1, calendar.Current(First, Choice)!.Value.ExpectedPublication);
        Assert.Equal(3, calendar.Current(Second, Choice)!.Value.ExpectedPublication);
        Assert.Equal(7, calendar.Current(First, Choice with { Venue = Other })!.Value.ExpectedPublication);
        Assert.DoesNotContain(typeof(BookingSelectionRequest).GetProperties(),
            p => p.Name.Contains("Publication") || p.Name.Contains("Revision"));
    }

    [Fact]
    public void NoRebindingToOlderOrUnchangedPublicationWhenTermsChange()
    {
        var calendar = Calendar(Rule(), Rule(B));
        var otherService = Rule().Replace(Service.ToString(), Guid.NewGuid().ToString());
        Assert.Equal(ServiceReload.RevisionConflict, calendar.TryReload(Config(Rule(), Rule(B), Change())));
        Assert.Equal(ServiceReload.RevisionConflict, calendar.TryReload(Config(Rule(), Rule(B), otherService)));
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(Config(Published(4, Rule(), otherService), Rule(B))));
        Assert.Equal(ServiceReload.RevisionConflict,
            calendar.TryReload(Config(Published(3, Rule(), otherService, Change()), Published(2, Rule(B)))));
        Assert.Equal(4, calendar.Current(First, Choice)!.Value.ExpectedPublication);
        Assert.Equal(1, calendar.Current(Second, Choice)!.Value.ExpectedPublication);
        Assert.Null(calendar.Current(First, Updated));
    }

    [Fact]
    public void ScheduleOnlyAdvanceChangesTheWritePreconditionWithoutChangingTheOriginalReceipt()
    {
        var calendar = Calendar(Rule());
        var first = ServiceBooking.Command(calendar.Current(First, Choice)!.Value, Choice.Service, "key");
        Assert.True(first.Valid);
        Assert.Equal(1, first.Window.ExpectedPublication);
        Assert.False((first with { ExpectedPublication = null }).Valid);
        Assert.False((first with { ExpectedPublication = 0 }).Valid);
        Assert.False((first with { Service = null }).Valid);
        Assert.True((first with { Service = null, ExpectedPublication = null }).Valid);
        Assert.Equal(ServiceReload.Applied, calendar.TryReload(Config(Published(2, Rule()))));
        var current = ServiceBooking.Command(calendar.Current(First, Choice)!.Value, Choice.Service, "key");
        Assert.Equal(2, current.Window.ExpectedPublication);
        Assert.NotEqual(first.Window, current.Window);
        Assert.Equal(first.Fingerprint(), current.Fingerprint());
        Assert.Equal(ServiceReload.Unchanged, calendar.TryReload(Config(Published(2, Rule()))));
    }

    [Fact]
    public async Task ScheduleOnlyChangeInvalidatesThePriceEvenWithIdenticalTimeAndRates()
    {
        var calendar = Calendar(Rule());
        var gate = new Gate();
        var reader = new ServicePriceOffer.Reader(calendar, gate, new Clock());
        var tariff = new TariffScope(A, Venue, Guid.NewGuid());
        var rate = TariffVersion.Create(tariff, Guid.NewGuid(), "XXX", [new(new(Start, Start.AddHours(1)), 1200)]);
        var plan = new ServicePriceTerms(new(tariff, First.Session.Scope.AccountId), Choice.Service,
            Choice.Court, Choice.Coach, rate!);
        var offer = await reader.IssueAsync(First, Choice, plan, Start.AddHours(-1), default);
        Assert.NotNull(offer);
        var claim = new QuoteClaim(offer.Price.Id, offer.Price.Window, "XXX", 900);
        gate.WhileWaiting = () => Assert.Equal(ServiceReload.Applied,
            calendar.TryReload(Config(Published(2, Rule()))));
        Assert.Null(await reader.CheckAsync(First, Choice, plan, offer, claim, default));
        gate.WhileWaiting = () => throw new InvalidOperationException("Stale offer reached occupancy.");
        Assert.Null(await reader.CheckAsync(First, Choice, plan, offer, claim, default));
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Start.AddHours(-2);
    }

    private sealed class Gate : IBookingAvailability
    {
        internal Action? WhileWaiting { get; set; }
        public ValueTask<AvailabilityDecision> ReadAsync(VerifiedVenueCalendarContext context,
            BookingWindow window, CancellationToken cancellation)
        {
            WhileWaiting?.Invoke();
            return ValueTask.FromResult(AvailabilityDecision.Eligible);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task PriceIsRecheckedAfterAvailabilityWait(bool issuing, bool changeHere)
    {
        var calendar = Calendar(Rule(), Rule(B));
        var gate = new Gate();
        var reader = new ServicePriceOffer.Reader(calendar, gate, new Clock());
        var tariff = new TariffScope(A, Venue, Guid.NewGuid());
        var rate = TariffVersion.Create(tariff, Guid.NewGuid(), "XXX", [new(new(Start, Start.AddHours(1)), 1200)]);
        var plan = new ServicePriceTerms(new(tariff, First.Session.Scope.AccountId),
            Choice.Service, Choice.Court, Choice.Coach, rate!);
        var deadline = Start.AddHours(-1);
        var offer = await reader.IssueAsync(First, Choice, plan, deadline, default);
        Assert.NotNull(offer);
        var claim = new QuoteClaim(offer.Price.Id, offer.Price.Window, "XXX", 900);
        gate.WhileWaiting = () => Assert.Equal(ServiceReload.Applied,
            calendar.TryReload(Config(Published(2, Rule(changeHere ? A : B), Change(changeHere ? A : B)),
                Rule(changeHere ? B : A))));
        var result = issuing
            ? await reader.IssueAsync(First, Choice, plan, deadline, default)
            : await reader.CheckAsync(First, Choice, plan, offer, claim, default);
        Assert.Equal(changeHere, result is null);
        Assert.Equal(900, offer.Price.MinorUnits);
        Assert.Equal(Initial, offer.Service.VersionId);
        Assert.NotNull(calendar.Current(changeHere ? First : Second, Updated));
    }
}

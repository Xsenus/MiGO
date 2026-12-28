using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class BookingServiceTimesTests
{
    private static readonly Guid Tenant = Guid.NewGuid(), Site = Guid.NewGuid(), Court = Guid.NewGuid(),
        Coach = Guid.NewGuid(), Lesson = Guid.NewGuid(), Edition = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2044, 1, 15, 8, 0, 0, TimeSpan.Zero);

    private static readonly VerifiedVenueCalendarContext Context =
        new("fixture-a", new(Guid.NewGuid(), new(Tenant, Guid.NewGuid())));
    private static readonly BookingSelectionRequest Choice =
        new(Site, new(Lesson, Edition), Court, Coach, Start, 45);

    private static string Rule(Guid? tenant = null, Guid? site = null, Guid? edition = null,
        string from = "2044-01-15T07:00:00Z", string choices = "[30,45,90]", string range = "null",
        string coach = """{"beforeSeconds":120,"afterSeconds":75}""") => $$$"""
        {"tenant":"{{{tenant ?? Tenant}}}","venue":"{{{site ?? Site}}}","service":"{{{Lesson}}}",
         "version":"{{{edition ?? Edition}}}","scheduleRevision":1,"from":"{{{from}}}","minutes":{{{choices}}},"range":{{{range}}},
         "court":{"beforeSeconds":10,"afterSeconds":35},"coach":{{{coach}}}}
        """;

    private const string Range = """{"min":30,"max":90,"step":15}""";
    private static BookingServiceTimes Calendar(params string[] rules) =>
        BookingServiceTimes.Parse("[" + string.Join(",", rules.Length == 0 ? [Rule()] : rules) + "]")!;

    [Fact]
    public void ListAndRangeAreScopedAndPreparationIsNeverAddedToPlayTime()
    {
        Guid b = Guid.NewGuid(), second = Guid.NewGuid();
        var other = Context with { Session = Context.Session with { Scope = new(b, Context.Session.Scope.AccountId) } };
        var calendar = Calendar(Rule(), Rule(tenant:b, choices:"null", range:Range, coach:"null"),
            Rule(site:second, choices:"[60]"));
        var resolved = calendar.Current(Context, Choice)!.Value;
        Assert.Equal(Start, resolved.Start);
        Assert.Equal(Start.AddMinutes(45), resolved.End);
        Assert.Equal(new ConfirmResource(Court, 10, 35), resolved.Court);
        Assert.Equal(new ConfirmResource(Coach, 120, 75), resolved.Coach);
        Assert.Null(calendar.Current(Context, Choice with { Minutes = 60 }));
        Assert.NotNull(calendar.Current(Context, Choice with { Minutes = 60, Venue = second }));
        Assert.Null(calendar.Current(Context, Choice with { Coach = null }));
        Assert.Null(calendar.Current(other, Choice));
        var solo = Choice with { Coach = null };
        foreach (var m in new[] { 30, 45, 60, 75, 90 })
            Assert.Null(calendar.Current(other, solo with { Minutes=m })!.Value.Coach);
        foreach (var m in new[] { 0, 29, 31, 89, 91, int.MaxValue })
            Assert.Null(calendar.Current(other, solo with { Minutes=m }));
    }

    [Fact]
    public void LatestRuleAtTheStartWinsEvenForBookingsThatCrossTheChange()
    {
        var next = Guid.NewGuid();
        var calendar = Calendar(Rule(edition:next, from:"2044-01-15T11:00:00+03:00", choices:"[60]"), Rule());
        var changed = Choice with { Service = new(Lesson, next), Minutes = 60 };
        Assert.Null(calendar.Current(Context, Choice));
        Assert.Null(calendar.Current(Context, changed with { Minutes=45 }));
        Assert.NotNull(calendar.Current(Context, changed));
        Assert.NotNull(calendar.Current(Context, Choice with { Start=Start.AddTicks(-10) }));
        Assert.Null(calendar.Current(Context, changed with { Start=Start.AddTicks(-10) }));
        Assert.Null(calendar.Current(Context, Choice with { Start=Start.AddHours(-2) }));
        Assert.Equal(Start.AddMinutes(45), calendar.Historical(Context, Choice)!.Value.End);
        Assert.Null(calendar.Historical(Context, changed with { Start=Start.AddTicks(-10) }));
        Assert.Equal(calendar.Current(Context, changed),
            calendar.Current(Context, changed with { Start=Start.ToOffset(TimeSpan.FromHours(-7)) }));
    }

    [Fact]
    public void BadConfigurationRejectsTheWholeCalendarWithoutDefaults()
    {
        string good = Rule(), another = Rule(edition:Guid.NewGuid());
        foreach (string bad in new[] { "{}", "null", Rule(tenant:Guid.Empty), Rule(site:Guid.Empty),
            Rule(edition:Guid.Empty), Rule(from:"2044-01-15T07:00:00"), Rule(from:"bad"),
            Rule(choices:"[]"), Rule(choices:"null"), Rule(choices:"[15,15]"), Rule(choices:"[0]"),
            Rule(choices:"[-1]"), Rule(range:Range), Rule(choices:"null",range:Range.Replace("15","0")),
            Rule(choices:"null",range:Range.Replace("90","29")), Rule(choices:"null",range:Range.Replace("90","89")),
            good.Replace(":120",":86401"), good.Replace(":35",":-1"), good.Replace("court","unknown"),
            good.Replace("\"minutes\":", "\"minutes\":[60],\"minutes\":"), good.Replace("afterSeconds","missing") })
            Assert.Null(BookingServiceTimes.Parse($"[{bad}]"));
        Assert.Null(BookingServiceTimes.Parse($"[{good},{another}]"));
        Assert.Null(BookingServiceTimes.Parse($"[{good},{Rule(from:"2044-01-16T07:00:00Z")}]"));
        Assert.Null(BookingServiceTimes.Parse($"[{good},null]"));
        foreach (var text in new string?[] { null, "", "[]", "false", "{", "null" })
            Assert.Null(BookingServiceTimes.Parse(text));
    }

    [Fact]
    public void InvalidIdOrUnrepresentableFullPairIsDeniedBeforeOpeningConnections()
    {
        var calendar = Calendar(Rule(from:"0001-01-01T00:00:01Z"));
        foreach (var bad in new[] { Choice with { Coach=Court }, Choice with { Court=Guid.Empty },
            Choice with { Service=new(Guid.NewGuid(),Edition) }, Choice with { Venue=Guid.NewGuid() },
            Choice with { Coach=Guid.Empty }, Choice with { Start=Start.AddTicks(1) },
            Choice with { Start=DateTimeOffset.MinValue.AddSeconds(120) },
            Choice with { Start=DateTimeOffset.MaxValue.AddTicks(-9).AddMinutes(-46) } })
            Assert.Null(calendar.Current(Context,bad));
        Assert.NotNull(calendar.Current(Context,Choice with { Start=DateTimeOffset.MinValue.AddSeconds(120).AddTicks(10) }));
        Assert.Null(calendar.Current(default, Choice));
    }

    [Fact]
    public void ExistingReceiptBytesRemainUnchanged()
    {
        Guid venue = Guid.Parse("20000000-0000-0000-0000-000000000001");
        var command = new ConfirmBookingCommand(venue, new(Guid.Parse("30000000-0000-0000-0000-000000000001"), 0, 60),
            null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(30), "legacy");
        const string frame = "confirm_booking:v1\nVenue=20000000-0000-0000-0000-000000000001\n" +
            "Court=30000000-0000-0000-0000-000000000001:0:60\nCoach=none\nFrom=62135596800000000\nTo=62135598600000000\n";
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(frame)),
            command.Fingerprint());
    }

    [Fact]
    public async Task StaleEditionCannotOpenAConnectionForPreviewOrWrite()
    {
        var calendar = Calendar(Rule(), Rule(edition:Guid.NewGuid(),from:"2044-01-15T08:00:00Z"));
        var resolver = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        var writer = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        await resolver.DisposeAsync();
        await writer.DisposeAsync();
        var service = new ServiceBooking(calendar, resolver, writer);
        Assert.Equal(AvailabilityDecision.Unavailable, await service.ReadAsync(Context, Choice, default));
        Assert.Equal(ConfirmBookingStatus.Unavailable, (await service.ConfirmAsync(Context, Choice, "key", default)).Status);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ReadAsync(Context, Choice, cancel.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ConfirmAsync(Context, Choice, "key", cancel.Token).AsTask());
    }

    [Fact]
    public void NoRequestCanSupplyTheEndOrPreparationSeconds()
    {
        Assert.Equal(new[] { "Coach", "Court", "Minutes", "Service", "Start", "Venue" },
            typeof(BookingSelectionRequest).GetProperties().Select(p => p.Name).Order().ToArray());
    }

    [Fact]
    public async Task ReconciliationOnlyExposesLookupAndDoesNotRetry()
    {
        var reader = new Lookup();
        var service = new ServiceConfirmationLookup(Calendar(), reader);
        var result = await service.LookupAsync(Context, Choice, "receipt", default);
        Assert.Equal(ConfirmationLookupStatus.Indeterminate, result.Status);
        Assert.Null(result.Receipt);
        Assert.Single(reader.Calls);
        var command = reader.Calls[0];
        Assert.Equal("receipt", command.Key);
        Assert.Equal(Choice.Service, command.Service);
        Assert.Equal(Choice.Start.AddMinutes(45), command.End);

        await service.LookupAsync(Context, Choice, "not a key", default);
        await service.LookupAsync(Context, Choice with { Service = new(Lesson, Guid.NewGuid()) }, "another", default);
        await service.LookupAsync(default, Choice, "receipt", default);
        Assert.Single(reader.Calls);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.LookupAsync(Context, Choice, "receipt", cancel.Token).AsTask());
        Assert.Single(reader.Calls);
    }

    private sealed class Lookup : IBookingConfirmationLookup
    {
        internal readonly List<ConfirmBookingCommand> Calls = [];
        public ValueTask<ConfirmationLookupResult> LookupAsync(VerifiedVenueCalendarContext context,
            ConfirmBookingCommand original, CancellationToken cancellation)
        {
            Calls.Add(original);
            return ValueTask.FromResult(ConfirmationLookupResult.From(new(
                new(ConfirmBookingStatus.Indeterminate), ConfirmBookingPhase.MissingReceipt), original.Venue));
        }
    }

    [Fact]
    public void SameWindowOnDifferentServicesOrVersionsDoesNotReplayTheSameReceipt()
    {
        var original = new ConfirmBookingCommand(Site, new(Court, 30, 60), new ConfirmResource(Coach, 120, 0),
            Start, Start.AddMinutes(45), "one");
        var selected = original with { Service = new(Lesson, Edition), ExpectedPublication = 1 };
        Assert.True(original.Valid && selected.Valid);
        Assert.False((original with { Service = new(Lesson, Guid.Empty) }).Valid);
        Assert.False((original with { Service = new(Guid.Empty, Edition) }).Valid);
        var other = selected with { Service = new(Guid.NewGuid(), Edition) };
        var changed = selected with { Service = new(Lesson, Guid.NewGuid()) };
        var shifted = selected with { Start = Start.ToOffset(TimeSpan.FromHours(5)), Key = "two" };
        Assert.Equal(4, new[] { original, selected, other, changed }
            .Select(c => Convert.ToHexString(c.Fingerprint())).Distinct().Count());
        Assert.Equal(selected.Fingerprint(), shifted.Fingerprint());
    }
}

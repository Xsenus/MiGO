using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public async Task RestartWithoutTheOriginalEditionLosesTheCatalogLookupEvenWithAnExactReceipt()
    {
        var (reader, accepted, price) = await StoredAsync();
        var retired = BookingServiceTimes.Parse(Manifest.Replace(Version.ToString(), Guid.NewGuid().ToString()));
        Assert.NotNull(retired);
        var selected = First with { Start = accepted.Window.Start };
        var original = new ServiceConfirmationLookup(calendar, reader);
        var before = await original.LookupPricedAsync(Context, selected, PriceKey, accepted, default);
        Assert.Equal(Receipt, before.Receipt);
        Assert.Same(price, before.Price);
        var restarted = new ServiceConfirmationLookup(retired, reader);
        AssertNoPair(await restarted.LookupPricedAsync(Context, selected, PriceKey, accepted, default),
            ConfirmationLookupStatus.Unavailable);
        Assert.Equal(1, reader.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelectionAloneReconcilesHiddenBuffersAndBothLocalOffsets(bool repeatedHour)
    {
        source.RepeatedHour = repeatedHour;
        var (prepared, view) = await PrepareAsync(Terms());
        var submitted = new SubmittedServiceChoice(First with { Start = view.Start }, PriceKey, Claim(view));
        var command = ServiceBooking.Command(prepared.Source.Offer.Window, First.Service, PriceKey)
            with { PriceChecksum = prepared.Checksum };
        var fingerprint = command.Fingerprint();
        clock.Now = Deadline.AddDays(1);
        var next = Context with { Session = Context.Session with { SessionId = Guid.NewGuid() } };
        var history = PreparedServicePrice.FromChoice(next, submitted, fingerprint, prepared.Checksum, prepared.Payload);
        Assert.NotNull(history);
        Assert.Equal(1400, history.MinorUnits);
        Assert.Equal(100, history.DiscountMinorUnits);
        Assert.Equal(2, history.Slices.Count);
        Assert.True(submitted.Displayed.MatchesDisplay(history.Start, history.End));
        Assert.Equal(repeatedHour, history.Start.DateTime == history.End.DateTime);
        Assert.Null(PreparedServicePrice.FromChoice(next, submitted,
            (command with { Court = command.Court with { Before = 0 } }).Fingerprint(), prepared.Checksum, prepared.Payload));
        Assert.Null(PreparedServicePrice.FromChoice(next, submitted, fingerprint, prepared.Checksum, prepared.Payload + " "));
        Assert.Null(PreparedServicePrice.FromChoice(next, submitted, fingerprint, new string('A', 64), prepared.Payload));
        foreach (var scope in new[] { new StandAccountScope(Guid.NewGuid(), Account), new StandAccountScope(Tenant, Guid.NewGuid()) })
            Assert.Null(PreparedServicePrice.FromChoice(next with { Session = next.Session with { Scope = scope } },
                submitted, fingerprint, prepared.Checksum, prepared.Payload));
    }

    [Fact]
    public async Task RecoveryDoesNotSubstituteAnEqualTotalAnotherEditionOrAnotherTime()
    {
        var (prepared, view) = await PrepareAsync(Terms());
        var selected = First with { Start = view.Start };
        var claim = Claim(view);
        var original = new SubmittedServiceChoice(selected, PriceKey, claim);
        var command = ServiceBooking.Command(prepared.Source.Offer.Window, First.Service, PriceKey)
            with { PriceChecksum = prepared.Checksum };
        var fingerprint = command.Fingerprint();
        var shifted = view.Start.ToUniversalTime();
        SubmittedServiceChoice[] wrong =
        [
            default, original with { Key = "another" },
            original with { Selection = selected with { Court = Guid.NewGuid() } },
            original with { Selection = selected with { Coach = Guid.NewGuid() } },
            original with { Selection = selected with { Venue = Guid.NewGuid() } },
            original with { Selection = selected with { Minutes = int.MaxValue } },
            original with { Selection = selected with { Service = new(Service, Guid.NewGuid()) } },
            original with { Displayed = claim with { QuoteId = Guid.NewGuid() } },
            original with { Displayed = claim with { Currency = "YYY" } },
            original with { Displayed = claim with { MinorUnits = claim.MinorUnits + 1 } },
            original with { Displayed = claim with { Window = new(view.Start, view.End.ToUniversalTime()) } },
            original with { Selection = selected with { Start = shifted },
                Displayed = claim with { Window = new(shifted, view.End) } },
            original with { Selection = selected with { Minutes = 61 },
                Displayed = claim with { Window = new(view.Start, view.End.AddMinutes(1)) } }
        ];
        foreach (var attempt in wrong)
            Assert.Null(PreparedServicePrice.FromChoice(Context, attempt, fingerprint, prepared.Checksum, prepared.Payload));
        Assert.NotNull(PreparedServicePrice.FromChoice(Context, original, fingerprint, prepared.Checksum, prepared.Payload));
    }

    [Fact]
    public async Task InvalidOrCancelledSelectionStopsBeforeTheDatabase()
    {
        var (_, view) = await PrepareAsync(Terms());
        var submitted = new SubmittedServiceChoice(First with { Start = view.Start }, PriceKey, Claim(view));
        Assert.True(submitted.Valid);
        await using var resolver = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        await using var writer = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        IServiceSelectionLookup lookup = new PostgresBookingConfirm(resolver, writer);
        foreach (var invalid in new[] { default, submitted with { Key = "not valid" },
                 submitted with { Key = new string('a', 65) },
                 submitted with { Selection = submitted.Selection with { Coach = Court } },
                 submitted with { Displayed = submitted.Displayed with { QuoteId = Guid.Empty } },
                 submitted with { Displayed = submitted.Displayed with { Currency = null } },
                 submitted with { Selection = submitted.Selection with { Start = view.Start.ToUniversalTime() } } })
        {
            Assert.False(invalid.Valid);
            AssertNoPair(await lookup.LookupSelectionAsync(Context, invalid, default), ConfirmationLookupStatus.Unavailable);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lookup.LookupSelectionAsync(Context, submitted, new CancellationToken(true)).AsTask());
    }
}

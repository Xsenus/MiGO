using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public void FullTariffRoundTripRequiresExactPlanRevisionAndCanonicalRates()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var id = terms.Version.Id;
        var publication = TariffPublication.Create(scope, 2, terms.Version)!;
        var payload = publication.Encode();
        var read = TariffPublication.Decode(scope, 2, id, payload);
        Assert.NotNull(read);
        Assert.Equal(2, read.Revision);
        Assert.NotSame(terms.Version, read.Active);
        Assert.True(terms.Version.SameDefinition(read.Active));
        foreach (var other in new[] { scope with { TenantId = Guid.NewGuid() }, scope with { VenueId = Guid.NewGuid() },
                     scope with { PlanId = Guid.NewGuid() } })
        {
            Assert.Null(TariffPublication.Decode(other, 2, id, payload));
            Assert.Null(TariffPublication.Create(other, 2, terms.Version));
        }
        Assert.Null(TariffPublication.Decode(scope, 1, id, payload));
        Assert.Null(TariffPublication.Decode(scope, 2, Guid.NewGuid(), payload));
        Assert.Null(TariffPublication.Decode(scope, 2, null, payload));
        string?[] corrupt =
        [
            null, "", new(' ', 65537), payload + " ", payload[..^1], payload.Replace("\"format\":1", "\"format\":2"),
            payload.Replace("\"format\":1", "\"format\":1,\"format\":1"),
            payload.Replace("\"rates\":[", "\"rates\":[null,"), payload.Replace("\"perHour\":1200", "\"perHour\":-1"),
            payload.Replace("\"rates\":", "\"other\":[] ,\"rates\":")
        ];
        foreach (var value in corrupt)
            Assert.Null(TariffPublication.Decode(scope, 2, id, value));
        Assert.Null(TariffPublication.Create(scope, 1, null));
        var paused = TariffPublication.Create(scope, 3, null)!;
        Assert.True(TariffPublication.Decode(scope, 3, null, paused.Encode()) is { Active: null });
        Assert.Null(TariffPublication.Decode(scope, 3, null,
            paused.Encode().Replace("\"currency\":null", "\"currency\":\"XXX\"")));
    }

    [Fact]
    public void LargestPlanFitsAndUtcNormalizationDoesNotChangeTheTariff()
    {
        var scope = Terms().Scope.Tariff;
        var rates = Enumerable.Range(0, TariffVersion.MaxRates).Select(i =>
            new HourlyRate(new(Start.AddMinutes(i).ToOffset(TimeSpan.FromMinutes(345)), Start.AddMinutes(i+1)),
                long.MaxValue)).Reverse().ToArray();
        var version = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", rates)!;
        var payload = TariffPublication.Create(scope, long.MaxValue, version)!.Encode();
        Assert.InRange(payload.Length, 1, 65536);
        var restored = TariffPublication.Decode(scope, long.MaxValue, version.Id, payload);
        Assert.NotNull(restored);
        Assert.True(version.SameDefinition(restored.Active));
        Assert.Equal(TimeSpan.Zero, restored.Active!.Rates[0].Window.Start.Offset);
    }

    [Fact]
    public async Task ServerReloadRejectsOutOfOrderPublicationsAndNeverRevivesASelection()
    {
        source.Indices = [0];
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var current = TariffPublication.Create(scope, 4, terms.Version)!;
        var pause = TariffPublication.Create(scope, 5, null)!;
        var next = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", terms.Version.Rates)!;
        var resumed = TariffPublication.Create(scope, 6, next)!;
        var revised = terms with { Version = next };
        ServiceOfferBook? StartBook(params TariffPublication[] items) =>
            ServiceOfferBook.FromPublications(calendar, source, source, clock, items);
        Assert.Null(StartBook(current, pause));
        var book = StartBook(current)!;
        var view = Assert.Single((await book.SearchAsync(Context, First, 1, 1, terms, Deadline, default))!);
        var choice = First with { Start = view.Start };
        Assert.True(book.TrySynchronize(TariffPublication.Decode(scope, 4, terms.Version.Id, current.Encode())!));
        Assert.False(book.TrySynchronize(TariffPublication.Create(scope, 4, next)!));
        Assert.NotNull(await book.CheckAsync(Context, choice, terms, Claim(view), default));
        Assert.True(book.TrySynchronize(pause));
        Assert.Null(await book.SearchAsync(Context, First, 1, 1, terms, Deadline, default));
        Assert.False(book.TrySynchronize(current));
        Assert.False(book.TrySynchronize(TariffPublication.Create(scope, 6, terms.Version)!));
        Assert.True(book.TrySynchronize(resumed));
        Assert.False(book.TrySynchronize(pause));
        Assert.Null(await book.CheckAsync(Context, choice, revised, Claim(view), default));
        var afterRestart = StartBook(pause)!;
        Assert.Null(await afterRestart.SearchAsync(Context, First, 1, 1, terms, Deadline, default));
        Assert.True(afterRestart.TrySynchronize(resumed));
        var missed = StartBook(current)!;
        Assert.True(missed.TrySynchronize(resumed));
        foreach (var server in new[] { book, afterRestart, missed })
        {
            var fresh = Assert.Single((await server.SearchAsync(Context, First, 1, 1, revised, Deadline, default))!);
            Assert.Equal(view.MinorUnits, fresh.MinorUnits);
            Assert.NotEqual(view.QuoteId, fresh.QuoteId);
        }
    }

    [Fact]
    public async Task SharedBookRejectsLocalOverrideWithoutLosingASelectionOrTakingTheNextRevision()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var initial = TariffPublication.Create(scope, 1, terms.Version)!;
        var other = scope with { TenantId = Guid.NewGuid() };
        var otherVersion = TariffVersion.Create(other, terms.Version.Id, "XXX", terms.Version.Rates)!;
        var book = ServiceOfferBook.FromPublications(calendar, source, source, clock,
            [initial, TariffPublication.Create(other, 1, otherVersion)!])!;
        var (_, request, price) = await ReadyAsync(terms, book);
        var divergent = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", terms.Version.Rates)!;
        Assert.False(book.TryPublishTariff(scope, 1, divergent));
        Assert.False(book.TryPublishTariff(scope, 1, null));
        Assert.True(book.TrySynchronize(TariffPublication.Create(other, 2, null)!));
        using (var pending = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, price))
            Assert.NotNull(pending);
        Assert.True(book.TrySynchronize(TariffPublication.Create(scope, 2, null)!));
        Assert.Null(ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source, Context, request, PriceKey, price));
    }

    [Fact]
    public void RestartFromSuspensionRequiresTheSourceToResumeAndAllowsMissedRevisions()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var pause = TariffPublication.Create(scope, 2, null)!;
        var shared = ServiceOfferBook.FromPublications(calendar, source, source, clock, [pause])!;
        Assert.False(shared.TryPublishTariff(scope, 2, terms.Version));
        Assert.True(shared.TrySynchronize(pause));
        Assert.False(shared.TrySynchronize(TariffPublication.Create(scope, 3, null)!));
        // A resume at 3 and a fresh suspension at 4 can arrive as one update.
        Assert.True(shared.TrySynchronize(TariffPublication.Create(scope, 4, null)!));
        var next = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", terms.Version.Rates)!;
        Assert.True(shared.TrySynchronize(TariffPublication.Create(scope, 5, next)!));
    }

    [Fact]
    public void LocalBookRejectsAnUnrelatedPublicationStream()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var local = Book(terms);
        Assert.False(local.TrySynchronize(TariffPublication.Create(scope, 2, null)!));
        Assert.True(local.TryPublishTariff(scope, 1, null));
    }

    [Fact]
    public async Task InFlightCommitRejectsRefreshUntilReleasedWithoutConsumingTheVersion()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var shared = ServiceOfferBook.FromPublications(calendar, source, source, clock,
            [TariffPublication.Create(scope, 1, terms.Version)!])!;
        var (book, request, price) = await ReadyAsync(terms, shared);
        var next = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", terms.Version.Rates)!;
        var published = TariffPublication.Create(scope, 5, next)!;
        using (var pending = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, price))
        {
            Assert.NotNull(pending);
            Assert.True(pending.Seal());
            Assert.False(book.TrySynchronize(published));
        }
        Assert.True(book.TrySynchronize(published));
        Assert.Null(ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source, Context, request, PriceKey, price));
    }
}

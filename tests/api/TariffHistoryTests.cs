using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public void D5LatestPriceCannotRebuildAnEditedPlanAfterAPause()
    {
        var first = Terms().Version;
        var scope = first.Scope;
        var publisher = new TariffSource([first]);
        var next = TariffVersion.Create(scope, Guid.NewGuid(), first.Currency, first.Rates)!;
        Assert.True(publisher.TryPublish(scope, 1, next));
        Assert.True(publisher.TryPublish(scope, 2, null));
        var pause = publisher.Read(scope)!;
        Assert.Null(pause.Active);
        Assert.Null(TariffSource.FromHistory([pause], []));
        Assert.Null(TariffSource.FromHistory([pause], [TariffPublication.Create(scope, 1, first)!]));
        Assert.NotNull(TariffSource.FromHistory([pause], [TariffPublication.Create(scope, 1, first)!,
            TariffPublication.Create(scope, 2, next)!]));
    }

    [Fact]
    public void D5ColdStartCannotForgetVersionsUsedBeforeSuspension()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var pause = TariffPublication.Create(scope, 2, null)!;
        using var offline = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        var booking = new ServiceBooking(calendar, offline, offline);
        var book = booking.LoadOfferBook(clock, [pause]);
        // A pause alone cannot prove that the ID in a resume is new.
        Assert.False(book?.TrySynchronize(TariffPublication.Create(scope, 3, terms.Version)!) == true);
        Assert.Null(book);
    }

    [Fact]
    public void D5DoesNotSkipAnUnseenVersionBetweenRevisions()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var first = TariffPublication.Create(scope, 1, terms.Version)!;
        using var offline = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        var booking = new ServiceBooking(calendar, offline, offline);
        var book = booking.LoadOfferBook(clock, [first]);
        Assert.NotNull(book);
        Assert.False(book.TrySynchronize(TariffPublication.Create(scope, 3, null)!));
        Assert.True(book.TrySynchronize(TariffPublication.Create(scope, 2, null)!));
    }

    [Fact]
    public void D5RestoreChecksTheEntireHistoryOfEachAdvertisedPlan()
    {
        var original = Terms().Version;
        var scope = original.Scope;
        var first = TariffPublication.Create(scope, 1, original)!;
        var pause = TariffPublication.Create(scope, 2, null)!;
        var next = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", original.Rates)!;
        var third = TariffPublication.Create(scope, 3, next)!;
        var resumed = TariffPublication.Create(scope, 3, original)!;
        Assert.Null(TariffSource.FromHistory([], []));
        Assert.Null(TariffSource.FromHistory([third, third], [first, pause]));
        Assert.Null(TariffSource.FromHistory([third], [pause, first]));
        Assert.Null(TariffSource.FromHistory([third], [first, null!]));
        Assert.Null(TariffSource.FromHistory([third], [first, first, pause]));
        Assert.Null(TariffSource.FromHistory([third], [first]));
        Assert.Null(TariffSource.FromHistory([third], [first, pause, third]));
        Assert.Null(TariffSource.FromHistory([resumed], [first, pause]));
        Assert.Null(TariffSource.FromHistory([TariffPublication.Create(scope, 3, null)!], [first, pause]));
        Assert.Null(TariffSource.FromHistory([TariffPublication.Create(scope, long.MaxValue, next)!], [first]));

        using var offline = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        var booking = new ServiceBooking(calendar, offline, offline);
        Assert.Null(booking.OpenOfferBook(clock, TariffSource.FromPublications([pause])!));
        var book = booking.LoadOfferBook(clock, [pause], [first]);
        Assert.NotNull(book);
        Assert.False(book.TryPublishTariff(scope, 2, next));
        Assert.False(book.TrySynchronize(resumed));
        Assert.True(book.TrySynchronize(third));
        Assert.True(book.TrySynchronize(third));
        Assert.False(book.TrySynchronize(TariffPublication.Create(scope, 4, original)!));
    }

    [Fact]
    public void D5HistorySeparatesIdenticalIdsByClubVenueAndPlan()
    {
        var original = Terms().Version;
        var scope = original.Scope;
        var first = TariffPublication.Create(scope, 1, original)!;
        var pause = TariffPublication.Create(scope, 2, null)!;
        foreach (var other in new[] { scope with { TenantId = Guid.NewGuid() }, scope with { VenueId = Guid.NewGuid() },
                     scope with { PlanId = Guid.NewGuid() } })
        {
            var copy = TariffVersion.Create(other, original.Id, "XXX", original.Rates)!;
            var neighbor = TariffPublication.Create(other, 1, copy)!;
            var stopped = TariffPublication.Create(other, 2, null)!;
            Assert.Null(TariffSource.FromHistory([pause], [first, neighbor]));
            Assert.Null(TariffSource.FromHistory([pause, stopped], [first]));
            var source = TariffSource.FromHistory([pause, stopped], [neighbor, first]);
            Assert.NotNull(source);
            var fresh = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", original.Rates)!;
            var resume = TariffPublication.Create(scope, 3, fresh)!;
            Assert.False(source.TryCatchUp(TariffPublication.Create(scope, 4, null)!, [neighbor]));
            Assert.Same(pause, source.Read(scope));
            Assert.True(source.TrySynchronize(resume));
            Assert.Same(stopped, source.Read(other));
            Assert.False(source.TrySynchronize(TariffPublication.Create(other, 3, copy)!));
            Assert.True(source.TrySynchronize(TariffPublication.Create(other, 3,
                TariffVersion.Create(other, fresh.Id, "XXX", original.Rates))!));
        }
    }

    [Fact]
    public async Task D5CatchUpIsAtomicAndRespectsConfirmationInAnotherBook()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var first = TariffPublication.Create(scope, 1, terms.Version)!;
        var pause = TariffPublication.Create(scope, 2, null)!;
        var interim = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", terms.Version.Rates)!;
        var resumed = TariffPublication.Create(scope, 3, interim)!;
        var newest = TariffVersion.Create(scope, Guid.NewGuid(), "XXX", terms.Version.Rates)!;
        var last = TariffPublication.Create(scope, 4, newest)!;
        var stream = TariffSource.FromHistory([first], [])!;
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, stream);
        var (_, request, prepared) = await ReadyAsync(terms, book);
        Assert.False(book.TryCatchUp(last, [pause, resumed]));
        Assert.False(stream.TryCatchUp(last, [pause]));
        Assert.False(stream.TryCatchUp(last, [pause, null!]));
        Assert.False(stream.TryCatchUp(last, [pause, TariffPublication.Create(scope, 3, null)!]));
        Assert.False(stream.TryCatchUp(TariffPublication.Create(scope, 4, interim)!, [pause, resumed]));
        Assert.False(stream.TryCatchUp(TariffPublication.Create(scope, 4, terms.Version)!, [pause, resumed]));
        Assert.Same(first, stream.Read(scope));

        using (var pending = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, prepared))
        {
            Assert.NotNull(pending);
            Assert.True(pending.Seal());
            Assert.False(stream.TryCatchUp(last, [pause, resumed]));
            Assert.Same(first, stream.Read(scope));
        }
        Assert.True(stream.TryCatchUp(last, [pause, resumed]));
        Assert.True(stream.TryCatchUp(last, []));
        Assert.False(stream.TrySynchronize(TariffPublication.Create(scope, 5, interim)!));
        Assert.Same(last, stream.Read(scope));
        Assert.Null(ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source, Context, request, PriceKey, prepared));
        Assert.Null(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.NotEmpty((await book.SearchAsync(Context, First, 3, 30, terms with { Version = newest }, Deadline, default))!);
    }

    [Fact]
    public async Task D5OnlyOneOfTwoCompetingHistoryUpdatesCanWin()
    {
        var original = Terms().Version;
        var scope = original.Scope;
        var first = TariffPublication.Create(scope, 1, original)!;
        var second = TariffPublication.Create(scope, 2, null)!;
        TariffPublication Resume() => TariffPublication.Create(scope, 3,
            TariffVersion.Create(scope, Guid.NewGuid(), "XXX", original.Rates))!;
        var stream = TariffSource.FromHistory([first], [])!;
        var a = Resume();
        var b = Resume();
        var results = await Task.WhenAll(Task.Run(() => stream.TryCatchUp(a, [second])),
            Task.Run(() => stream.TryCatchUp(b, [second])));
        Assert.NotEqual(results[0], results[1]);
        var winner = results[0] ? a : b;
        var unused = results[0] ? b : a;
        Assert.Same(winner, stream.Read(scope));
        Assert.True(stream.TrySynchronize(TariffPublication.Create(scope, 4, unused.Active)!));
    }
}

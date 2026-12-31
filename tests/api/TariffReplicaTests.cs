using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public async Task OnlyTheSubscribedBookMayUseThePlanAndStopsBeforeTheArchiveArrives()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var writer = new TariffSource([terms.Version], 2);
        var original = writer.Capture(scope)!;
        var current = TariffArchive.Restore(scope, original.Manifest, original.Contents)!.Reader;
        using var offline = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        Assert.Null(new ServiceBooking(calendar, offline, offline).OpenOfferBook(clock, current));
        Assert.Null(current.TryPin(terms.Version));
        var archiveBook = ServiceOfferBook.FromSource(calendar, source, source, clock, current);
        Assert.Null(await archiveBook.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        var replica = TariffSource.Replica.Create([scope], writer)!;
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, replica.Reader);
        Assert.Null(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.False(replica.Install(scope, original.Contents));
        Assert.True(replica.Announce(scope, original.Manifest));
        Assert.True(replica.Install(scope, original.Contents));
        var (_, request, prepared) = await ReadyAsync(terms, book);
        using var waiting = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(waiting);
        Assert.True(waiting.Current());
        Assert.True(writer.TryPublish(scope, 1, null));
        var stopped = writer.Capture(scope)!;
        Assert.Null(TariffArchive.Restore(scope, stopped.Manifest, original.Contents));
        Assert.Null(TariffArchive.Restore(scope, stopped.Manifest, stopped.Contents)!.Reader.Read(scope)!.Active);
        // The authoritative check catches the pause before the announcement.
        Assert.False(waiting.Current());
        Assert.True(replica.Announce(scope, stopped.Manifest));
        Assert.Null(replica.Reader.Read(scope));
        Assert.Null(replica.Reader.TryPin(terms.Version));
        Assert.False(waiting.Current());
        Assert.False(waiting.Seal());
        Assert.False(replica.Install(scope, original.Contents));
        Assert.False(replica.Announce(scope, original.Manifest));
        Assert.False(replica.Reader.TrySynchronize(writer.Read(scope)!));
        Assert.False(replica.Reader.TryPublish(scope, 1, null));
        Assert.False(replica.Reader.TryCatchUp(writer.Read(scope)!, []));
        Assert.Null(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.True(replica.Install(scope, stopped.Contents));
        Assert.True(replica.Reader.Read(scope) is { Revision: 2, Active: null });
        Assert.Null(ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, prepared));
    }

    [Fact]
    public void AFullArchiveCannotRewriteAnInstalledPrefixEvenWithAnIdenticalLastVersion()
    {
        var first = Terms().Version;
        var scope = first.Scope;
        TariffVersion Next() => TariffVersion.Create(scope, Guid.NewGuid(), first.Currency, first.Rates)!;
        var otherFirst = TariffVersion.Create(scope, first.Id, first.Currency, [first.Rates[0]])!;
        var writer = new TariffSource([first], 5);
        var fork = new TariffSource([otherFirst], 5);
        var second = Next();
        foreach (var publisher in new[] { writer, fork })
            Assert.True(publisher.TryPublish(scope, 1, second));
        var replica = TariffSource.Replica.Create([scope])!;
        var active = writer.Capture(scope)!;
        Assert.True(replica.Announce(scope, active.Manifest));
        Assert.True(replica.Install(scope, active.Contents));
        Assert.True(fork.TryPublish(scope, 2, null));
        var divergent = fork.Capture(scope)!;
        Assert.True(replica.Announce(scope, divergent.Manifest));
        Assert.False(replica.Install(scope, divergent.Contents));
        Assert.Null(replica.Reader.Read(scope));
        Assert.True(writer.TryPublish(scope, 2, null));
        var pause = writer.Capture(scope)!;
        Assert.False(replica.Announce(scope, pause.Manifest));
        Assert.False(replica.Announce(scope, divergent.Manifest));
        Assert.False(replica.Install(scope, pause.Contents));
        Assert.Null(replica.Reader.Read(scope));
        var fresh = Next();
        Assert.True(writer.TryPublish(scope, 3, fresh));
        var restart = writer.Capture(scope)!;
        Assert.True(replica.Announce(scope, restart.Manifest));
        Assert.False(replica.Install(scope, pause.Contents));
        Assert.True(replica.Install(scope, restart.Contents));
        Assert.True(fresh.SameDefinition(replica.Reader.Read(scope)!.Active));
        Assert.False(replica.Announce(scope, divergent.Manifest));
        Assert.True(fresh.SameDefinition(replica.Reader.Read(scope)!.Active));
    }

    [Fact]
    public void SealedCommitsDrainBeforeInstallButAnotherClubCanAdvance()
    {
        var first = Terms().Version;
        var scope = first.Scope;
        TariffScope[] scopes = [scope, scope with { TenantId = Guid.NewGuid() },
            scope with { VenueId = Guid.NewGuid() }, scope with { PlanId = Guid.NewGuid() }];
        var writer = new TariffSource(scopes.Select(s =>
            TariffVersion.Create(s, first.Id, first.Currency, first.Rates)!).ToArray(), 3);
        Assert.Null(TariffSource.Replica.Create([]));
        Assert.Null(TariffSource.Replica.Create([scope, default]));
        Assert.Null(TariffSource.Replica.Create([scope, scope]));
        var replica = TariffSource.Replica.Create(scopes, writer)!;
        var initial = writer.Capture(scope)!;
        Assert.False(replica.Announce(null, initial.Manifest));
        Assert.False(replica.Announce(scope, null));
        Assert.False(replica.Install(null, initial.Contents));
        foreach (var s in scopes)
        {
            var data = writer.Capture(s)!;
            Assert.True(replica.Announce(s, data.Manifest));
            Assert.True(replica.Install(s, data.Contents));
            if (s == scope) continue;
            Assert.False(replica.Announce(s, initial.Manifest));
            Assert.False(replica.Install(s, initial.Contents));
            Assert.False(TariffSource.Replica.Create([scope])!.Announce(s, data.Manifest));
        }
        using var one = replica.Reader.TryPin(first);
        using var two = replica.Reader.TryPin(first);
        Assert.NotNull(one);
        Assert.NotNull(two);
        Assert.False(writer.TryPublish(scope, 1, null));
        var stopped = TariffArchive.Encode([writer.Read(scope)!, TariffPublication.Create(scope, 2, null)!]);
        Assert.False(replica.Announce(scope, stopped.Manifest with { Sha256 = new string('X',64) }));
        Assert.True(first.SameDefinition(replica.Reader.Read(scope)!.Active));
        Assert.True(replica.Announce(scope, stopped.Manifest));
        Assert.True(replica.Announce(scope, stopped.Manifest));
        Assert.Null(replica.Reader.TryPin(first));
        Assert.False(replica.Install(scope, stopped.Contents));
        foreach (var s in scopes.Skip(1))
        {
            Assert.Equal(first.Id, replica.Reader.Read(s)!.Active!.Id);
            Assert.True(writer.TryPublish(s, 1, null));
            var change = writer.Capture(s)!;
            Assert.True(replica.Announce(s, change.Manifest));
            Assert.True(replica.Install(s, change.Contents));
        }
        one.Dispose();
        Assert.False(writer.TryPublish(scope, 1, null));
        Assert.False(replica.Install(scope, stopped.Contents));
        two.Dispose();
        Assert.False(replica.Install(scope, stopped.Contents));
        Assert.True(writer.TryPublish(scope, 1, null));
        Assert.Equal(stopped.Manifest, writer.Capture(scope)!.Manifest);
        Assert.True(replica.Install(scope, stopped.Contents));
        var installed = replica.Reader.Read(scope);
        Assert.True(replica.Install(scope, stopped.Contents));
        Assert.Same(installed, replica.Reader.Read(scope));
        Assert.True(installed is { Revision: 2, Active: null });
    }
}

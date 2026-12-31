using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public async Task UndeliveredPublicationStopsAPreparedSelectionEvenAtAnEqualPrice()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var writer = new TariffSource([terms.Version], 2);
        var original = writer.Capture(scope)!;
        var replica = TariffSource.Replica.Create([scope], writer)!;
        Assert.True(replica.Announce(scope, original.Manifest));
        Assert.True(replica.Install(scope, original.Contents));
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, replica.Reader);
        var (_, request, prepared) = await ReadyAsync(terms, book);
        using var waiting = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(waiting);
        Assert.True(waiting.Current());
        var replacement = TariffVersion.Create(scope, Guid.NewGuid(), terms.Version.Currency, terms.Version.Rates)!;
        Assert.True(writer.TryPublish(scope, 1, replacement));
        // No announcement, same amount and different version. The writer has moved on.
        Assert.Equal(2, writer.Read(scope)!.Revision);
        Assert.Null(replica.Reader.Read(scope));
        Assert.Null(replica.Reader.TryPin(terms.Version));
        Assert.False(waiting.Current());
        Assert.False(waiting.Seal());
        Assert.False(replica.Install(scope, original.Contents));
        var revised = terms with { Version = replacement };
        Assert.Null(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.Null(await book.SearchAsync(Context, First, 3, 30, revised, Deadline, default));
        var fresh = writer.Capture(scope)!;
        Assert.True(replica.Announce(scope, fresh.Manifest));
        Assert.True(replica.Install(scope, fresh.Contents));
        var (_, _, selected) = await ReadyAsync(revised, book);
        Assert.Equal(prepared.Source.Offer.Price.MinorUnits, selected.Source.Offer.Price.MinorUnits);
        Assert.NotEqual(prepared.Source.Offer.Price.Id, selected.Source.Offer.Price.Id);
        Assert.False(waiting.Seal());
    }

    [Fact]
    public async Task PullRecoversMissedPauseAndResumeWithoutRevivingTheOldSelection()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var neighbor = scope with { VenueId = Guid.NewGuid() };
        var writer = new TariffSource([terms.Version,
            TariffVersion.Create(neighbor, terms.Version.Id, terms.Version.Currency, terms.Version.Rates)!], 3);
        var replica = TariffSource.Replica.Create([scope], writer)!;
        Assert.False(replica.Refresh(null));
        Assert.False(replica.Refresh(neighbor));
        Assert.False(TariffSource.Replica.Create([scope])!.Refresh(scope));
        Assert.True(replica.Refresh(scope));
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, replica.Reader);
        var (_, request, prepared) = await ReadyAsync(terms, book);
        Assert.True(replica.Refresh(scope));
        using var waiting = ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
            Context, request, PriceKey, prepared);
        Assert.NotNull(waiting);
        Assert.True(waiting.Current());
        Assert.True(writer.TryPublish(scope, 1, null));
        var paused = writer.Capture(scope)!;
        var next = TariffVersion.Create(scope, Guid.NewGuid(), terms.Version.Currency, terms.Version.Rates)!;
        Assert.True(writer.TryPublish(scope, 2, next));
        Assert.Null(replica.Reader.Read(scope));
        Assert.True(replica.Refresh(scope));
        Assert.Same(writer.Read(scope), replica.Reader.Read(scope));
        Assert.False(replica.Announce(scope, paused.Manifest));
        Assert.False(replica.Install(scope, paused.Contents));
        Assert.False(waiting.Current());
        Assert.False(waiting.Seal());
        var (_, _, revised) = await ReadyAsync(terms with { Version = next }, book);
        Assert.NotEqual(revised.Source.Offer.Price.Id, prepared.Source.Offer.Price.Id);
    }

    [Fact]
    public async Task DetachedReadersCannotConfirmOrSupplyAuthorityForEachOther()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var writer = new TariffSource([terms.Version], 2);
        var archive = writer.Capture(scope)!;
        var detached = TariffSource.Replica.Create([scope])!;
        Assert.True(detached.Announce(scope, archive.Manifest));
        Assert.True(detached.Install(scope, archive.Contents));
        Assert.True(terms.Version.SameDefinition(detached.Reader.Read(scope)!.Active));
        Assert.Null(detached.Reader.TryPin(terms.Version));
        using var offline = Npgsql.NpgsqlDataSource.Create("Host=localhost");
        var app = new ServiceBooking(calendar, offline, offline);
        Assert.Null(app.OpenOfferBook(clock, detached.Reader));
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, detached.Reader);
        Assert.Null(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        var connected = TariffSource.Replica.Create([scope], writer)!;
        Assert.NotNull(app.OpenOfferBook(clock, connected.Reader));
        Assert.Null(TariffSource.Replica.Create([scope], connected.Reader));
        Assert.Null(TariffSource.Replica.Create([scope], detached.Reader));
        Assert.Null(TariffSource.Replica.Create([scope], new TariffSource([terms.Version])));
        Assert.Null(TariffSource.Replica.Create([scope with { TenantId = Guid.NewGuid() }], writer));
        Assert.Null(TariffSource.Replica.Create([scope with { VenueId = Guid.NewGuid() }], writer));
        Assert.Null(TariffSource.Replica.Create([scope with { PlanId = Guid.NewGuid() }], writer));
    }

    [Fact]
    public void ConnectedReaderChecksTheWholeHistoryOnFirstInstall()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var writer = new TariffSource([terms.Version], 2);
        var other = TariffVersion.Create(scope, terms.Version.Id, terms.Version.Currency, [terms.Version.Rates[0]])!;
        var fork = new TariffSource([other], 2);
        var latest = TariffVersion.Create(scope, Guid.NewGuid(), terms.Version.Currency, terms.Version.Rates)!;
        Assert.True(writer.TryPublish(scope, 1, latest));
        Assert.True(fork.TryPublish(scope, 1, latest));
        var archive = fork.Capture(scope)!;
        var receiver = TariffSource.Replica.Create([scope], writer)!;
        Assert.True(receiver.Announce(scope, archive.Manifest));
        Assert.False(receiver.Install(scope, archive.Contents));
        Assert.Null(receiver.Reader.Read(scope));
        Assert.Null(receiver.Reader.TryPin(latest));
    }

    [Fact]
    public async Task ConcurrentPullsShareTheCurrentPublicationWithoutSharingCapturedBytes()
    {
        var first = Terms().Version;
        var scope = first.Scope;
        var writer = new TariffSource([first], 3);
        var readers = Enumerable.Range(0, 8).Select(_ => TariffSource.Replica.Create([scope], writer)!).ToArray();
        async Task PullAsync()
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var updates = readers.Select(async replica =>
            {
                await start.Task;
                Assert.True(replica.Refresh(scope));
                Assert.Same(writer.Read(scope), replica.Reader.Read(scope));
            }).ToArray();
            start.SetResult();
            await Task.WhenAll(updates);
        }
        await PullAsync();
        var initial = writer.Capture(scope)!;
        initial.Contents[0] ^= 1;
        Assert.False(readers[0].Install(scope, initial.Contents));
        Assert.True(readers[0].Install(scope, writer.Capture(scope)!.Contents));
        Assert.True(writer.TryPublish(scope, 1, null));
        await PullAsync();
        Assert.All(readers, reader => Assert.Null(reader.Reader.Read(scope)!.Active));
        var next = TariffVersion.Create(scope, Guid.NewGuid(), first.Currency, first.Rates)!;
        Assert.True(writer.TryPublish(scope, 2, next));
        await PullAsync();
        var latest = writer.Capture(scope)!;
        foreach (var reader in readers)
        {
            Assert.False(reader.Announce(scope, initial.Manifest));
            Assert.True(reader.Announce(scope, latest.Manifest));
            Assert.True(reader.Install(scope, latest.Contents));
            Assert.Same(next, reader.Reader.Read(scope)!.Active);
        }
    }

    [Fact]
    public void DirectPullCannotOverrideAConflictingOrNewerAnnouncement()
    {
        var first = Terms().Version;
        var scope = first.Scope;
        var writer = new TariffSource([first], 3);
        var replica = TariffSource.Replica.Create([scope], writer)!;
        Assert.True(replica.Refresh(scope));
        var next = TariffVersion.Create(scope, Guid.NewGuid(), first.Currency, first.Rates)!;
        var notice = TariffArchive.Encode([writer.Read(scope)!, TariffPublication.Create(scope, 2, next)!]);
        Assert.True(replica.Announce(scope, notice.Manifest));
        Assert.False(replica.Refresh(scope));
        Assert.Null(replica.Reader.Read(scope));
        Assert.True(writer.TryPublish(scope, 1, null));
        Assert.False(replica.Refresh(scope));
        Assert.False(replica.Install(scope, notice.Contents));
        Assert.Null(replica.Reader.Read(scope));
        Assert.True(writer.TryPublish(scope, 2, next));
        Assert.True(replica.Refresh(scope));
        Assert.Same(next, replica.Reader.Read(scope)!.Active);
        Assert.False(replica.Announce(scope, notice.Manifest));
    }

    [Fact]
    public async Task TwoReplicasKeepThePublisherOnOnePriceUntilBothCommitsReturn()
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var other = scope with { TenantId = Guid.NewGuid() };
        var neighbor = TariffVersion.Create(other, terms.Version.Id, terms.Version.Currency, terms.Version.Rates)!;
        var writer = new TariffSource([terms.Version, neighbor], 2);
        var data = writer.Capture(scope)!;
        async Task<ServiceOfferBook.PriceConfirmation> Prepare()
        {
            var replica = TariffSource.Replica.Create([scope], writer)!;
            Assert.True(replica.Announce(scope, data.Manifest));
            Assert.True(replica.Install(scope, data.Contents));
            var book = ServiceOfferBook.FromSource(calendar, source, source, clock, replica.Reader);
            var (_, request, prepared) = await ReadyAsync(terms, book);
            return ServiceOfferBook.PriceConfirmation.Begin(book, calendar, source,
                Context, request, PriceKey, prepared)!;
        }
        using var left = await Prepare();
        using var right = await Prepare();
        Assert.True(left.Seal());
        Assert.True(right.Seal());
        Assert.False(writer.TryPublish(scope, 1, null));
        Assert.True(writer.TryPublish(other, 1, null));
        await Task.Run(left.Dispose);
        left.Dispose();
        Assert.False(writer.TryPublish(scope, 1, null));
        await Task.Run(right.Dispose);
        Assert.True(writer.TryPublish(scope, 1, null));
        Assert.Equal(2, writer.Read(scope)!.Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndeliveredChangeDuringTheAvailabilityReadStopsAnOldAnswer(bool empty)
    {
        var terms = Terms();
        var scope = terms.Scope.Tariff;
        var writer = new TariffSource([terms.Version], 2);
        var archive = writer.Capture(scope)!;
        var replica = TariffSource.Replica.Create([scope], writer)!;
        Assert.True(replica.Announce(scope, archive.Manifest));
        Assert.True(replica.Install(scope, archive.Contents));
        var book = ServiceOfferBook.FromSource(calendar, source, source, clock, replica.Reader);
        if (empty) source.Indices = [];
        source.Wait = () => Assert.True(writer.TryPublish(scope, 1, null));
        Assert.Null(await book.SearchAsync(Context, First, 3, 30, terms, Deadline, default));
        Assert.Equal(2, writer.Read(scope)!.Revision);
    }
}

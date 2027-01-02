using System.Security.Cryptography;
using MiGO.Api.Modules.Pricing;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public void D5RecordedPublisherRestoresEveryPriceAndPauseWithoutSharingWriterAuthority()
    {
        var first = Terms().Version;
        var scope = first.Scope;
        var next = TariffVersion.Create(scope, Guid.NewGuid(), first.Currency, first.Rates)!;
        var publisher = new TariffSource([first], archiveCapacity: 4);
        Assert.True(publisher.TryPublish(scope, 1, next));
        Assert.False(publisher.TryPublish(scope, 2, first));
        Assert.True(publisher.TryPublish(scope, 2, null));
        var stopped = publisher.Capture(scope)!;
        Assert.False(publisher.TryPublish(scope, 3, null));
        var fresh = TariffVersion.Create(scope, Guid.NewGuid(), first.Currency, first.Rates)!;
        Assert.True(publisher.TryPublish(scope, 3, fresh));
        var latest = publisher.Capture(scope)!;
        Assert.Null(TariffArchive.Restore(scope, latest.Manifest, stopped.Contents));
        Assert.Null(TariffArchive.Restore(scope, stopped.Manifest, latest.Contents));
        var history = TariffArchive.Restore(scope, stopped.Manifest, stopped.Contents)!;
        Assert.Equal(3, history.Publications.Count);
        Assert.True(first.SameDefinition(history.Publications[0].Active));
        Assert.True(next.SameDefinition(history.Publications[1].Active));
        Assert.Null(history.Reader.Read(scope)!.Active);
        Assert.Null(history.Reader.Capture(scope));
        Assert.False(history.Reader.TryPublish(scope, 3, fresh));
        Assert.False(history.Reader.TrySynchronize(TariffPublication.Create(scope, 4, first)!));
        Assert.False(history.Reader.TrySynchronize(TariffPublication.Create(scope, 4, next)!));
        var resumed = TariffArchive.Restore(scope, latest.Manifest, latest.Contents)!;
        Array.Clear(latest.Contents);
        Assert.True(history.Reader.TrySynchronize(resumed.Publications[^1]));
        Assert.True(fresh.SameDefinition(history.Reader.Read(scope)!.Active));
        Assert.NotSame(fresh, history.Reader.Read(scope)!.Active);
        Assert.Null(history.Publications[^1].Active);
    }

    [Fact]
    public void D5ManifestAndAllScopeComponentsAreCheckedEvenWhenVersionAndPricesMatch()
    {
        var first = Terms().Version;
        var scope = first.Scope;
        Assert.Null(new TariffSource([first]).Capture(scope));
        Assert.Throws<ArgumentOutOfRangeException>(()=>new TariffSource([first], -1));
        Assert.Throws<ArgumentOutOfRangeException>(()=>new TariffSource([first], TariffArchive.MaxRevisions + 1));
        var issuer = new TariffSource([first], 1);
        Assert.Null(issuer.Capture(null));
        Assert.Null(issuer.Capture(default(TariffScope)));
        var archive = issuer.Capture(scope)!;
        var manifest = archive.Manifest;
        var bytes = archive.Contents;
        foreach (var other in new[] { scope with { TenantId = Guid.NewGuid() }, scope with { VenueId = Guid.NewGuid() },
                     scope with { PlanId = Guid.NewGuid() } })
        {
            var twin = TariffVersion.Create(other, first.Id, first.Currency, first.Rates)!;
            var neighbor = new TariffSource([twin], 1).Capture(other)!;
            Assert.Null(issuer.Capture(other));
            Assert.Null(TariffArchive.Restore(other, manifest, bytes));
            Assert.Null(TariffArchive.Restore(other, manifest with { Scope = other }, bytes));
            Assert.Null(TariffArchive.Restore(scope, manifest, neighbor.Contents));
        }
        Assert.Null(TariffArchive.Restore(null, manifest, bytes));
        Assert.Null(TariffArchive.Restore(scope, null, bytes));
        Assert.Null(TariffArchive.Restore(scope, manifest with { Version = null }, bytes));
        Assert.Null(TariffArchive.Restore(scope, manifest with { Revision = 2 }, bytes));
        Assert.Null(TariffArchive.Restore(scope, manifest with { Sha256 = null! }, bytes));
        Assert.Null(TariffArchive.Restore(scope, manifest, bytes.AsSpan(1)));
        bytes[^1] ^= 1;
        Assert.Null(TariffArchive.Restore(scope, manifest, bytes));
        Assert.NotNull(TariffArchive.Restore(scope, manifest, issuer.Capture(scope)!.Contents));
    }

    [Fact]
    public void D5MatchingChecksumDoesNotHideMissingRevisionsRepeatedIdsOrMalformedRows()
    {
        var original = Terms().Version;
        var scope = original.Scope;
        var first = TariffPublication.Create(scope, 1, original)!;
        var pause = TariffPublication.Create(scope, 2, null)!;
        var third = TariffPublication.Create(scope, 3, original)!;
        foreach (var invalid in new[] { TariffArchive.Encode([first, third]), TariffArchive.Encode([first, pause, third]),
                     TariffArchive.Encode([first, pause, TariffPublication.Create(scope, 3, null)!]),
                     TariffArchive.Encode([pause, first, third]) })
            Assert.Null(TariffArchive.Restore(scope, invalid.Manifest, invalid.Contents));
        var data = TariffArchive.Encode([first]);
        foreach (var bytes in new byte[][] { "{"u8.ToArray(), [..data.Contents, 32],
                     """{"Format":1,"Entries":[null]}"""u8.ToArray(),
                     """{"Format":1,"Format":1,"Entries":[]}"""u8.ToArray() })
        {
            var updated = data.Manifest with { Length=bytes.Length, Sha256=Convert.ToHexString(SHA256.HashData(bytes)) };
            Assert.Null(TariffArchive.Restore(scope, updated, bytes));
        }
    }

    [Fact]
    public async Task D5CaptureDuringAChangeAlwaysYieldsOneCompleteHistory()
    {
        var first = Terms().Version;
        var scope = first.Scope;
        var source = new TariffSource([first], TariffArchive.MaxRevisions);
        var next = TariffVersion.Create(scope, Guid.NewGuid(), first.Currency, first.Rates)!;
        var write = Task.Run(()=>source.TryPublish(scope, 1, next));
        var snapshot = Task.Run(()=>source.Capture(scope)!);
        await Task.WhenAll(write, snapshot);
        Assert.True(await write);
        var data = await snapshot;
        var restored = TariffArchive.Restore(scope, data.Manifest, data.Contents)!;
        var expected = data.Manifest.Revision == 1 ? first : next;
        Assert.InRange(data.Manifest.Revision, 1, 2);
        Assert.Equal(data.Manifest.Revision, restored.Publications.Count);
        Assert.True(expected.SameDefinition(restored.Reader.Read(scope)!.Active));
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class ServiceHistoryReloadTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid(), Venue = Guid.NewGuid();
    private static readonly Guid Court = Guid.NewGuid(), Other = Guid.NewGuid(), Number = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2044, 1, 15, 9, 5, 0, TimeSpan.FromHours(1));
    private static readonly HistoryVenue Berlin = new(A, Venue, "Берлин", "Europe/Berlin", [Court, Other]);
    private static readonly HistoryVenue Swapped = Berlin with { Courts = [Other, Court] };
    private static readonly HistoryVenue West = Berlin with { Tenant = B };
    private static readonly VerifiedVenueCalendarContext Staff = new("fixture-a",
        new(Guid.NewGuid(), new(A, Guid.NewGuid())));
    private static readonly VerifiedVenueCalendarContext Colleague = new("fixture-b",
        new(Guid.NewGuid(), new(B, Staff.Session.Scope.AccountId)));
    private static JsonElement When(int court) => JsonSerializer.SerializeToElement(
        new object[] { court, "2044-01-15T09:05:00.000000+01:00" });
    private static JsonElement ByNumber => JsonSerializer.SerializeToElement(new[] { Number });

    private sealed class Reader : IServiceHistoryAccess
    {
        internal readonly TaskCompletionSource Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        internal bool Pause;
        internal Guid? FailingClub;

        public async ValueTask<Guid[]?> AllowedAsync(VerifiedVenueCalendarContext actor,
            HistoryVenue[] candidates, CancellationToken ct)
        {
            Assert.Equal(actor.Session.Scope.TenantId, Assert.Single(candidates).Tenant);
            if (Pause) await Block.Task.WaitAsync(ct);
            return [Venue];
        }

        public async ValueTask<ServiceHistoryLookup> LookupAsync(VerifiedVenueCalendarContext actor,
            ServiceHistoryQuery query, CancellationToken ct)
        {
            Assert.Equal(actor.Session.Scope.TenantId, query.Site!.Tenant);
            Calls++;
            if (Pause) await Block.Task.WaitAsync(ct);
            return new(new(Venue, Number, Court, null, Start, Start.AddMinutes(45), Berlin.Zone, "XXX",
                actor == Staff ? 1100 : 1800), actor.Session.Scope.TenantId == FailingClub);
        }
    }

    [Fact]
    public async Task FailedLookupDiscardsPartialDataAndRetryKeepsClubsSeparate()
    {
        var reader = new Reader { FailingClub = A };
        var directory = new ServiceHistoryDirectory(reader, [Berlin, West]);
        var a = await SiteAsync(directory, Staff);
        var b = await SiteAsync(directory, Colleague);
        var failed = await directory.FindAsync(Staff, a.Key, When(1), default);
        Assert.True(failed is { Unavailable: true, Receipt: null });
        Assert.Equal(new ServiceHistoryRead.Reply(null), await directory.FindAsync(Colleague, a.Key, When(1), default));
        Assert.Equal(1, reader.Calls);
        Assert.Equal("1800", (await directory.FindAsync(Colleague, b.Key, When(1), default))!.Receipt!.MinorUnits);
        reader.FailingClub = null;
        var retry = await directory.FindAsync(Staff, a.Key, When(1), default);
        Assert.True(retry is { Unavailable: false, Receipt.MinorUnits: "1100" });
        Assert.Equal(3, reader.Calls);
    }

    private static MemoryStream FileFor(params HistoryVenue[] venues) =>
        new(JsonSerializer.SerializeToUtf8Bytes(new { version = 1, venues }, JsonSerializerOptions.Web));

    private static bool Publish(ServiceHistoryDirectory directory, long expected, params HistoryVenue[] venues)
    {
        using var source = FileFor(venues);
        return directory.TryReload(A, expected, source);
    }

    private static async Task<ServiceHistoryDirectory.Site> SiteAsync(ServiceHistoryDirectory directory,
        VerifiedVenueCalendarContext actor) => Assert.Single((await directory.ListAsync(actor, default))!);

    private sealed class ClubFiles(DirectoryInfo? existing = null) : IDisposable
    {
        internal readonly DirectoryInfo Root = existing ?? Directory.CreateTempSubdirectory("migo-court-order-");
        internal string PathFor(Guid tenant, int revision = 1) =>
            Path.Combine(Root.FullName, $"{tenant:N}.courts.json") + (revision % 2 == 0 ? ".alternate" : "");

        internal ServiceHistoryDirectory Open(Reader reader, HistoryVenue? first = null)
        {
            using var source = FileFor(first ?? Berlin, West);
            return ServiceHistoryCatalog.Load(reader, source, Root);
        }

        internal ServiceHistoryDirectory Provision()
        {
            var editor = Open(new Reader());
            Assert.True(editor.InitializeOrder(A));
            Assert.True(editor.InitializeOrder(B));
            return editor;
        }

        internal ServiceHistoryDirectory Resume(Reader reader,
            IReadOnlyDictionary<Guid, HistoryOrderFile.Checkpoint> handover, HistoryVenue? first = null)
        {
            using var source = FileFor(first ?? Berlin, West);
            return ServiceHistoryCatalog.Resume(reader, source, Root, handover);
        }

        public void Dispose()
        {
            foreach (var tenant in new[] { A, B })
            {
                File.Delete(PathFor(tenant));
                File.Delete(PathFor(tenant, 2));
                File.Delete(PathFor(tenant) + ".current");
                File.Delete(PathFor(tenant) + ".lock");
            }
            Root.Delete();
        }
    }

    [Fact]
    public async Task ArchiveRebuildsThePublishedCourtOrderAfterAllWorkingFilesDisappear()
    {
        using var vault = new OrderVault();
        string digest;
        ServiceHistoryDirectory.Site original, changed, west;
        IReadOnlyDictionary<Guid, HistoryOrderFile.Checkpoint> confirmed;
        using (var files = new ClubFiles())
        {
            var editor = files.Provision();
            original = await SiteAsync(editor, Staff);
            west = await SiteAsync(editor, Colleague);
            Assert.True(Publish(editor, 1, Swapped));
            changed = await SiteAsync(editor, Staff);
            confirmed = editor.CaptureOrdersForHandover()!;
            digest = Assert.IsType<string>(editor.BackupOrders(vault.Copy));
            Assert.Equal(64, digest.Length);
            Assert.True(editor.MatchesOrderBackup(digest));
            Assert.True(Publish(editor, 2, Berlin));
            Assert.False(editor.MatchesOrderBackup(digest));
            Assert.Null(editor.BackupOrders(vault.Copy));
            Assert.Equal(digest, vault.Digest());
            Assert.False(editor.RestoreOrders(vault.Copy, digest, vault.Target));
        }
        var archive = File.ReadAllText(vault.Copy.FullName);
        Assert.DoesNotContain("\"name\"", archive);
        Assert.DoesNotContain("\"zone\"", archive);
        Assert.DoesNotContain(Staff.Session.Scope.AccountId.ToString(), archive);
        Assert.DoesNotContain(Number.ToString(), archive);
        Assert.DoesNotContain(changed.Key.ToString(), archive);
        Assert.True(vault.Restore(digest));
        using var restored = new ClubFiles(vault.Target);
        var cold = restored.Open(new Reader());
        Assert.True(cold.MatchesOrderBackup(digest));
        Assert.True(cold.MatchesHandover(confirmed));
        Assert.Equal(changed, await SiteAsync(cold, Staff));
        Assert.Equal(west, await SiteAsync(cold, Colleague));
        Assert.Null((await cold.FindAsync(Staff, original.Key, ByNumber, default))!.Receipt);
        Assert.Equal(2, (await cold.FindAsync(Staff, changed.Key, When(2), default))!.Receipt!.Court);
        Assert.Equal("1800", (await cold.FindAsync(Colleague, west.Key, ByNumber, default))!.Receipt!.MinorUnits);
        Assert.True(Publish(cold, 2, Berlin));
        Assert.False(cold.MatchesOrderBackup(digest));
        Assert.False(vault.Restore(digest));
        Assert.Equal(3, restored.Open(new Reader()).Revision(A));
        Assert.Equal(1, cold.Revision(B));
        Assert.Equal(digest, vault.Digest());
    }

    [Fact]
    public void BackupRejectsAnIncompleteOrBusySourceAndAnUntrustedOrOccupiedDestination()
    {
        using var files = new ClubFiles();
        using var vault = new OrderVault();
        var editor = files.Provision();
        var partial = files.Resume(new Reader(), new Dictionary<Guid, HistoryOrderFile.Checkpoint>
            { [A] = editor.LastSeenOrders()[A] });
        Assert.Null(partial.BackupOrders(vault.Copy));
        using (File.Open(files.PathFor(B) + ".lock", FileMode.Open, FileAccess.Write, FileShare.None))
            Assert.Null(editor.BackupOrders(vault.Copy));
        Assert.Empty(vault.Root.EnumerateFileSystemInfos());
        var inside = new FileInfo(Path.Combine(files.Root.FullName, "backup.json"));
        Assert.Null(editor.BackupOrders(inside));
        Assert.False(inside.Exists);
        var first = Assert.IsType<string>(editor.BackupOrders(vault.Copy));
        var original = File.ReadAllBytes(vault.Copy.FullName);
        File.Delete(vault.Copy.FullName);
        Assert.True(Publish(editor, 1, Swapped));
        var second = Assert.IsType<string>(editor.BackupOrders(vault.Copy));
        Assert.NotEqual(first, second);
        File.WriteAllBytes(vault.Copy.FullName, original);
        Assert.False(vault.Restore(second));
        Assert.False(vault.Restore(first, Berlin with { Name = "Изменено" }));
        Assert.False(Path.Exists(vault.Target.FullName));
        vault.Target.Create();
        Assert.False(vault.Restore(first));
        Assert.Empty(vault.Target.EnumerateFileSystemInfos());
        vault.Target.Delete();
        Assert.True(editor.MatchesHandover(editor.LastSeenOrders()));
    }

    [Fact]
    public async Task InterruptedWestPublicationDoesNotQualifyAWholeCatalogOrAllowRepairInPlace()
    {
        using var source = new ClubFiles();
        using var vault = new OrderVault();
        var editor = source.Provision();
        Assert.True(Publish(editor, 1, Swapped));
        var expected = editor.CaptureOrdersForHandover()!;
        static string[] Image(DirectoryInfo directory) => directory.EnumerateFiles()
            .OrderBy(f => f.Name).Select(f => f.Name + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.FullName))))
            .ToArray();
        var before = Image(source.Root);
        var digest = Assert.IsType<string>(editor.BackupOrders(vault.Copy));

        // Simulate process exit after both active slots and only A's publication.
        // Both lock files exist. A alone is still readable, but the set is incomplete.
        vault.Target.Create();
        using var interrupted = new ClubFiles(vault.Target);
        foreach (var tenant in new[] { A, B })
        {
            var revision = tenant == A ? 2 : 1;
            File.Copy(source.PathFor(tenant, revision), interrupted.PathFor(tenant, revision));
            File.Copy(source.PathFor(tenant) + ".lock", interrupted.PathFor(tenant) + ".lock");
        }
        File.Copy(source.PathFor(A) + ".current", interrupted.PathFor(A) + ".current");
        var partial = Image(interrupted.Root);
        var cold = interrupted.Open(new Reader());
        Assert.Equal(2, cold.Revision(A));
        Assert.Null(await cold.ListAsync(Colleague, default));
        Assert.False(cold.MatchesHandover(expected));
        Assert.False(cold.MatchesOrderBackup(digest));
        Assert.False(vault.Restore(digest));

        var target = new DirectoryInfo(Path.Combine(vault.Root.FullName, "retry"));
        using var seed = FileFor(Berlin, West);
        Assert.True(ServiceHistoryCatalog.Load(new Reader(), seed).RestoreOrders(vault.Copy, digest, target));
        using var retried = new ClubFiles(target);
        var ready = retried.Open(new Reader());
        Assert.True(ready.MatchesHandover(expected));
        Assert.True(ready.MatchesOrderBackup(digest));
        Assert.Equal(await SiteAsync(editor, Colleague), await SiteAsync(ready, Colleague));
        Assert.Equal(before, Image(source.Root));
        Assert.Equal(partial, Image(interrupted.Root));
        Assert.Equal(digest, vault.Digest());
    }

    [Fact]
    public void RestoredOrdersRequireTheOriginalNameZoneAndCourtCountForTheSecondClub()
    {
        using var files = new ClubFiles();
        using var vault = new OrderVault();
        var editor = files.Provision();
        Assert.True(Publish(editor, 1, Swapped));
        var digest = Assert.IsType<string>(editor.BackupOrders(vault.Copy));
        foreach (var changed in new[]
        {
            West with { Name = "Запад" }, West with { Zone = "UTC" }, West with { Courts = [Court] }
        })
        {
            using var seed = FileFor(Berlin, changed);
            var catalog = ServiceHistoryCatalog.Load(new Reader(), seed);
            Assert.False(catalog.RestoreOrders(vault.Copy, digest, vault.Target));
            Assert.False(Path.Exists(vault.Target.FullName));
            Assert.Equal(digest, vault.Digest());
        }
        Assert.True(vault.Restore(digest));
        using var recovered = new ClubFiles(vault.Target);
        Assert.True(recovered.Open(new Reader()).MatchesOrderBackup(digest));
    }

    [Fact]
    public void InvalidLastClubCannotPublishAPartialArchiveOrLeaveStagedOrders()
    {
        using var files = new ClubFiles();
        using var vault = new OrderVault();
        var editor = files.Provision();
        var captured = editor.BackupOrders(vault.Copy);
        Assert.NotNull(captured);
        var bytes = File.ReadAllBytes(vault.Copy.FullName);
        void Reject(byte[] data)
        {
            File.WriteAllBytes(vault.Copy.FullName, data);
            Assert.False(vault.Restore(vault.Digest()));
            Assert.False(Path.Exists(vault.Target.FullName));
            Assert.Equal(vault.Copy.FullName, Assert.Single(vault.Root.EnumerateFileSystemInfos()).FullName);
        }
        Reject([]);
        Reject(bytes[..^1]);
        Reject([.. bytes, 32]);
        Reject(new byte[2 * 1024 * 1024 + 1]);
        foreach (Action<JsonArray> damage in new Action<JsonArray>[]
        {
            clubs => clubs.RemoveAt(1),
            clubs => clubs[1] = null,
            clubs => clubs[1] = clubs[0]!.DeepClone(),
            clubs => clubs[1]!["proof"]!["revision"] = 0,
            clubs => clubs[1]!["proof"]!["checksum"] = new string('A', 64),
            clubs => clubs[1]!["courts"]![0] = null,
            clubs => clubs[1]!["courts"]![0]![0] = Guid.NewGuid(),
            clubs => clubs[1]!["path"] = "unused"
        })
        {
            var document = JsonNode.Parse(bytes)!;
            damage(document["clubs"]!.AsArray());
            Reject(JsonSerializer.SerializeToUtf8Bytes(document));
        }
        File.WriteAllBytes(vault.Copy.FullName, bytes);
        Assert.True(vault.Restore(captured));
        using var ready = new ClubFiles(vault.Target);
        Assert.True(ready.Open(new Reader()).MatchesHandover(editor.LastSeenOrders()));
    }

    private sealed class OrderVault : IDisposable
    {
        internal readonly DirectoryInfo Root = Directory.CreateTempSubdirectory("migo-order-vault-");
        internal FileInfo Copy => new(Path.Combine(Root.FullName, "orders.json"));
        internal DirectoryInfo Target => new(Path.Combine(Root.FullName, "recovered"));
        internal string Digest() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Copy.FullName)));

        internal bool Restore(string digest, HistoryVenue? first = null)
        {
            using var seed = FileFor(first ?? Berlin, West);
            return ServiceHistoryCatalog.Load(new Reader(), seed).RestoreOrders(Copy, digest, Target);
        }

        public void Dispose()
        {
            File.Delete(Copy.FullName);
            Root.Delete();
        }
    }

    [Fact]
    public async Task SecondInstanceAndRestartUseThePublishedClubOrder()
    {
        using var files = new ClubFiles();
        var editor = files.Provision();
        var desk = files.Open(new Reader());
        var first = await SiteAsync(desk, Staff);
        var other = await SiteAsync(desk, Colleague);
        var original = (await desk.FindAsync(Staff, first.Key, When(1), default))!.Receipt!;
        Assert.Equal("1100", original.MinorUnits);
        Assert.True(Publish(editor, 1, Swapped));
        var current = await SiteAsync(editor, Staff);
        Assert.NotEqual(first.Key, current.Key);
        foreach (var reader in new[] { desk, files.Open(new Reader()) })
        {
            Assert.Equal(2, reader.Revision(A));
            Assert.Equal(current, await SiteAsync(reader, Staff));
            Assert.Null((await reader.FindAsync(Staff, first.Key, ByNumber, default))!.Receipt);
            Assert.Null((await reader.FindAsync(Staff, current.Key, When(1), default))!.Receipt);
            Assert.Equal(original with { Court = 2 }, (await reader.FindAsync(Staff, current.Key, When(2), default))!.Receipt);
            Assert.Equal(original with { Court = 2 }, (await reader.FindAsync(Staff, current.Key, ByNumber, default))!.Receipt);
            Assert.Equal(1, reader.Revision(B));
            Assert.Equal(other, await SiteAsync(reader, Colleague));
            Assert.Equal("1800", (await reader.FindAsync(Colleague, other.Key, When(1), default))!.Receipt!.MinorUnits);
        }
    }

    [Fact]
    public async Task AnotherInstanceCanInvalidatePendingRepliesEvenIfTheOrderIsRestored()
    {
        var reader = new Reader();
        using var files = new ClubFiles();
        var editor = files.Provision();
        var desk = files.Open(reader);
        var site = await SiteAsync(desk, Staff);
        var other = await SiteAsync(desk, Colleague);
        reader.Pause = true;
        var list = desk.ListAsync(Staff, default);
        var receipt = desk.FindAsync(Staff, site.Key, ByNumber, default);
        var independent = desk.FindAsync(Colleague, other.Key, When(1), default);
        Assert.True(Publish(editor, 1, Swapped));
        Assert.True(Publish(editor, 2, Berlin));
        reader.Block.SetResult();
        Assert.Null(await list);
        Assert.Null((await receipt)!.Receipt);
        Assert.Equal("1800", (await independent)!.Receipt!.MinorUnits);
        Assert.Equal(3, desk.Revision(A));
        Assert.Equal(site, await SiteAsync(desk, Staff));
        Assert.False(Publish(desk, 1, Swapped));
        Assert.Equal("1100", (await desk.FindAsync(Staff, site.Key, ByNumber, default))!.Receipt!.MinorUnits);
    }

    [Fact]
    public async Task OrderFailureDuringFinalSessionCheckSuppressesTheLoadedReceipt()
    {
        using var files = new ClubFiles();
        var editor = files.Provision();
        var desk = files.Open(new Reader());
        var site = await SiteAsync(desk, Staff);
        var revision = desk.Revision(A);
        var receipt = await desk.FindAsync(Staff, site.Key, ByNumber, default);
        Assert.NotNull(receipt);
        Assert.Equal("1100", receipt.Receipt!.MinorUnits);
        var marker = files.PathFor(A) + ".current";
        var saved = File.ReadAllBytes(marker);
        File.WriteAllBytes(marker, []);
        Assert.True(desk.Revalidate(A, revision, receipt) is { Unavailable: true, Receipt: null });
        File.WriteAllBytes(marker, saved);
        Assert.True(desk.Revalidate(A, 0, receipt) is { Unavailable: true, Receipt: null });
        Assert.Equal(receipt, desk.Revalidate(A, revision, receipt));
        Assert.True(Publish(editor, revision, Swapped));
        Assert.Equal(new ServiceHistoryRead.Reply(null), desk.Revalidate(A, revision, receipt));
        Assert.Equal(new ServiceHistoryRead.Reply(null), desk.Revalidate(Guid.NewGuid(), revision, receipt));
    }

    [Fact]
    public async Task FailedOrderReadBeforeOrDuringLookupAllowsRetry()
    {
        using var files = new ClubFiles();
        var editor = files.Provision();
        var reader = new Reader();
        var desk = files.Open(reader);
        var first = await SiteAsync(desk, Staff);
        var west = await SiteAsync(desk, Colleague);
        reader.Pause = true;
        var pending = desk.FindAsync(Staff, first.Key, When(1), default);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, reader.Calls);
        var marker = files.PathFor(A) + ".current";
        var saved = File.ReadAllBytes(marker);
        File.WriteAllBytes(marker, []);
        reader.Block.SetResult();
        Assert.True(await pending is { Unavailable: true, Receipt: null });
        Assert.True(await desk.FindAsync(Staff, first.Key, ByNumber, default) is { Unavailable: true, Receipt: null });
        Assert.Equal(1, reader.Calls);
        Assert.Equal("1800", (await desk.FindAsync(Colleague, west.Key, ByNumber, default))!.Receipt!.MinorUnits);
        Assert.Equal(new ServiceHistoryRead.Reply(null), await desk.FindAsync(Colleague, first.Key, ByNumber, default));
        File.WriteAllBytes(marker, saved);
        Assert.True(await desk.FindAsync(Staff, first.Key, When(1), default) is
            { Unavailable: false, Receipt: { Court: 1, MinorUnits: "1100" } });
        Assert.True(Publish(editor, 1, Swapped));
        Assert.Equal(new ServiceHistoryRead.Reply(null), await desk.FindAsync(Staff, first.Key, When(1), default));
        Assert.Equal(3, reader.Calls);
    }

    [Fact]
    public async Task MissingInvalidOrRolledBackOrdersDoNotFallBackToAStaleDesk()
    {
        using var files = new ClubFiles();
        var reader = new Reader();
        var desk = files.Open(reader);
        Assert.Null(await desk.ListAsync(Staff, default));
        Assert.False(Publish(desk, 1, Swapped));
        var editor = files.Provision();
        var west = await SiteAsync(desk, Colleague);
        var path = files.PathFor(A, 2);
        var first = File.ReadAllBytes(files.PathFor(A));
        Assert.True(Publish(editor, 1, Swapped));
        var current = File.ReadAllBytes(path);
        var key = (await SiteAsync(desk, Staff)).Key;
        var damaged = (byte[])current.Clone();
        damaged[^3] = damaged[^3] == '0' ? (byte)'1' : (byte)'0';
        foreach (var bad in new[] { first, File.ReadAllBytes(files.PathFor(B)), damaged,
            current[..^1], new byte[128 * 1024 + 1], "{}"u8.ToArray() })
        {
            File.WriteAllBytes(path, bad);
            Assert.Equal(0, desk.Revision(A));
            Assert.Null(await desk.ListAsync(Staff, default));
            Assert.True(await desk.FindAsync(Staff, key, ByNumber, default) is { Unavailable: true, Receipt: null });
            Assert.False(Publish(desk, 2, Berlin));
            Assert.Equal(west, await SiteAsync(desk, Colleague));
        }
        File.Delete(path);
        Assert.True(await desk.FindAsync(Staff, key, ByNumber, default) is { Unavailable: true, Receipt: null });
        Assert.False(desk.InitializeOrder(A));
        Assert.Null(await files.Open(new Reader()).ListAsync(Staff, default));
        Assert.Equal(0, reader.Calls);
        File.WriteAllBytes(path, current);
        Assert.Equal(2, desk.Revision(A));
        Assert.Equal(2, (await desk.FindAsync(Staff, key, ByNumber, default))!.Receipt!.Court);
        foreach (var different in new[] { Swapped, Berlin with { Name = "Зал" },
            Berlin with { Zone = "UTC" }, Berlin with { Courts = [Court, Guid.NewGuid()] } })
        {
            var incompatible = files.Open(new Reader(), different);
            Assert.Null(await incompatible.ListAsync(Staff, default));
            Assert.False(Publish(incompatible, 2, Berlin));
            Assert.Equal(west, await SiteAsync(incompatible, Colleague));
        }
    }

    [Fact]
    public async Task ReopenIgnoresUncommittedSlotAndRequiresThePublicationRecord()
    {
        using var files = new ClubFiles();
        using var staged = new ClubFiles();
        var editor = files.Provision();
        var original = await SiteAsync(editor, Staff);
        var west = await SiteAsync(editor, Colleague);
        var other = staged.Provision();
        Assert.True(Publish(other, 1, Swapped));
        // Simulate exit between the two renames. This is a complete, valid new
        // order for this exact seed, but the publication is still at revision 1.
        File.Copy(staged.PathFor(A, 2), files.PathFor(A, 2));
        var cold = files.Open(new Reader());
        Assert.Equal(1, cold.Revision(A));
        Assert.Equal(original, await SiteAsync(cold, Staff));
        Assert.True(Publish(cold, 1, Swapped));
        Assert.Equal(2, editor.Revision(A));
        var marker = files.PathFor(A) + ".current";
        var committed = File.ReadAllBytes(marker);
        foreach (var bad in new byte[]?[] { null, [], committed[..^1], new byte[257],
                     File.ReadAllBytes(files.PathFor(B) + ".current") })
        {
            if (bad is null) File.Delete(marker);
            else File.WriteAllBytes(marker, bad);
            var fresh = files.Open(new Reader());
            Assert.Null(await fresh.ListAsync(Staff, default));
            Assert.False(fresh.InitializeOrder(A));
            Assert.False(Publish(fresh, 2, Berlin));
            Assert.Equal(west, await SiteAsync(fresh, Colleague));
        }
        File.WriteAllBytes(marker, committed);
        Assert.Equal(2, files.Open(new Reader()).Revision(A));
        Assert.True(Publish(editor, 2, Berlin));
        Assert.Equal(3, cold.Revision(A));
        Assert.Equal(original, await SiteAsync(cold, Staff));
    }

    [Fact]
    public async Task EarlierPublicationMarkerNeedsAnIndependentRevisionAfterRestart()
    {
        using var files = new ClubFiles();
        var editor = files.Provision();
        var warm = files.Open(new Reader());
        var west = await SiteAsync(warm, Colleague);
        var marker = files.PathFor(A) + ".current";
        Assert.True(Publish(editor, 1, Swapped));
        var earlier = File.ReadAllBytes(marker);
        var swapped = await SiteAsync(warm, Staff);
        Assert.True(Publish(editor, 2, Berlin));
        var latest = File.ReadAllBytes(marker);
        Assert.Equal(3, warm.Revision(A));

        // The second slot is still intact. To a new reader this is indistinguishable
        // from an exit just before committing revision 3. Only a warm reader saw 3.
        File.WriteAllBytes(marker, earlier);
        Assert.Null(await warm.ListAsync(Staff, default));
        Assert.False(Publish(warm, 2, Berlin));
        var cold = files.Open(new Reader());
        Assert.Equal(2, cold.Revision(A));
        Assert.Equal(swapped, await SiteAsync(cold, Staff));
        Assert.Equal(2, (await cold.FindAsync(Staff, swapped.Key, ByNumber, default))!.Receipt!.Court);
        var history = new Reader();
        var resumed = files.Resume(history, warm.LastSeenOrders());
        Assert.Equal(0, resumed.Revision(A));
        Assert.Null(await resumed.ListAsync(Staff, default));
        Assert.Null((await resumed.FindAsync(Staff, swapped.Key, ByNumber, default))!.Receipt);
        Assert.False(Publish(resumed, 2, Berlin));
        Assert.Equal(0, history.Calls);
        Assert.Equal(3, resumed.LastSeenOrders()[A].Revision);
        foreach (var reader in new[] { warm, cold, resumed })
        {
            Assert.Equal(1, reader.Revision(B));
            Assert.Equal(west, await SiteAsync(reader, Colleague));
            Assert.Equal("1800", (await reader.FindAsync(Colleague, west.Key, ByNumber, default))!.Receipt!.MinorUnits);
        }

        File.WriteAllBytes(marker, latest);
        foreach (var reader in new[] { warm, cold, resumed })
        {
            Assert.Equal(3, reader.Revision(A));
            Assert.Null((await reader.FindAsync(Staff, swapped.Key, ByNumber, default))!.Receipt);
        }
        Assert.True(Publish(resumed, 3, Swapped));
        Assert.Equal(4, warm.Revision(A));
        Assert.Equal(4, resumed.LastSeenOrders()[A].Revision);
        Assert.Equal(1, resumed.LastSeenOrders()[B].Revision);
    }

    [Fact]
    public async Task HandoverNeedsIndependentValidEvidenceForEachClub()
    {
        using var files = new ClubFiles();
        var editor = files.Provision();
        var west = await SiteAsync(editor, Colleague);
        var snapshot = editor.LastSeenOrders();
        Assert.True(Publish(editor, 1, Swapped));
        Assert.Equal(1, snapshot[A].Revision);
        var next = files.Resume(new Reader(), snapshot);
        Assert.Equal(2, next.Revision(A));
        var current = next.LastSeenOrders()[A];
        Assert.Equal(2, current.Revision);
        Assert.Equal(snapshot[B], next.LastSeenOrders()[B]);
        Assert.Empty(files.Open(new Reader()).LastSeenOrders());
        var paused = files.Resume(new Reader(), new Dictionary<Guid, HistoryOrderFile.Checkpoint>());
        Assert.Null(await paused.ListAsync(Staff, default));
        Assert.Null(await paused.ListAsync(Colleague, default));
        Assert.Throws<ArgumentNullException>(() => files.Resume(new Reader(), null!));

        foreach (var invalid in new HistoryOrderFile.Checkpoint?[]
        {
            null, snapshot[B], current with { Revision = 0 }, current with { Revision = -1 },
            current with { Checksum = new string('x', 64) }, current with { Checksum = "" },
            current with { Catalog = "different" }
        })
        {
            var input = new Dictionary<Guid, HistoryOrderFile.Checkpoint> { [B] = snapshot[B] };
            if (invalid is not null) input[A] = invalid;
            var resumed = files.Resume(new Reader(), input);
            input[A] = current;
            Assert.Null(await resumed.ListAsync(Staff, default));
            Assert.False(resumed.InitializeOrder(A));
            Assert.False(Publish(resumed, 2, Berlin));
            Assert.Equal(west, await SiteAsync(resumed, Colleague));
        }
    }

    [Fact]
    public async Task RecheckAllClubsAfterASecondPublisherChangedOneDuringHandover()
    {
        using var files = new ClubFiles();
        var editor = files.Provision();
        Assert.True(Publish(editor, 1, Swapped));
        var old = files.Open(new Reader());
        Assert.Empty(old.LastSeenOrders());
        var seen = old.CaptureOrdersForHandover()!;
        Assert.Equal(2, seen[A].Revision);
        Assert.Equal(1, seen[B].Revision);
        var next = files.Resume(new Reader(), seen);
        Assert.True(next.MatchesHandover(seen));
        Assert.True(Publish(editor, 2, Berlin));
        Assert.Equal(2, old.LastSeenOrders()[A].Revision);
        Assert.False(next.MatchesHandover(seen));
        Assert.Equal(3, next.Revision(A));
        Assert.Equal(1, next.Revision(B));
        var current = old.CaptureOrdersForHandover()!;
        Assert.Equal(3, current[A].Revision);
        Assert.Equal(seen[B], current[B]);
        Assert.True(next.MatchesHandover(current));

        var partial = new Dictionary<Guid, HistoryOrderFile.Checkpoint> { [A] = current[A] };
        var one = files.Resume(new Reader(), partial);
        Assert.Equal(3, one.Revision(A));
        Assert.NotNull(await one.ListAsync(Staff, default));
        Assert.Null(await one.ListAsync(Colleague, default));
        Assert.Null(one.CaptureOrdersForHandover());
        Assert.False(one.MatchesHandover(current));
        Assert.False(next.MatchesHandover(null));
        Assert.False(next.MatchesHandover(partial));
        partial[B] = current[A];
        Assert.False(next.MatchesHandover(partial));
        partial[B] = current[B];
        partial[Guid.NewGuid()] = current[B];
        Assert.False(next.MatchesHandover(partial));
    }

    [Fact]
    public async Task FailedGroupCaptureReleasesEveryLeaseAndDoesNotInterruptOtherReads()
    {
        using var files = new ClubFiles();
        var editor = files.Provision();
        var snapshot = editor.CaptureOrdersForHandover()!;
        var reader = files.Resume(new Reader(), snapshot);
        var west = await SiteAsync(reader, Colleague);
        var last = A.CompareTo(B) > 0 ? A : B;
        var first = last == A ? B : A;
        using (File.Open(files.PathFor(last) + ".lock", FileMode.Open, FileAccess.Write, FileShare.None))
        {
            Assert.Null(editor.CaptureOrdersForHandover());
            Assert.False(reader.MatchesHandover(snapshot));
            Assert.Equal(west, await SiteAsync(reader, Colleague));
            using var released = File.Open(files.PathFor(first) + ".lock", FileMode.Open, FileAccess.Write, FileShare.None);
        }
        Assert.True(reader.MatchesHandover(snapshot));
        var marker = files.PathFor(A) + ".current";
        var saved = File.ReadAllBytes(marker);
        File.WriteAllBytes(marker, []);
        Assert.Null(editor.CaptureOrdersForHandover());
        Assert.False(reader.MatchesHandover(snapshot));
        Assert.Equal(west, await SiteAsync(reader, Colleague));
        File.WriteAllBytes(marker, saved);
        Assert.True(reader.MatchesHandover(snapshot));
        Assert.True(Publish(editor, 1, Swapped));
    }

    [Fact]
    public async Task HandoverCannotProvisionLostOrdersOrAcceptANewBaseline()
    {
        using var files = new ClubFiles();
        using var empty = new ClubFiles();
        var source = files.Provision();
        Assert.True(Publish(source, 1, Swapped));
        var west = await SiteAsync(source, Colleague);
        var handover = source.LastSeenOrders();
        var unavailable = empty.Resume(new Reader(), handover);
        Assert.False(unavailable.InitializeOrder(A));
        Assert.False(unavailable.InitializeOrder(B));
        Assert.Empty(empty.Root.EnumerateFiles());

        using var other = new ClubFiles();
        var renamed = Berlin with { Name = "Новый зал" };
        var editor = other.Open(new Reader(), renamed);
        Assert.True(editor.InitializeOrder(A));
        Assert.True(editor.InitializeOrder(B));
        Assert.True(Publish(editor, 1, renamed with { Courts = Swapped.Courts }));
        Assert.True(Publish(editor, 2, renamed));
        var incompatible = other.Resume(new Reader(), handover, renamed);
        Assert.Null(await incompatible.ListAsync(Staff, default));
        Assert.Equal(west, await SiteAsync(incompatible, Colleague));
    }

    [Fact]
    public async Task ReopenedDeskRejectsASingleOldFileEvenWhenItContainsTheSameCourtOrder()
    {
        using var files = new ClubFiles();
        var editor = files.Provision();
        var warm = files.Open(new Reader());
        var other = await SiteAsync(warm, Colleague);
        var slot = files.PathFor(A);
        var original = File.ReadAllBytes(slot);
        Assert.True(Publish(editor, 1, Swapped));
        Assert.True(Publish(editor, 2, Berlin));
        Assert.Equal(3, warm.Revision(A));
        var latest = File.ReadAllBytes(slot);
        File.WriteAllBytes(slot, original);
        Assert.Equal(0, warm.Revision(A));
        var cold = files.Open(new Reader());
        Assert.Equal(0, cold.Revision(A));
        Assert.Null(await cold.ListAsync(Staff, default));
        Assert.False(Publish(cold, 1, Swapped));
        Assert.Equal(other, await SiteAsync(cold, Colleague));
        File.WriteAllBytes(slot, latest);
        Assert.Equal(3, cold.Revision(A));
        Assert.Equal(3, warm.Revision(A));
    }

    [Fact]
    public async Task SameNumberFromDifferentOrderIsRejectedUntilTheOriginalFileReturns()
    {
        var third = Guid.NewGuid();
        var seed = Berlin with { Courts = [Court, Other, third] };
        using var files = new ClubFiles();
        using var competing = new ClubFiles();
        var publisher = files.Open(new Reader(), seed);
        var rival = competing.Open(new Reader(), seed);
        Assert.True(publisher.InitializeOrder(A));
        Assert.True(publisher.InitializeOrder(B));
        Assert.True(rival.InitializeOrder(A));
        Assert.True(rival.InitializeOrder(B));
        Assert.True(Publish(publisher, 1, seed with { Courts = [Other, Court, third] }));
        Assert.True(Publish(rival, 1, seed with { Courts = [third, Other, Court] }));
        var history = new Reader();
        var desk = files.Open(history, seed);
        var original = await SiteAsync(desk, Staff);
        var west = await SiteAsync(desk, Colleague);
        Assert.Equal(2, desk.Revision(A));
        Assert.Equal(2, rival.Revision(A));
        var resumed = competing.Resume(history, publisher.LastSeenOrders(), seed);
        Assert.Equal(0, resumed.Revision(A));
        Assert.Null(await resumed.ListAsync(Staff, default));
        Assert.Equal(west, await SiteAsync(resumed, Colleague));
        Assert.False(Publish(resumed, 2, seed));
        var backup = File.ReadAllBytes(files.PathFor(A, 2));
        File.Copy(competing.PathFor(A, 2), files.PathFor(A, 2), overwrite: true);
        Assert.Equal(0, files.Open(new Reader(), seed).Revision(A));
        Assert.Equal(0, desk.Revision(A));
        Assert.Null(await desk.ListAsync(Staff, default));
        Assert.False(Publish(desk, 2, seed));
        Assert.Null((await desk.FindAsync(Staff, original.Key, ByNumber, default))!.Receipt);
        Assert.Equal(0, history.Calls);
        Assert.Equal(west, await SiteAsync(desk, Colleague));
        File.WriteAllBytes(files.PathFor(A, 2), backup);
        Assert.Equal(original, await SiteAsync(desk, Staff));
        Assert.Equal(2, (await desk.FindAsync(Staff, original.Key, ByNumber, default))!.Receipt!.Court);
    }

    [Fact]
    public async Task PublisherChecksOnDiskAgainAfterReadingAndNeverWaitsForAnotherEditor()
    {
        using var files = new ClubFiles();
        var first = files.Provision();
        var second = files.Open(new Reader());
        Assert.False(second.InitializeOrder(A));
        Assert.False(second.InitializeOrder(Guid.NewGuid()));
        using (File.Open(files.PathFor(A) + ".lock", FileMode.Open, FileAccess.Write, FileShare.None))
        {
            Assert.False(Publish(first, 1, Swapped));
            Assert.Equal(1, first.Revision(A));
        }
        using var candidate = FileFor(Swapped);
        using var delayed = new DuringRead(candidate.ToArray(), () =>
        {
            Assert.True(Publish(second, 1, Swapped));
            Assert.True(Publish(second, 2, Berlin));
        });
        Assert.False(first.TryReload(A, 1, delayed));
        Assert.Equal(3, first.Revision(A));
        Assert.True(Publish(first, 3, Swapped));
        var site = await SiteAsync(second, Staff);
        Assert.Equal(2, (await second.FindAsync(Staff, site.Key, ByNumber, default))!.Receipt!.Court);
        Assert.Equal(1, second.Revision(B));
    }

    [Fact]
    public async Task ReloadDiscardsPendingListAndReceiptButKeepsOtherClubAndOriginalPrice()
    {
        var reader = new Reader();
        var directory = new ServiceHistoryDirectory(reader, [Berlin, West]);
        var old = await SiteAsync(directory, Staff);
        var other = await SiteAsync(directory, Colleague);
        var original = Assert.IsType<ServiceHistoryRead.Summary>(
            (await directory.FindAsync(Staff, old.Key, When(1), default))?.Receipt);
        Assert.Equal("1100", original.MinorUnits);
        reader.Pause = true;
        var list = directory.ListAsync(Staff, default);
        var pending = directory.FindAsync(Staff, old.Key, ByNumber, default);
        var unrelated = directory.FindAsync(Colleague, other.Key, When(1), default);
        Assert.False(list.IsCompleted);
        Assert.False(pending.IsCompleted);
        Assert.False(unrelated.IsCompleted);
        Assert.True(Publish(directory, 1, Swapped));
        reader.Block.SetResult();

        Assert.Null(await list);
        Assert.Null((await pending)!.Receipt);
        Assert.Equal("1800", (await unrelated)!.Receipt!.MinorUnits);
        Assert.Equal(other, await SiteAsync(directory, Colleague));
        Assert.Null((await directory.FindAsync(Staff, old.Key, ByNumber, default))!.Receipt);
        Assert.Null((await directory.FindAsync(Staff, old.Key, When(1), default))!.Receipt);
        Assert.Equal(3, reader.Calls);
        var current = await SiteAsync(directory, Staff);
        Assert.Equal(old.Context, current.Context);
        Assert.NotEqual(old.Key, current.Key);
        Assert.Null((await directory.FindAsync(Staff, current.Key, When(1), default))!.Receipt);
        var expected = original with { Court = 2 };
        Assert.Equal(expected, (await directory.FindAsync(Staff, current.Key, When(2), default))?.Receipt);
        Assert.Equal(expected, (await directory.FindAsync(Staff, current.Key, ByNumber, default))?.Receipt);
    }

    [Fact]
    public async Task AnInFlightReplyCannotSurviveAChangeAndReturnToTheSameOrder()
    {
        var reader = new Reader();
        var directory = new ServiceHistoryDirectory(reader, [Berlin]);
        var first = await SiteAsync(directory, Staff);
        reader.Pause = true;
        var pending = directory.FindAsync(Staff, first.Key, ByNumber, default);
        Assert.True(Publish(directory, 1, Swapped));
        Assert.True(Publish(directory, 2, Berlin));
        reader.Block.SetResult();
        Assert.Null((await pending)!.Receipt);
        Assert.Equal(first, await SiteAsync(directory, Staff));
        Assert.Equal("1100", (await directory.FindAsync(Staff, first.Key, ByNumber, default))!.Receipt!.MinorUnits);
    }

    [Fact]
    public async Task ReloadRequiresTheCompleteClubAndOnlyPermutesExistingCourts()
    {
        var reader = new Reader();
        var east = new HistoryVenue(A, Guid.NewGuid(), "Восток", "UTC", [Guid.NewGuid()]);
        var directory = new ServiceHistoryDirectory(reader, [Berlin, east, West]);
        Assert.False(Publish(directory, 1, Swapped));
        Assert.False(Publish(directory, 1, Swapped, east, West));
        Assert.False(Publish(directory, 1, West));
        Assert.False(Publish(directory, 1, Berlin, east));
        foreach (var invalid in new[] { Swapped with { Name = "Новый зал" }, Swapped with { Zone = "UTC" },
            Swapped with { Venue = Guid.NewGuid() }, Swapped with { Courts = [Court] },
            Swapped with { Courts = [Other, Guid.NewGuid()] }, Swapped with { Courts = [Court, Other, Guid.NewGuid()] } })
            Assert.False(Publish(directory, 1, invalid, east));
        Assert.False(Publish(directory, 1, Swapped with { Courts = [Other, east.Courts[0]] },
            east with { Courts = [Court] }));
        using var broken = new MemoryStream("{"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => directory.TryReload(A, 1, broken));
        Assert.Equal(1, directory.Revision(A));
        Assert.Equal(0, directory.Revision(Guid.NewGuid()));
        Assert.True(Publish(directory, 1, Swapped, east));
        Assert.False(Publish(directory, 1, Berlin, east));
        Assert.Equal(2, directory.Revision(A));
        Assert.Equal(1, directory.Revision(B));
        Assert.Equal("1800", (await directory.FindAsync(Colleague, (await SiteAsync(directory, Colleague)).Key,
            When(1), default))!.Receipt!.MinorUnits);
    }

    // Let another publication finish after the first revision check but before parsing
    // finishes. Two tasks alone can run sequentially and miss this interleaving.
    private sealed class DuringRead(byte[] bytes, Action publish) : MemoryStream(bytes, writable: false)
    {
        public override int Read(Span<byte> buffer)
        {
            if (Position == 0) publish();
            return base.Read(buffer);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowPublicationCannotOverwriteANewerRevisionEvenAfterReturningToTheSameOrder(bool restore)
    {
        var extra = Guid.NewGuid();
        var original = Berlin with { Courts = [Court, Other, extra] };
        var directory = new ServiceHistoryDirectory(new Reader(), [original, West]);
        var other = await SiteAsync(directory, Colleague);
        using var candidate = FileFor(original with { Courts = [Other, Court, extra] });
        using var delayed = new DuringRead(candidate.ToArray(), () =>
        {
            Assert.True(Publish(directory, 1, original with { Courts = [extra, Other, Court] }));
            if (restore) Assert.True(Publish(directory, 2, original));
        });
        Assert.False(directory.TryReload(A, 1, delayed));
        Assert.Equal(restore ? 3 : 2, directory.Revision(A));
        var site = await SiteAsync(directory, Staff);
        var receipt = (await directory.FindAsync(Staff, site.Key, ByNumber, default))!.Receipt!;
        Assert.Equal(restore ? 1 : 3, receipt.Court);
        Assert.Equal("1100", receipt.MinorUnits);
        Assert.Equal(1, directory.Revision(B));
        Assert.Equal(other, await SiteAsync(directory, Colleague));
    }

    [Fact]
    public async Task OnlyOneConcurrentPublisherCanReplaceARevision()
    {
        var extra = Guid.NewGuid();
        var directory = new ServiceHistoryDirectory(new Reader(), [Berlin with { Courts = [Court, Other, extra] }]);
        var left = Task.Run(() => Publish(directory, 1, Berlin with { Courts = [Other, Court, extra] }));
        var right = Task.Run(() => Publish(directory, 1, Berlin with { Courts = [extra, Other, Court] }));
        var results = await Task.WhenAll(left, right);
        Assert.NotEqual(results[0], results[1]);
        Assert.Equal(2, directory.Revision(A));
        var site = await SiteAsync(directory, Staff);
        Assert.Equal(results[0] ? 2 : 3, (await directory.FindAsync(Staff, site.Key, ByNumber, default))!.Receipt!.Court);
    }
}

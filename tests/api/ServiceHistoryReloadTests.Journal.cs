using MiGO.Api.Modules.Booking;
using Xunit;
using static MiGO.Api.Modules.Booking.HistoryOrderJournal.Action;

namespace MiGO.Api.Tests;

public sealed partial class ServiceHistoryReloadTests
{
    private sealed class JournalFiles : IDisposable
    {
        internal readonly DirectoryInfo Vault = Directory.CreateTempSubdirectory("migo-archives-");
        internal readonly DirectoryInfo Register = Directory.CreateTempSubdirectory("migo-register-");
        internal HistoryOrderJournal Open() => new(Vault, Register);
        internal string Marker => Path.Combine(Register.FullName, "accepted.sha256");
        internal string Lease => Path.Combine(Register.FullName, "accepted.lock");
        internal string Digest => File.ReadAllText(Marker);
        internal string Copy(string digest) => Path.Combine(Vault.FullName, $"orders-{digest}.json");
        internal bool Restore(DirectoryInfo target) =>
            Open().Recover(new ServiceHistoryDirectory(new Reader(), [Berlin, West]), target);

        public void Dispose()
        {
            foreach (var copy in Vault.EnumerateFiles("orders-*.json")) copy.Delete();
            File.Delete(Marker);
            File.Delete(Lease);
            Vault.Delete();
            Register.Delete();
        }
    }

    [Fact]
    public void RestartOnlyRecoversAcceptedCopiesAndReusesAnInterruptedSaveAfterVerifyingLiveOrders()
    {
        using var store = new JournalFiles();
        using var first = new OrderVault();
        using var second = new OrderVault();
        string initial, next;
        using (var files = new ClubFiles())
        {
            var editor = files.Provision();
            Assert.False(store.Open().Run(editor, Sync));
            Assert.False(store.Open().Run(editor, Check));
            Assert.False(store.Restore(first.Target));
            Assert.Empty(store.Register.EnumerateFileSystemInfos());
            Assert.True(store.Open().Run(editor, Enroll));
            initial = store.Digest;
            Assert.True(editor.MatchesOrderBackup(initial));
            Assert.False(store.Open().Run(editor, Enroll));
            Assert.True(Publish(editor, 1, Swapped));
            Assert.False(store.Open().Run(editor, Check));
            next = Assert.IsType<string>(editor.BackupOrders(second.Copy));

            // The archive reached disk, but the process died before replacing the digest.
            File.Copy(second.Copy.FullName, store.Copy(next));
            Assert.True(store.Restore(first.Target));
            using var older = new ClubFiles(first.Target);
            Assert.True(older.Open(new Reader()).MatchesOrderBackup(initial));
            Assert.True(store.Open().Run(files.Open(new Reader()), Sync));
            Assert.Equal(next, store.Digest);
            Assert.False(store.Open().Run(older.Open(new Reader()), Sync));
            Assert.False(store.Open().Run(older.Open(new Reader()), Check));
            Assert.True(store.Open().Run(files.Open(new Reader()), Sync));
            Assert.True(store.Open().Run(files.Open(new Reader()), Check));
            Assert.Equal(2, store.Vault.EnumerateFiles().Count());
            Assert.True(File.Exists(store.Copy(initial)));
        }
        Assert.True(store.Restore(second.Target));
        using var recovered = new ClubFiles(second.Target);
        Assert.False(store.Restore(second.Target));
        Assert.True(recovered.Open(new Reader()).MatchesOrderBackup(next));
        Assert.True(store.Open().Run(recovered.Open(new Reader()), Check));
    }

    [Fact]
    public void InterruptedFirstEnrollmentNeverAcceptsAnOrphanAndOnlyNewDirectoriesCanStartAgain()
    {
        using var store = new JournalFiles();
        using var files = new ClubFiles();
        using var vault = new OrderVault();
        var editor = files.Provision();
        Assert.True(Publish(editor, 1, Swapped));
        var digest = Assert.IsType<string>(editor.BackupOrders(vault.Copy));
        // First enrollment stopped after the archive rename, before any approval.
        using (File.Create(store.Lease)) { }
        File.Copy(vault.Copy.FullName, store.Copy(digest));
        foreach (var action in new[] { Enroll, Sync, Check })
            Assert.False(store.Open().Run(files.Open(new Reader()), action));
        Assert.False(store.Restore(vault.Target));
        Assert.False(Path.Exists(vault.Target.FullName));
        Assert.False(File.Exists(store.Marker));
        Assert.True(editor.MatchesOrderBackup(digest));

        using var replacement = new JournalFiles();
        Assert.True(replacement.Open().Run(files.Open(new Reader()), Enroll));
        Assert.Equal(digest, replacement.Digest);
        Assert.True(replacement.Restore(vault.Target));
        using var ready = new ClubFiles(vault.Target);
        Assert.True(replacement.Open().Run(ready.Open(new Reader()), Check));
        Assert.Equal(store.Lease, Assert.Single(store.Register.EnumerateFiles()).FullName);
        Assert.Equal(store.Copy(digest), Assert.Single(store.Vault.EnumerateFiles()).FullName);
        Assert.Equal(File.ReadAllBytes(vault.Copy.FullName), File.ReadAllBytes(store.Copy(digest)));
    }

    [Fact]
    public void NewerAAndOlderBCannotReplaceTheLastCompleteSetEvenOnColdStart()
    {
        using var store = new JournalFiles();
        using var files = new ClubFiles();
        using var mixed = new ClubFiles();
        using var vault = new OrderVault();
        var editor = files.Provision();
        using var order = FileFor(West with { Courts = [Other, Court] });
        Assert.True(editor.TryReload(B, 1, order));
        Assert.True(store.Open().Run(editor, Enroll));
        var accepted = store.Digest;
        var rival = mixed.Provision();
        Assert.True(Publish(rival, 1, Swapped));
        Assert.True(Publish(rival, 2, Berlin));
        Assert.False(store.Open().Run(mixed.Open(new Reader()), Check));
        Assert.False(store.Open().Run(mixed.Open(new Reader()), Sync));
        using var one = FileFor(Berlin);
        Assert.False(store.Open().Run(ServiceHistoryCatalog.Load(new Reader(), one, mixed.Root), Sync));
        Assert.Equal(accepted, store.Digest);
        Assert.Single(store.Vault.EnumerateFiles());
        Assert.True(store.Restore(vault.Target));
        using var fresh = new ClubFiles(vault.Target);
        var reopened = fresh.Open(new Reader());
        Assert.Equal(1, reopened.Revision(A));
        Assert.Equal(2, reopened.Revision(B));
        Assert.True(Publish(editor, 1, Swapped));
        Assert.True(store.Open().Run(editor, Sync));
        Assert.NotEqual(accepted, store.Digest);
        using var latest = new OrderVault();
        Assert.True(store.Restore(latest.Target));
        using var recovered = new ClubFiles(latest.Target);
        var current = recovered.Open(new Reader());
        Assert.Equal(2, current.Revision(A));
        Assert.Equal(2, current.Revision(B));
        Assert.True(current.MatchesHandover(editor.CaptureOrdersForHandover()));
        Assert.True(store.Open().Run(current, Check));
        Assert.False(store.Open().Run(reopened, Check));
        Assert.True(reopened.MatchesOrderBackup(accepted));
    }

    [Fact]
    public void SameRevisionWithDifferentCourtsOrDifferentCatalogCannotAdvanceTheRegister()
    {
        using var store = new JournalFiles();
        using var files = new ClubFiles();
        using var other = new ClubFiles();
        using var replacement = new ClubFiles();
        var third = Guid.NewGuid();
        var seed = Berlin with { Courts = [Court, Other, third] };
        var publisher = files.Open(new Reader(), seed);
        var rival = other.Open(new Reader(), seed);
        var renamed = seed with { Name = "Новый зал" };
        var changed = replacement.Open(new Reader(), renamed);
        foreach (var instance in new[] { publisher, rival, changed })
        {
            Assert.True(instance.InitializeOrder(A));
            Assert.True(instance.InitializeOrder(B));
        }
        Assert.True(Publish(publisher, 1, seed with { Courts = [Other, Court, third] }));
        Assert.True(Publish(rival, 1, seed with { Courts = [third, Other, Court] }));
        Assert.True(Publish(changed, 1, renamed with { Courts = [third, Other, Court] }));
        Assert.True(Publish(changed, 2, renamed));
        Assert.True(store.Open().Run(publisher, Enroll));
        Assert.False(store.Open().Run(rival, Sync));
        Assert.False(store.Open().Run(changed, Sync));
        Assert.True(store.Open().Run(publisher, Check));
        Assert.Single(store.Vault.EnumerateFiles());
    }

    [Theory]
    [InlineData("missing marker")]
    [InlineData("extended marker")]
    [InlineData("nonhex marker")]
    [InlineData("lost lock")]
    [InlineData("damaged archive")]
    [InlineData("missing archive")]
    public void NoAutomaticReenrollmentOrFallbackWhenTheLatestCopyIsUnavailable(string fault)
    {
        using var store = new JournalFiles();
        using var files = new ClubFiles();
        using var vault = new OrderVault();
        var editor = files.Provision();
        Assert.True(store.Open().Run(editor, Enroll));
        var original = store.Copy(store.Digest);
        Assert.True(Publish(editor, 1, Swapped));
        Assert.True(store.Open().Run(editor, Sync));
        var latest = store.Copy(store.Digest);
        switch (fault)
        {
            case "missing marker": File.Delete(store.Marker); break;
            case "extended marker": File.AppendAllText(store.Marker, "\n"); break;
            case "nonhex marker": File.WriteAllText(store.Marker, new string('G', 64)); break;
            case "lost lock": File.Delete(store.Lease); break;
            case "damaged archive": File.Copy(original, latest, overwrite: true); break;
            case "missing archive": File.Delete(latest); break;
        }
        Assert.False(store.Open().Run(editor, Check));
        Assert.False(store.Open().Run(editor, Enroll));
        Assert.True(Publish(editor, 2, Berlin));
        Assert.False(store.Open().Run(files.Open(new Reader()), Sync));
        Assert.False(store.Restore(vault.Target));
        Assert.False(Path.Exists(vault.Target.FullName));
        Assert.True(File.Exists(original));
    }

    [Fact]
    public void BusyPublisherOrRegisterAndOccupiedOrOverlappingPathsLeaveTheAcceptedSetIntact()
    {
        using var store = new JournalFiles();
        using var files = new ClubFiles();
        using var vault = new OrderVault();
        var editor = files.Provision();
        Assert.False(new HistoryOrderJournal(files.Root, store.Register).Run(editor, Enroll));
        Assert.False(new HistoryOrderJournal(store.Vault, store.Vault).Run(editor, Enroll));
        var nested = store.Vault.CreateSubdirectory("nested");
        try { Assert.False(new HistoryOrderJournal(nested, store.Vault).Run(editor, Enroll)); }
        finally { nested.Delete(); }
        using (File.Open(files.PathFor(B) + ".lock", FileMode.Open, FileAccess.Write, FileShare.None))
            Assert.False(store.Open().Run(editor, Enroll));
        Assert.True(store.Open().Run(editor, Enroll));
        var initial = store.Digest;
        Assert.False(store.Restore(new DirectoryInfo(Path.Combine(store.Vault.FullName, "nested"))));
        Assert.True(Publish(editor, 1, Swapped));
        using (File.Open(store.Lease, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            Assert.False(store.Open().Run(editor, Sync));
            Assert.False(store.Restore(vault.Target));
        }
        var next = Assert.IsType<string>(editor.BackupOrders(vault.Copy));
        File.WriteAllText(store.Copy(next), "interrupted");
        Assert.False(store.Open().Run(editor, Sync));
        Assert.Equal("interrupted", File.ReadAllText(store.Copy(next)));
        Assert.Equal(initial, store.Digest);
        Assert.True(store.Restore(vault.Target));
        using var ready = new ClubFiles(vault.Target);
        Assert.True(ready.Open(new Reader()).MatchesOrderBackup(initial));
    }
}

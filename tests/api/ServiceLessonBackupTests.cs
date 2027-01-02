using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    // Exercise the file installer in isolation. Real cabinet restores must
    // reconcile with the schedule through ServiceLessonRecovery.
    private static async Task RestoreFixture(DirectoryInfo vault, string marker, DirectoryInfo destination,
        IDataProtectionProvider keys, VerifiedVenueCalendarContext actor, Guid venue)
    {
        using var backup = new ServiceLessonBackup(vault, true);
        await backup.RestoreAsync(marker, destination, bytes => ServiceLessonJournal.ReadBackup(bytes, keys, actor, venue),
            _ => ValueTask.FromResult(true), default);
    }

    private static ServiceLessonOrder.Attempt BackupAttempt(Guid quote) =>
        new(Guid.NewGuid(), RandomNumberGenerator.GetBytes(32),
            new("Берлин", "Europe/Berlin", 1, true, "EUR", [new(quote, "14:05", "14:50", 45, "1800")]),
            quote.ToString("N"), "private-lookup") { View = Guid.NewGuid() };

    [Fact]
    public async Task RestoreRequiresOriginalAuthorityASealedCopyAndAnUnusedDestination()
    {
        var root = Directory.CreateTempSubdirectory("migo-lesson-vault-");
        try
        {
            var working = root.CreateSubdirectory("working");
            var register = root.CreateSubdirectory("register");
            var vault = root.CreateSubdirectory("vault");
            var keys = new EphemeralDataProtectionProvider();
            var other = new VerifiedVenueCalendarContext("fixture-b", new(Guid.NewGuid(), new(Guid.NewGuid(), Account)));
            var colleague = new VerifiedVenueCalendarContext("fixture-a", new(Guid.NewGuid(), new(Tenant, Guid.NewGuid())));
            var target = new DirectoryInfo(Path.Combine(root.FullName, "recovered"));
            var path = Path.Combine(vault.FullName, "latest.bin");
            string id;
            Task Restore(string accepted) => RestoreFixture(vault, accepted, target, keys, Context, Venue);
            Assert.Throws<ArgumentException>(() => new ServiceLessonJournal(working, register, register, keys, Context, Venue, false));
            using (var journal = new ServiceLessonJournal(working, register, vault, keys, Context, Venue, false))
            {
                journal.Attach(Context, Venue);
                id = journal.BackupId();
                await Assert.ThrowsAsync<IOException>(() => Restore(id));
            }
            await Assert.ThrowsAnyAsync<CryptographicException>(() => RestoreFixture(vault, id, target, keys, other, Venue));
            await Assert.ThrowsAnyAsync<CryptographicException>(() => RestoreFixture(vault, id, target, keys, colleague, Venue));
            await Assert.ThrowsAnyAsync<CryptographicException>(() => RestoreFixture(vault, id, target, keys, Context, Guid.NewGuid()));
            await Assert.ThrowsAnyAsync<CryptographicException>(() =>
                RestoreFixture(vault, id, target, new EphemeralDataProtectionProvider(), Context, Venue));
            await Assert.ThrowsAsync<InvalidDataException>(() => Restore(""));
            await Assert.ThrowsAsync<ArgumentException>(() => RestoreFixture(vault, id,
                new DirectoryInfo(Path.Combine(vault.FullName, "inside")), keys, Context, Venue));
            await Assert.ThrowsAsync<IOException>(() => RestoreFixture(vault, id, working, keys, Context, Venue));

            var original = File.ReadAllBytes(path);
            File.WriteAllBytes(path, [.. original, 0]);
            await Assert.ThrowsAnyAsync<CryptographicException>(() => Restore(id));
            File.WriteAllBytes(path, new byte[ServiceLessonStorage.MaxBytes + 1]);
            await Assert.ThrowsAsync<InvalidDataException>(() => Restore(id));
            File.Delete(path);
            await Assert.ThrowsAsync<FileNotFoundException>(() => Restore(id));
            Assert.Throws<FileNotFoundException>(() => new ServiceLessonJournal(working, register, vault, keys, Context, Venue, true));
            Assert.False(Path.Exists(target.FullName));
            File.WriteAllBytes(path, original);
            await Restore(id);
            await Assert.ThrowsAsync<IOException>(() => Restore(id));
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(target.FullName, "working", "lessons.bin")));
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Empty(root.EnumerateDirectories(".migo-lessons-*"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task FullJournalSurvivesLossOfBothSourceDirectoriesWithoutResettingCapacity()
    {
        var root = Directory.CreateTempSubdirectory("migo-lesson-full-");
        try
        {
            var source = root.CreateSubdirectory("source");
            var vault = root.CreateSubdirectory("vault");
            var target = new DirectoryInfo(Path.Combine(root.FullName, "recovered"));
            var keys = new EphemeralDataProtectionProvider();
            var quotes = Enumerable.Range(0, ServiceLessonOrder.Capacity).Select(_ => Guid.NewGuid()).ToArray();
            string id;
            using (var journal = new ServiceLessonJournal(source.CreateSubdirectory("working"),
                source.CreateSubdirectory("register"), vault, keys, Context, Venue, false))
            {
                journal.Attach(Context, Venue);
                foreach (var quote in quotes) journal.Remember(BackupAttempt(quote));
                id = journal.BackupId();
            }
            // Only the synthetic working pair is lost. No restore input comes from it.
            source.Delete(true);
            await RestoreFixture(vault, id, target, keys, Context, Venue);
            using var restored = new ServiceLessonJournal(new DirectoryInfo(Path.Combine(target.FullName, "working")),
                new DirectoryInfo(Path.Combine(target.FullName, "register")), vault, keys, Context, Venue, true);
            var attempts = restored.Attach(Context, Venue);
            Assert.Equal(quotes.Length, attempts.Count);
            Assert.All(quotes, quote => Assert.Contains(quote, attempts.Keys));
            Assert.Throws<IOException>(() => restored.Remember(BackupAttempt(Guid.NewGuid())));
            Assert.Equal(id, restored.BackupId());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task RestoredWriterCanAdvanceButItsPredecessorAndAnEarlierBackupStayClosed()
    {
        var root = Directory.CreateTempSubdirectory("migo-lesson-advance-");
        try
        {
            var working = root.CreateSubdirectory("working");
            var register = root.CreateSubdirectory("register");
            var vault = root.CreateSubdirectory("vault");
            var keys = new EphemeralDataProtectionProvider();
            var target = new DirectoryInfo(Path.Combine(root.FullName, "recovered"));
            var nextWorking = new DirectoryInfo(Path.Combine(target.FullName, "working"));
            var nextRegister = new DirectoryInfo(Path.Combine(target.FullName, "register"));
            var path = Path.Combine(vault.FullName, "latest.bin");
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            string before, after;
            byte[] initial;
            using (var journal = new ServiceLessonJournal(working, register, vault, keys, Context, Venue, false))
            {
                journal.Attach(Context, Venue);
                initial = File.ReadAllBytes(path);
                journal.Remember(BackupAttempt(first));
                before = journal.BackupId();
            }
            var accepted = File.ReadAllBytes(path);
            Assert.Equal(accepted, File.ReadAllBytes(Path.Combine(working.FullName, "lessons.alt.bin")));
            File.WriteAllBytes(path, initial);
            await Assert.ThrowsAsync<InvalidDataException>(() => RestoreFixture(vault, before, target, keys, Context, Venue));
            Assert.False(Path.Exists(target.FullName));
            File.WriteAllBytes(path, accepted);
            await RestoreFixture(vault, before, target, keys, Context, Venue);
            using (var writer = new ServiceLessonJournal(nextWorking, nextRegister, vault, keys, Context, Venue, true))
            {
                var restored = writer.Attach(Context, Venue);
                Assert.Null(restored[first].View);
                Assert.Equal(before, writer.BackupId());
                Assert.Throws<IOException>(() => new ServiceLessonJournal(working, register, vault, keys, Context, Venue, true));
                writer.Remember(BackupAttempt(second));
                after = writer.BackupId();
                Assert.NotEqual(before, after);
            }
            Assert.Throws<InvalidDataException>(() => new ServiceLessonJournal(working, register, vault, keys, Context, Venue, true));
            Assert.Equal(accepted, File.ReadAllBytes(Path.Combine(working.FullName, "lessons.alt.bin")));
            using var latest = new ServiceLessonJournal(nextWorking, nextRegister, vault, keys, Context, Venue, true);
            var records = latest.Attach(Context, Venue);
            Assert.Equal(2, records.Count);
            Assert.Contains(first, records.Keys);
            Assert.Contains(second, records.Keys);
            Assert.Equal(after, latest.BackupId());
        }
        finally { root.Delete(true); }
    }
}

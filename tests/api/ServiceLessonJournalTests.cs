using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    [Fact]
    public async Task LessonRestartReadsAfterLostDispatchWithoutRestoringLoginOrRightToSubmit()
    {
        var root = Directory.CreateTempSubdirectory("migo-restart-");
        try
        {
            var working = root.CreateSubdirectory("working");
            var register = root.CreateSubdirectory("register");
            var vault = root.CreateSubdirectory("vault");
            var keys = root.CreateSubdirectory("keys");
            var staff = new HistoryStaffSessions.Assignment(Context, Venue, "Администратор");
            var stamp = new PostgresVenueAuthority.VenueStamp(1, 1, Guid.NewGuid());
            HistoryStaffSessions Sessions() => new(clock, _ => staff, (_, _) =>
                ValueTask.FromResult(new HistoryStaffSessions.Access(SessionVerification.Current, stamp)));
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            var sessions = Sessions();
            var device = await sessions.LoginAsync(code, default, default);
            var terms = Terms();
            var plan = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1, new(First, 3, 30, []), terms);
            var reader = new ServiceLessonRead(Book(terms), clock, _ => plan);
            var list = await reader.ReadAsync(Context, Venue, JsonSerializer.SerializeToElement(Array.Empty<int>()),
                default, device.View);
            Assert.NotNull(list);
            var input = Displayed(list.Options[0]);
            var checkedPage = await reader.ReadAsync(Context, Venue, input, default, device.View);
            var lookup = new MissingReceipt();
            int writes = 0;
            Guid? partition;
            string document = "";
            byte[] initial;
            var marker = Path.Combine(register.FullName, "accepted.bin");
            byte[] initialMark;
            using (var file = new ServiceLessonJournal(working, register, vault, DataProtectionProvider.Create(keys), Context, Venue, false))
            {
                initial = File.ReadAllBytes(Path.Combine(working.FullName, "lessons.bin"));
                initialMark = File.ReadAllBytes(marker);
                var order = new ServiceLessonOrder(reader, sessions, Context, Venue, _ => "lesson-order", lookup,
                    (prepared, _, _, _) =>
                    {
                        writes++;
                        document = prepared.LookupDocument;
                        throw new IOException("Reply lost.");
                    }, file);
                partition = order.Partition(device);
                Assert.NotNull(partition);
                order.Reviewed(device, Assert.IsType<ServiceLessonRead.Reply>(checkedPage));
                await Assert.ThrowsAsync<IOException>(() => order.RunAsync(device, input, true, default));
                Assert.Equal(1, writes);
                Assert.Equal(0, lookup.Calls);
                Assert.Throws<IOException>(() =>
                    new ServiceLessonJournal(working, register, vault, DataProtectionProvider.Create(keys), Context, Venue, true));
                var bytes = File.ReadAllBytes(Path.Combine(working.FullName, "lessons.alt.bin"));
                Assert.DoesNotContain(document, Encoding.UTF8.GetString(bytes));
            }

            var active = Path.Combine(working.FullName, "lessons.alt.bin");
            var latest = File.ReadAllBytes(active);
            File.WriteAllBytes(active, initial);
            try
            {
                Assert.Throws<InvalidDataException>(() =>
                {
                    using var stale = new ServiceLessonJournal(working, register, vault, DataProtectionProvider.Create(keys), Context, Venue, true);
                });
                Assert.Equal(initial, File.ReadAllBytes(active));
            }
            finally { File.WriteAllBytes(active, latest); }
            // Both the initial slot and its own valid checkpoint have survived.
            // A joint rollback must not make the lost dispatch disappear.
            var latestMark = File.ReadAllBytes(marker);
            File.WriteAllBytes(marker, initialMark);
            try
            {
                Assert.Throws<InvalidDataException>(() =>
                {
                    using var stale = new ServiceLessonJournal(working, register, vault, DataProtectionProvider.Create(keys), Context, Venue, true);
                });
                Assert.Equal(initialMark, File.ReadAllBytes(marker));
            }
            finally { File.WriteAllBytes(marker, latestMark); }
            var replacement = Sessions();
            var fresh = await replacement.LoginAsync(code, default, default);
            var offline = new ServiceLessonRead(Book(terms), clock, _ => throw new InvalidOperationException());
            using var reopened = new ServiceLessonJournal(working, register, vault, DataProtectionProvider.Create(keys), Context, Venue, true);
            var next = new ServiceLessonOrder(offline, replacement, Context, Venue,
                _ => throw new InvalidOperationException(), lookup, (_, _, _, _) => throw new InvalidOperationException(), reopened);
            Assert.Equal(partition, next.Partition(fresh));
            await Assert.ThrowsAsync<ClubFailure>(() => replacement.CurrentAsync(device.Handle, device.View, default).AsTask());
            await Assert.ThrowsAsync<ClubFailure>(() => next.RunAsync(fresh, input, true, default));
            await Assert.ThrowsAsync<ClubFailure>(() => next.RunAsync(fresh, input, false, default));
            await Assert.ThrowsAsync<ClubFailure>(() => next.RunAsync(fresh, input, false, default, fresh.Recovery));
            await Assert.ThrowsAsync<ClubFailure>(() => next.RunAsync(fresh with {
                IssuedUnder = stamp with { GrantRevision = 2 } }, input, false, default, device.Recovery));
            Assert.Equal(0, lookup.Calls);
            Assert.Null((await next.RunAsync(fresh, input, false, default, device.Recovery)).Receipt);
            Assert.Equal(1, lookup.Calls);
            Assert.Equal(1, writes);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(32, false)]
    [InlineData(0, true)]
    [InlineData(32, true)]
    [InlineData(0, false, true)]
    [InlineData(32, false, true)]
    [InlineData(0, true, true)]
    [InlineData(32, true, true)]
    public async Task ChangedVolumeBeforeDispatchCannotBeOverwrittenByAnEarlierSnapshot(
        int length, bool duringRecheck, bool changeBackup = false)
    {
        var root = Directory.CreateTempSubdirectory("migo-stage-");
        try
        {
            var working = root.CreateSubdirectory("working");
            var register = root.CreateSubdirectory("register");
            var vault = root.CreateSubdirectory("vault");
            var staff = new HistoryStaffSessions.Assignment(Context, Venue, "Администратор");
            var stamp = new PostgresVenueAuthority.VenueStamp(1, 1, Guid.NewGuid());
            var path = changeBackup ? Path.Combine(vault.FullName, "latest.bin")
                : Path.Combine(working.FullName, duringRecheck ? "lessons.alt.bin" : "lessons.bin");
            var other = RandomNumberGenerator.GetBytes(length);
            var sessions = new HistoryStaffSessions(clock, _ => staff, (_, _) =>
            {
                if (duringRecheck && File.Exists(Path.Combine(working.FullName, "lessons.alt.bin")))
                    File.WriteAllBytes(path, other);
                return ValueTask.FromResult(new HistoryStaffSessions.Access(SessionVerification.Current, stamp));
            });
            var device = await sessions.LoginAsync(Convert.ToHexString(RandomNumberGenerator.GetBytes(12)), default, default);
            var terms = Terms();
            var plan = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1, new(First, 3, 30, []), terms);
            var reader = new ServiceLessonRead(Book(terms), clock, _ => plan);
            var list = await reader.ReadAsync(Context, Venue, JsonSerializer.SerializeToElement(Array.Empty<int>()),
                default, device.View);
            Assert.NotNull(list);
            var input = Displayed(list.Options[0]);
            var checkedPage = await reader.ReadAsync(Context, Venue, input, default, device.View);
            using var journal = new ServiceLessonJournal(working, register, vault, new EphemeralDataProtectionProvider(), Context, Venue, false);
            var lookup = new MissingReceipt();
            var order = new ServiceLessonOrder(reader, sessions, Context, Venue, _ => "lesson-order", lookup,
                (_, _, _, _) => throw new InvalidOperationException("Unexpected dispatch."), journal);
            order.Reviewed(device, Assert.IsType<ServiceLessonRead.Reply>(checkedPage));
            if (!duringRecheck) File.WriteAllBytes(path, other);
            var error = await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(device, input, true, default));
            Assert.Equal("unavailable", error.Code);
            Assert.Null((await order.RunAsync(device, input, false, default)).Receipt);
            Assert.Equal(duringRecheck ? 1 : 0, lookup.Calls);
            if (duringRecheck)
            {
                Assert.Null((await order.RunAsync(device, input, true, default)).Receipt);
                Assert.Equal(2, lookup.Calls);
            }
            Assert.Equal(other, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void WrongClubKeyOrDamagedJournalCannotStartAReplacementWriter()
    {
        var root = Directory.CreateTempSubdirectory("migo-writer-");
        try
        {
            var working = root.CreateSubdirectory("working");
            var register = root.CreateSubdirectory("register");
            var vault = root.CreateSubdirectory("vault");
            var keys = new EphemeralDataProtectionProvider();
            var other = new VerifiedVenueCalendarContext("fixture-b", new(Guid.NewGuid(), new(Guid.NewGuid(), Account)));
            var colleague = new VerifiedVenueCalendarContext("fixture-a", new(Guid.NewGuid(), new(Tenant, Guid.NewGuid())));
            Assert.Throws<FileNotFoundException>(() => new ServiceLessonJournal(working, register, vault, keys, Context, Venue, true));
            using (new ServiceLessonJournal(working, register, vault, keys, Context, Venue, false)) { }
            Assert.Throws<IOException>(() => new ServiceLessonJournal(working, register, vault, keys, Context, Venue, false));
            Assert.ThrowsAny<CryptographicException>(() => new ServiceLessonJournal(working, register, vault, keys, other, Venue, true));
            Assert.ThrowsAny<CryptographicException>(() => new ServiceLessonJournal(working, register, vault, keys, colleague, Venue, true));
            Assert.ThrowsAny<CryptographicException>(() => new ServiceLessonJournal(working, register, vault, keys, Context, Guid.NewGuid(), true));
            Assert.ThrowsAny<CryptographicException>(() =>
                new ServiceLessonJournal(working, register, vault, new EphemeralDataProtectionProvider(), Context, Venue, true));
            var path = Path.Combine(working.FullName, "lessons.bin");
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            Assert.Throws<InvalidDataException>(() => new ServiceLessonJournal(working, register, vault, keys, Context, Venue, true));
            Assert.Equal(bytes, File.ReadAllBytes(path));
            // Even a matching external fingerprint cannot replace data protection.
            File.WriteAllBytes(Path.Combine(register.FullName, "accepted.bin"), [0, .. SHA256.HashData(bytes)]);
            Assert.ThrowsAny<CryptographicException>(() => new ServiceLessonJournal(working, register, vault, keys, Context, Venue, true));
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }
}

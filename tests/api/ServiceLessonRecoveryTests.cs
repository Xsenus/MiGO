using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private sealed class RecoveredHistory(ServiceHistoryEntry expected, string change, Action after) : IServiceBookingHistory
    {
        internal int Calls;
        public ValueTask<ServiceHistoryEntry?> FindAsync(VerifiedVenueCalendarContext actor, ServiceHistoryQuery query,
            CancellationToken ct)
        {
            Assert.Equal(Context, actor);
            Assert.True(query.Valid && query.Matches(expected));
            Assert.Equal(++Calls == 1, query.Booking is null);
            if (Calls == 2) after();
            var value = change switch
            {
                "time" when Calls == 1 => expected with { Start = expected.Start.ToOffset(TimeSpan.FromHours(-5)) },
                "booking" when Calls == 2 => expected with { Booking = Guid.NewGuid() },
                "price" => expected with { MinorUnits = expected.MinorUnits + 1 },
                "coach" => expected with { Coach = Guid.NewGuid() },
                "missing" => null,
                _ => expected
            };
            return ValueTask.FromResult<ServiceHistoryEntry?>(value);
        }
    }

    [Theory]
    [InlineData("match")]
    [InlineData("time")]
    [InlineData("booking")]
    [InlineData("price")]
    [InlineData("coach")]
    [InlineData("missing")]
    [InlineData("receipt")]
    [InlineData("grant")]
    [InlineData("logout")]
    [InlineData("cancel")]
    [InlineData("backup")]
    [InlineData("display")]
    [InlineData("foreign")]
    [InlineData("retry")]
    [InlineData("match", true)]
    [InlineData("foreign", true)]
    [InlineData("grant", true)]
    [InlineData("logout", true)]
    [InlineData("cancel", true)]
    [InlineData("backup", true)]
    [InlineData("time", true)]
    [InlineData("booking", true)]
    [InlineData("price", true)]
    [InlineData("coach", true)]
    [InlineData("missing", true)]
    [InlineData("display", true)]
    [InlineData("receipt", true)]
    [InlineData("occupied", true)]
    [InlineData("empty", true)]
    [InlineData("staged", true)]
    [InlineData("revision", true)]
    public async Task RestoredJournalNeedsTheExactReceiptAndBothHistoryQueriesUnderCurrentAccess(
        string change, bool install = false)
    {
        var (_, claim, price) = await StoredAsync();
        var request = new SubmittedServiceChoice(First with { Start = claim.Window.Start }, PriceKey, claim);
        var document = ServiceChoiceDocument.Encode(request);
        Assert.NotNull(document);
        var row = new ServiceHistoryEntry(Venue, Receipt.Booking, First.Court, First.Coach, price.Start, price.End,
            price.Zone, price.Currency, price.MinorUnits);
        var matched = PricedConfirmationResult.Match(Observed(ConfirmBookingPhase.Reconciled), price, claim);
        var lookup = new TabReader(request, change == "receipt" ? default : matched);
        var staff = new HistoryStaffSessions.Assignment(Context, Venue, "Администратор");
        var stamp = new PostgresVenueAuthority.VenueStamp(1, 1, Guid.NewGuid());
        var sessions = new HistoryStaffSessions(clock, _ => staff, (_, _) =>
            ValueTask.FromResult(new HistoryStaffSessions.Access(SessionVerification.Current, stamp)));
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        var device = await sessions.LoginAsync(code, default, default);
        var root = Directory.CreateTempSubdirectory("migo-lesson-compare-");
        try
        {
            var keys = new EphemeralDataProtectionProvider();
            var working = root.CreateSubdirectory("working");
            var register = root.CreateSubdirectory("register");
            var vault = root.CreateSubdirectory("vault");
            string marker;
            using (var journal = new ServiceLessonJournal(working, register, vault, keys, Context, Venue, false))
            {
                journal.Attach(Context, Venue);
                var amount = change == "display" ? price.MinorUnits + 1 : price.MinorUnits;
                var option = new ServiceLessonRead.Option(price.QuoteId, ServiceLessonRead.Local(price.Start),
                    ServiceLessonRead.Local(price.End), First.Minutes, amount.ToString(CultureInfo.InvariantCulture));
                journal.Remember(new(ServiceLessonOrder.PartitionFor(journal.Seed, device),
                    SHA256.HashData(device.Recovery.ToByteArray()),
                    new("Клуб", price.Zone, 1, First.Coach.HasValue, price.Currency, [option]), PriceKey, document)
                    { View = device.View });
                marker = journal.BackupId();
            }
            Assert.True(sessions.Logout(device.Handle, device.View));
            if (change == "grant") stamp = stamp with { GrantRevision = 2 };
            if (change == "foreign") staff = staff with { Actor = new VerifiedVenueCalendarContext("fixture-b",
                new(Guid.NewGuid(), new(Guid.NewGuid(), Account))) };
            var fresh = await sessions.LoginAsync(code, default, default);
            if (change == "retry")
            {
                var target = new DirectoryInfo(Path.Combine(root.FullName, "recovered"));
                Task<int?> Recover(TabReader source) => ServiceLessonRecovery.RestoreAsync(vault, marker,
                    target, keys, sessions, fresh, source, new RecoveredHistory(row, "match", () => { }), default).AsTask();
                // The first schedule snapshot predates the confirmation. The
                // corrected snapshot must be usable without removing anything.
                var earlier = new TabReader(request, default);
                Assert.Null(await Recover(earlier));
                Assert.Equal(1, earlier.Calls);
                Assert.False(Path.Exists(target.FullName));
                Assert.Empty(root.EnumerateDirectories(".migo-lessons-*"));
                Assert.Equal(1, await Recover(lookup));
                Assert.Equal(1, lookup.Calls);
                Assert.True(Path.Exists(target.FullName));
                return;
            }
            using var cancel = new CancellationTokenSource();
            var destination = new DirectoryInfo(Path.Combine(root.FullName, "destination"));
            string Occupant() => Path.Combine(destination.FullName, "existing.txt");
            var history = new RecoveredHistory(row, change, () =>
            {
                if (install)
                {
                    Assert.False(Path.Exists(destination.FullName));
                    var stage = Assert.Single(root.EnumerateDirectories(".migo-lessons-*"));
                    Assert.Throws<IOException>(() => new ServiceLessonBackup(vault, true));
                    if (change == "staged")
                        File.WriteAllBytes(Path.Combine(stage.FullName, "register", "accepted.bin"), [1]);
                    if (change is "occupied" or "empty")
                    {
                        destination.Create();
                        if (change == "occupied") File.WriteAllText(Occupant(), "preserve");
                    }
                    if (change == "revision") stamp = stamp with { GrantRevision = 2 };
                }
                if (change == "logout") sessions.Logout(fresh.Handle, fresh.View);
                if (change == "cancel") cancel.Cancel();
                if (change == "backup") File.WriteAllBytes(Path.Combine(vault.FullName, "latest.bin"), [1]);
            });
            using var reopened = install ? null : new ServiceLessonJournal(working, register, vault, keys, Context, Venue, true);
            Task<int?> Check() => install
                ? ServiceLessonRecovery.RestoreAsync(vault, marker, destination, keys, sessions, fresh, lookup, history,
                    cancel.Token).AsTask()
                : ServiceLessonRecovery.VerifyAsync(reopened!, sessions, fresh, lookup, history, cancel.Token).AsTask();
            switch (change)
            {
                case "foreign" when install: await Assert.ThrowsAnyAsync<CryptographicException>(Check); break;
                case "foreign": await Assert.ThrowsAsync<InvalidOperationException>(Check); break;
                case "empty":
                    await Assert.ThrowsAnyAsync<IOException>(Check);
                    Assert.Empty(destination.EnumerateFileSystemInfos());
                    break;
                case "occupied":
                    await Assert.ThrowsAnyAsync<IOException>(Check);
                    Assert.Equal("preserve", File.ReadAllText(Occupant()));
                    Assert.Single(destination.EnumerateFileSystemInfos());
                    break;
                case "staged": await Assert.ThrowsAsync<IOException>(Check); break;
                case "revision":
                case "logout": await Assert.ThrowsAsync<ClubFailure>(Check); break;
                case "cancel": await Assert.ThrowsAnyAsync<OperationCanceledException>(Check); break;
                case "backup": await Assert.ThrowsAsync<InvalidDataException>(Check); break;
                case "match": Assert.Equal(1, await Check()); break;
                default: Assert.Null(await Check()); break;
            }
            if (install)
            {
                Assert.Equal(change is "match" or "occupied" or "empty", Path.Exists(destination.FullName));
                Assert.Empty(root.EnumerateDirectories(".migo-lessons-*"));
                Assert.Equal(marker, Convert.ToHexString(File.ReadAllBytes(Path.Combine(register.FullName, "accepted.bin"))));
            }
            Assert.Equal(change is "grant" or "display" or "foreign" ? 0 : 1, lookup.Calls);
            Assert.Equal(change switch
            {
                "grant" or "display" or "receipt" or "foreign" => 0,
                "time" or "missing" or "price" or "coach" => 1,
                _ => 2
            }, history.Calls);
        }
        finally { root.Delete(true); }
    }
}

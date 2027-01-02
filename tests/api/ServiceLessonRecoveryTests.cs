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
    public async Task RestoredJournalNeedsTheExactReceiptAndBothHistoryQueriesUnderCurrentAccess(string change)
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
                async Task<int?> Recover(TabReader source)
                {
                    ServiceLessonJournal.Restore(vault, marker, target, keys, Context, Venue);
                    using var copy = new ServiceLessonJournal(new(Path.Combine(target.FullName, "working")),
                        new(Path.Combine(target.FullName, "register")), vault, keys, Context, Venue, true);
                    return await ServiceLessonRecovery.VerifyAsync(copy, sessions, fresh, source,
                        new RecoveredHistory(row, "match", () => { }), default);
                }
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
            var history = new RecoveredHistory(row, change, () =>
            {
                if (change == "logout") sessions.Logout(fresh.Handle, fresh.View);
                if (change == "cancel") cancel.Cancel();
                if (change == "backup") File.WriteAllBytes(Path.Combine(vault.FullName, "latest.bin"), [1]);
            });
            using var reopened = new ServiceLessonJournal(working, register, vault, keys, Context, Venue, true);
            Task<int?> Check() => ServiceLessonRecovery.VerifyAsync(reopened, sessions, fresh, lookup, history,
                cancel.Token).AsTask();
            switch (change)
            {
                case "foreign": await Assert.ThrowsAsync<InvalidOperationException>(Check); break;
                case "logout": await Assert.ThrowsAsync<ClubFailure>(Check); break;
                case "cancel": await Assert.ThrowsAnyAsync<OperationCanceledException>(Check); break;
                case "backup": await Assert.ThrowsAsync<InvalidDataException>(Check); break;
                case "match": Assert.Equal(1, await Check()); break;
                default: Assert.Null(await Check()); break;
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

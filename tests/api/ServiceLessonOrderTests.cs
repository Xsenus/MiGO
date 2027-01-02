using System.Security.Cryptography;
using System.Text.Json;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;
using MiGO.Api.Modules.Schedule;
using Xunit;

namespace MiGO.Api.Tests;

public sealed partial class PricedServiceStartsTests
{
    private sealed class MissingReceipt(bool perQuote = false) : IServiceSelectionLookup
    {
        internal int Calls;
        public ValueTask<PricedConfirmationResult> LookupSelectionAsync(VerifiedVenueCalendarContext actor,
            SubmittedServiceChoice choice, CancellationToken ct)
        {
            Assert.Equal(Context, actor);
            Assert.Equal(perQuote ? choice.Displayed.QuoteId.ToString("N") : "lesson-order", choice.Key);
            Calls++;
            return ValueTask.FromResult(default(PricedConfirmationResult));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeparateServerKeysAreRequiredAndEachAttemptSurvivesDeviceExpiry(bool perQuote)
    {
        var staff = new HistoryStaffSessions.Assignment(Context, Venue, "Администратор");
        var stamp = new PostgresVenueAuthority.VenueStamp(1, 1, Guid.NewGuid());
        var sessions = new HistoryStaffSessions(clock, _ => staff, (_, _) =>
            ValueTask.FromResult(new HistoryStaffSessions.Access(SessionVerification.Current, stamp)));
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        var device = await sessions.LoginAsync(code, default, default);
        var terms = Terms();
        var plan = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1, new(First, 3, 30, []), terms);
        var reader = new ServiceLessonRead(Book(terms), clock, _ => plan);
        var list = await reader.ReadAsync(Context, Venue, JsonSerializer.SerializeToElement(Array.Empty<int>()),
            default, device.View);
        Assert.NotNull(list);
        var lookup = new MissingReceipt(perQuote);
        var writes = new List<Guid>();
        var order = new ServiceLessonOrder(reader, sessions, Context, Venue,
            quote => perQuote ? quote.ToString("N") : "lesson-order", lookup,
            (_, _, row, _) => { writes.Add(row.Quote); return Task.CompletedTask; });
        foreach (var row in list.Options)
        {
            var input = Displayed(row);
            var page = await reader.ReadAsync(Context, Venue, input, default, device.View);
            order.Reviewed(device, Assert.IsType<ServiceLessonRead.Reply>(page));
            Assert.Equal(!perQuote && row != list.Options[0], (await order.RunAsync(device, input, true, default)).Changed);
        }
        Assert.Equal(2, list.Options.Length);
        var count = perQuote ? 2 : 1;
        Assert.Equal(list.Options.Take(count).Select(row => row.Quote), writes);
        Assert.Equal(count, lookup.Calls);
        Assert.True(sessions.IsOpen(device.View));
        clock.Now = device.Until;
        Assert.False(sessions.IsOpen(device.View));
        var fresh = await sessions.LoginAsync(code, device.Handle, default);
        foreach (var row in list.Options.Take(count).Reverse())
        {
            var input = Displayed(row);
            await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(fresh, input, false, default));
            Assert.Null((await order.RunAsync(fresh, input, false, default, device.Recovery)).Receipt);
        }
        Assert.Equal(count * 2, lookup.Calls);
        Assert.Equal(list.Options.Take(count).Select(row => row.Quote), writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrderRequiresTheCheckedChoiceAndNeverWritesAgainAfterAnUncertainDispatch(bool interrupted)
    {
        var staff = new HistoryStaffSessions.Assignment(Context, Venue, "Администратор");
        var stamp = new PostgresVenueAuthority.VenueStamp(1, 1, Guid.NewGuid());
        var sessions = new HistoryStaffSessions(clock, _ => staff, (_, _) =>
            ValueTask.FromResult(new HistoryStaffSessions.Access(SessionVerification.Current, stamp)));
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        var device = await sessions.LoginAsync(code, default, default);
        var other = await sessions.LoginAsync(code, default, default);
        var terms = Terms();
        var plan = new ServiceLessonRead.Plan("Берлин", "Europe/Berlin", 1, new(First, 3, 30, []), terms);
        var reader = new ServiceLessonRead(Book(terms), clock, _ => plan);
        var pages = await reader.ReadAsync(Context, Venue, JsonSerializer.SerializeToElement(Array.Empty<int>()),
            default, device.View);
        Assert.NotNull(pages);
        var input = Displayed(pages.Options[0]);
        var alternative = Displayed(pages.Options[1]);
        var lookup = new MissingReceipt();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        var order = new ServiceLessonOrder(reader, sessions, Context, Venue, _ => "lesson-order", lookup,
            async (_, view, choice, _) =>
            {
                Interlocked.Increment(ref writes);
                Assert.Same(device, view);
                Assert.Equal(pages.Options[0], choice);
                started.SetResult();
                await release.Task;
                if (interrupted) throw new IOException();
            });
        Assert.Null((await order.RunAsync(device, input, false, default)).Receipt);
        Assert.True((await order.RunAsync(device, input, true, default)).Changed);
        order.Reviewed(device, pages);
        Assert.True((await order.RunAsync(device, input, true, default)).Changed);
        var checkedPage = await reader.ReadAsync(Context, Venue, input, default, device.View);
        order.Reviewed(device, Assert.IsType<ServiceLessonRead.Reply>(checkedPage));
        Assert.True((await order.RunAsync(device, alternative, true, default)).Changed);
        Assert.True((await order.RunAsync(other, input, true, default)).Changed);
        source.Decision = AvailabilityDecision.Occupied;
        Assert.True((await order.RunAsync(device, input, true, default)).Changed);
        Assert.Equal(0, writes);
        Assert.Equal(0, lookup.Calls);
        source.Decision = AvailabilityDecision.Eligible;
        var first = order.RunAsync(device, input, true, default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(new ServiceLessonOrder.Result(false, null), await order.RunAsync(device, input, true, default));
            await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(other, input, false, default));
            Assert.True((await order.RunAsync(device, alternative, true, default)).Changed);
            await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(other, input, false, default, device.Recovery));
        }
        finally { release.SetResult(); }
        if (interrupted) await Assert.ThrowsAsync<IOException>(() => first);
        else Assert.Null((await first).Receipt);
        clock.Now = Deadline;
        Assert.Null((await order.RunAsync(device, input, false, default)).Receipt);
        Assert.Null((await order.RunAsync(device, input, true, default)).Receipt);
        Assert.Equal(1, writes);
        Assert.Equal(interrupted ? 3 : 4, lookup.Calls);
        var partition = order.Partition(device);
        Assert.NotNull(partition);
        Assert.True(sessions.Logout(device.Handle, device.View));
        var fresh = await sessions.LoginAsync(code, default, default);
        Assert.Equal(partition, order.Partition(fresh));
        Assert.NotEqual(device.Recovery, fresh.Recovery);
        await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(fresh, input, true, default, device.Recovery));
        await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(fresh, input, true, default));
        await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(fresh, input, false, default, fresh.Recovery));
        foreach (var stranger in new[] {
            staff with { Venue = Guid.NewGuid() },
            staff with { Actor = new("fixture-b", new(Guid.NewGuid(), new(Guid.NewGuid(), Account))) },
            staff with { Actor = new("fixture-a", new(Guid.NewGuid(), new(Tenant, Guid.NewGuid()))) }
        })
        {
            var unrelated = fresh with { Staff = stranger };
            Assert.Null(order.Partition(unrelated));
            await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(unrelated, input, false, default, device.Recovery));
        }
        var reissued = fresh with { IssuedUnder = stamp with { GrantRevision = 2 } };
        Assert.NotEqual(partition, order.Partition(reissued));
        await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(reissued, input, false, default, device.Recovery));
        Assert.Equal(interrupted ? 3 : 4, lookup.Calls);
        Assert.Null((await order.RunAsync(fresh, input, false, default, device.Recovery)).Receipt);
        Assert.Equal(interrupted ? 4 : 5, lookup.Calls);
        Assert.Equal(1, writes);
    }
}

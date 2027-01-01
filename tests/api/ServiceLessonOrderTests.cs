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
    private sealed class MissingReceipt : IServiceSelectionLookup
    {
        internal int Calls;
        public ValueTask<PricedConfirmationResult> LookupSelectionAsync(VerifiedVenueCalendarContext actor,
            SubmittedServiceChoice choice, CancellationToken ct)
        {
            Assert.Equal(Context, actor);
            Assert.Equal("lesson-order", choice.Key);
            Calls++;
            return ValueTask.FromResult(default(PricedConfirmationResult));
        }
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
        var order = new ServiceLessonOrder(reader, sessions, Context, Venue, "lesson-order", lookup,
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
            await Assert.ThrowsAsync<ClubFailure>(() => order.RunAsync(device, alternative, true, default));
        }
        finally { release.SetResult(); }
        if (interrupted) await Assert.ThrowsAsync<IOException>(() => first);
        else Assert.Null((await first).Receipt);
        clock.Now = Deadline;
        Assert.Null((await order.RunAsync(device, input, false, default)).Receipt);
        Assert.Null((await order.RunAsync(device, input, true, default)).Receipt);
        Assert.Equal(1, writes);
        Assert.Equal(interrupted ? 3 : 4, lookup.Calls);
    }
}

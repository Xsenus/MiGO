using System.Security.Cryptography;
using MiGO.Api.Modules.Access;
using MiGO.Api.Modules.Booking;
using MiGO.Api.Modules.LocalClub;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class HistoryStaffSessionsTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock clock = new();
    private readonly string a = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
    private readonly string b = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
    private readonly Guid subject = Guid.NewGuid(), venue = Guid.NewGuid();

    private HistoryStaffSessions Sessions(Func<HistoryStaffSessions.Assignment, CancellationToken,
        ValueTask<SessionVerification>>? check = null)
    {
        HistoryStaffSessions.Assignment Bind(string name) =>
            new(new(name, new(Guid.NewGuid(), new(Guid.NewGuid(), subject))), venue, name);
        var directory = new Dictionary<string, HistoryStaffSessions.Assignment>
        {
            [StaffCodeVerifier.Digest(a)] = Bind("fixture-a"),
            [StaffCodeVerifier.Digest(b)] = Bind("fixture-b")
        };
        return new(clock, digest => directory.GetValueOrDefault(digest),
            check ?? ((_, _) => ValueTask.FromResult(SessionVerification.Current)));
    }

    [Fact]
    public async Task AssignmentsNeverCrossClubsOrDevicesAndOnlyMatchingViewCanClose()
    {
        var sessions = Sessions();
        var first = await sessions.LoginAsync(a.ToLowerInvariant(), default, default);
        var second = await sessions.LoginAsync(b, default, default);
        var tablet = await sessions.LoginAsync(a, default, default);
        Assert.NotEqual(first.Staff.Actor.Session.Scope.TenantId, second.Staff.Actor.Session.Scope.TenantId);
        Assert.Equal(first.Staff, tablet.Staff);
        Assert.NotEqual(first.Handle, tablet.Handle);
        Assert.NotEqual(first.View, first.Handle);
        Assert.NotEqual(first.Handle, first.Staff.Actor.Session.SessionId);
        Assert.Equal(first, await sessions.CurrentAsync(first.Handle, null, default));
        await Assert.ThrowsAsync<ClubFailure>(() => sessions.CurrentAsync(first.Handle, second.View, default).AsTask());
        await Assert.ThrowsAsync<ClubFailure>(() => sessions.CurrentAsync(first.Handle, Guid.Empty, default).AsTask());
        await Assert.ThrowsAsync<ClubFailure>(() => sessions.LoginAsync(b, first.Handle, default).AsTask());
        Assert.False(sessions.Logout(first.Handle, tablet.View));
        Assert.True(sessions.Logout(first.Handle, first.View));
        Assert.False(sessions.Logout(first.Handle, first.View));
        Assert.Throws<ClubFailure>(() => sessions.RequireOpen(first));
        sessions.RequireOpen(second);
        sessions.RequireOpen(tablet);
        var replacement = await sessions.LoginAsync(a, first.Handle, default);
        Assert.NotEqual(first.View, replacement.View);
        await Assert.ThrowsAsync<ClubFailure>(() => sessions.CurrentAsync(first.Handle, first.View, default).AsTask());
    }

    [Fact]
    public async Task RecheckTheAssignmentBeforeReturningAnAwaitedReceipt()
    {
        var revoked = false;
        var sessions = Sessions((staff, _) => ValueTask.FromResult(revoked && staff.Name == "fixture-a"
            ? SessionVerification.Unconfirmed : SessionVerification.Current));
        var first = await sessions.LoginAsync(a, default, default);
        var other = await sessions.LoginAsync(b, default, default);
        var pending = await sessions.CurrentAsync(first.Handle, first.View, default);
        revoked = true;
        Assert.Throws<ClubFailure>(() => sessions.RequireOpen(pending));
        sessions.RequireOpen(other);
        revoked = false;
        await Assert.ThrowsAsync<ClubFailure>(() => sessions.CurrentAsync(first.Handle, null, default).AsTask());
        Assert.Equal(other, await sessions.CurrentAsync(other.Handle, other.View, default));
    }

    [Fact]
    public async Task ATransientFailureRetainsTheDeviceButRevocationIsFinal()
    {
        var status = SessionVerification.Unconfirmed;
        var sessions = Sessions((_, _) => ValueTask.FromResult(status));
        await Assert.ThrowsAsync<ClubFailure>(() => sessions.LoginAsync(a, default, default).AsTask());
        status = SessionVerification.Current;
        var ticket = await sessions.LoginAsync(a, default, default);
        status = SessionVerification.Unavailable;
        var error = await Assert.ThrowsAsync<ClubFailure>(() => sessions.CurrentAsync(ticket.Handle, null, default).AsTask());
        Assert.Equal("unavailable", error.Code);
        sessions.RequireOpen(ticket);
        status = SessionVerification.Unconfirmed;
        await Assert.ThrowsAsync<ClubFailure>(() => sessions.CurrentAsync(ticket.Handle, null, default).AsTask());
        status = SessionVerification.Current;
        await Assert.ThrowsAsync<ClubFailure>(() => sessions.CurrentAsync(ticket.Handle, null, default).AsTask());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LogoutOrExpiryWinsWhileCheckingD2(bool logout)
    {
        var wait = new TaskCompletionSource<SessionVerification>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var sessions = Sessions((_, _) => ++calls == 1 ? ValueTask.FromResult(SessionVerification.Current) : new(wait.Task));
        var ticket = await sessions.LoginAsync(a, default, default);
        var read = sessions.CurrentAsync(ticket.Handle, ticket.View, default).AsTask();
        Assert.False(read.IsCompleted);
        if (logout) Assert.True(sessions.Logout(ticket.Handle, ticket.View));
        else clock.Now = ticket.Until;
        wait.SetResult(SessionVerification.Current);
        await Assert.ThrowsAsync<ClubFailure>(() => read);
    }

    [Fact]
    public async Task InvalidCodesNeverReachD2AndAttemptsAreBounded()
    {
        int calls = 0;
        var sessions = Sessions((_, _) => { calls++; return ValueTask.FromResult(SessionVerification.Current); });
        for (int i = 0; i < 30; i++)
            await Assert.ThrowsAsync<ClubFailure>(() => sessions.LoginAsync("invalid", default, default).AsTask());
        var error = await Assert.ThrowsAsync<ClubFailure>(() => sessions.LoginAsync(a, default, default).AsTask());
        Assert.Equal("limit", error.Code);
        Assert.Equal(0, calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sessions.LoginAsync(a, default, new CancellationToken(true)).AsTask());
    }
}

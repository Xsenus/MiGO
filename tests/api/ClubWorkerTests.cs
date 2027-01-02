using Microsoft.Extensions.Logging;
using MiGO.Api.Modules.LocalClub;
using Npgsql;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ClubWorkerTests
{
    private sealed class Batch : INoticeDelivery
    {
        internal readonly List<NoticeLease> Items = Enumerable.Range(1, 8)
            .Select(_ => new NoticeLease(Guid.NewGuid(), Guid.NewGuid())).ToList();
        internal readonly List<NoticeLease> Sent = [];
        internal readonly List<NoticeLease> Deferred = [];
        internal int Claims;
        internal Exception? ClaimError;
        internal Func<NoticeLease, int> Send = _ => 1;
        internal Func<NoticeLease, int> Reschedule = _ => 1;

        public Task<List<NoticeLease>> Claim(CancellationToken ct)
        {
            Claims++;
            return ClaimError is null ? Task.FromResult(Items) : Task.FromException<List<NoticeLease>>(ClaimError);
        }

        public Task<int> Deliver(NoticeLease item, CancellationToken ct)
        {
            Sent.Add(item);
            return Task.FromResult(Send(item));
        }

        public Task<int> Fail(NoticeLease item, CancellationToken ct)
        {
            Deferred.Add(item);
            return Task.FromResult(Reschedule(item));
        }
    }

    private sealed class Warnings : ILogger<ClubWorker>
    {
        internal readonly List<string> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format)
        {
            Assert.Null(error);
            Assert.Equal(LogLevel.Warning, level);
            Lines.Add(format(state, error));
        }
    }

    [Fact]
    public async Task BothSchedulesStartAndShutdownWaitsForBoth()
    {
        using var stop = new CancellationTokenSource();
        var entered = new List<string>();
        var closed = new System.Collections.Concurrent.ConcurrentBag<string>();
        async Task Hold(string work, CancellationToken ct)
        {
            entered.Add(work);
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { closed.Add(work); }
        }
        var pending = ClubWorker.RunSchedulesAsync(ct => Hold("inbox", ct), ct => Hold("play", ct), stop.Token);
        Assert.Equal(new[] { "inbox", "play" }, entered);
        Assert.False(pending.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(entered, closed.Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnexpectedFailureStopsTheOtherScheduleAndReachesTheHost(bool inboxFails)
    {
        var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool stopped = false;
        async Task Wait(CancellationToken ct)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { stopped = true; }
        }
        Task Fail(CancellationToken _) => fault.Task;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var worker = ClubWorker.RunSchedulesAsync(inboxFails ? Fail : Wait, inboxFails ? Wait : Fail, limit.Token);
        fault.SetException(new InvalidOperationException("test fault"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker);
        Assert.Equal("test fault", error.Message);
        Assert.True(stopped);
    }

    [Fact]
    public async Task RescheduleFailureDoesNotAbandonOtherLeasesOrClaimAgain()
    {
        var queue = new Batch();
        var warnings = new Warnings();
        queue.Send = item => item == queue.Items[0] || item == queue.Items[4]
            ? throw new NpgsqlException("private") : 1;
        queue.Reschedule = item => item == queue.Items[0] ? throw new NpgsqlException("private") : 1;
        await ClubWorker.DispatchOnceAsync(queue, new(warnings), default);
        Assert.Equal(1, queue.Claims);
        Assert.Equal(queue.Items, queue.Sent);
        Assert.Equal(new[] { queue.Items[0], queue.Items[4] }, queue.Deferred);
        Assert.Equal("Local inbox retry status unknown. Unacknowledged leases will expire.", Assert.Single(warnings.Lines));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedTimeoutsEmitOneWarningAndNeverRetryInPlace(bool unableToReschedule)
    {
        var queue = new Batch
        {
            Send = _ => throw new TimeoutException("private"),
            Reschedule = _ => unableToReschedule ? throw new TimeoutException("private") : 0
        };
        var warnings = new Warnings();
        await ClubWorker.DispatchOnceAsync(queue, new(warnings), default);
        Assert.Equal(1, queue.Claims);
        Assert.Equal(queue.Items, queue.Sent);
        Assert.Equal(queue.Items, queue.Deferred);
        Assert.Equal(unableToReschedule
            ? "Local inbox retry status unknown. Unacknowledged leases will expire."
            : "Local inbox delivery deferred.", Assert.Single(warnings.Lines));
    }

    [Fact]
    public async Task StoppingTheWorkerDoesNotRescheduleOrStartTheNextDelivery()
    {
        using var stop = new CancellationTokenSource();
        var warnings = new Warnings();
        var queue = new Batch { Send = _ => { stop.Cancel(); throw new NpgsqlException("private"); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClubWorker.DispatchOnceAsync(queue, new(warnings), stop.Token));
        Assert.Single(queue.Sent);
        Assert.Empty(queue.Deferred);
        Assert.Empty(warnings.Lines);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClubWorker.DispatchOnceAsync(queue, new(warnings), stop.Token));
        Assert.Equal(1, queue.Claims);
    }

    [Fact]
    public async Task NoWriteIsNotAnErrorAndUnexpectedFailuresStillSurface()
    {
        var queue = new Batch { Send = _ => 0 };
        var warnings = new Warnings();
        await ClubWorker.DispatchOnceAsync(queue, new(warnings), default);
        Assert.Equal(queue.Items, queue.Sent);
        queue.Send = _ => throw new InvalidOperationException();
        await Assert.ThrowsAsync<InvalidOperationException>(() => ClubWorker.DispatchOnceAsync(queue, new(warnings), default));
        Assert.Empty(queue.Deferred);
        Assert.Empty(warnings.Lines);
    }

    [Fact]
    public void SuccessfulStepsDoNotClearOtherFailures()
    {
        var warnings = new Warnings();
        var signals = new ClubWorkerSignals(warnings);
        var steps = Enum.GetValues<ClubWork>();
        foreach (var step in steps)
        {
            signals.Resumed(step);
            signals.Failed(step);
        }
        Assert.Equal(5, warnings.Lines.Distinct().Count());
        signals.Resumed(ClubWork.Channels);
        signals.Resumed(ClubWork.Channels);
        foreach (var step in steps) signals.Failed(step);
        Assert.Equal(7, warnings.Lines.Count);
        Assert.Equal("Local club worker resumed Channels.", warnings.Lines[5]);
        Assert.Equal(warnings.Lines[4], warnings.Lines[6]);
        foreach (var step in steps.Reverse()) signals.Resumed(step);
        Assert.Equal(12, warnings.Lines.Count);
        Assert.Equal(steps.Reverse().Select(step => $"Local club worker resumed {step}."), warnings.Lines.Skip(7));
    }

    [Fact]
    public async Task RepeatedClaimOutagesReportEachTransitionOnceAndOnlyForTheAffectedQueue()
    {
        var a = new Batch { ClaimError = new TimeoutException("private") };
        var b = new Batch();
        var left = new Warnings();
        var right = new Warnings();
        var outage = new ClubWorkerSignals(left);
        for (int i = 0; i < 120; i++)
            await ClubWorker.DispatchOnceAsync(a, outage, default);
        Assert.Single(left.Lines);
        await ClubWorker.DispatchOnceAsync(b, new(right), default);
        Assert.Empty(right.Lines);
        Assert.Equal(b.Items, b.Sent);
        a.ClaimError = new NpgsqlException("private");
        await ClubWorker.DispatchOnceAsync(a, outage, default);
        Assert.Single(left.Lines);
        Assert.Empty(a.Sent);
        Assert.Empty(a.Deferred);
        a.ClaimError = null;
        await ClubWorker.DispatchOnceAsync(a, outage, default);
        Assert.Equal(a.Items, a.Sent);
        a.Items.Clear();
        await ClubWorker.DispatchOnceAsync(a, outage, default);
        a.ClaimError = new TimeoutException("private");
        await ClubWorker.DispatchOnceAsync(a, outage, default);
        Assert.Equal(124, a.Claims);
        Assert.Equal(new[]
        {
            "Local inbox temporarily unavailable. Unacknowledged leases will expire.",
            "Local club worker resumed InboxClaim.",
            "Local inbox temporarily unavailable. Unacknowledged leases will expire."
        }, left.Lines);
    }

    [Fact]
    public async Task ClaimTimeoutDoesNotStopTheNextTickOrAnIndependentQueue()
    {
        var a = new Batch { ClaimError = new TimeoutException("private") };
        var b = new Batch();
        var warnings = new Warnings();
        await ClubWorker.DispatchOnceAsync(a, new(warnings), default);
        Assert.Empty(a.Sent);
        Assert.Empty(a.Deferred);
        Assert.Single(warnings.Lines);
        await ClubWorker.DispatchOnceAsync(b, new(warnings), default);
        a.ClaimError = null;
        await ClubWorker.DispatchOnceAsync(a, new(warnings), default);
        Assert.Equal(a.Items, a.Sent);
        Assert.Equal(b.Items, b.Sent);
        Assert.Empty(b.Deferred);
        Assert.Equal(2, a.Claims);
        Assert.Equal(1, b.Claims);
    }
}

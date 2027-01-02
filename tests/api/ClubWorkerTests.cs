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
    public async Task RescheduleFailureDoesNotAbandonOtherLeasesOrClaimAgain()
    {
        var queue = new Batch();
        var warnings = new Warnings();
        queue.Send = item => item == queue.Items[0] || item == queue.Items[4]
            ? throw new NpgsqlException("private") : 1;
        queue.Reschedule = item => item == queue.Items[0] ? throw new NpgsqlException("private") : 1;
        await ClubWorker.DispatchOnceAsync(queue, warnings, default);
        Assert.Equal(1, queue.Claims);
        Assert.Equal(queue.Items, queue.Sent);
        Assert.Equal(new[] { queue.Items[0], queue.Items[4] }, queue.Deferred);
        Assert.DoesNotContain(warnings.Lines, line => line.Contains("private"));
    }

    [Fact]
    public async Task ClaimTimeoutDoesNotStopTheNextTickOrAnIndependentQueue()
    {
        var a = new Batch { ClaimError = new TimeoutException("private") };
        var b = new Batch();
        var warnings = new Warnings();
        await ClubWorker.DispatchOnceAsync(a, warnings, default);
        Assert.Empty(a.Sent);
        Assert.Empty(a.Deferred);
        Assert.Single(warnings.Lines);
        await ClubWorker.DispatchOnceAsync(b, warnings, default);
        a.ClaimError = null;
        await ClubWorker.DispatchOnceAsync(a, warnings, default);
        Assert.Equal(a.Items, a.Sent);
        Assert.Equal(b.Items, b.Sent);
        Assert.Empty(b.Deferred);
        Assert.Equal(2, a.Claims);
        Assert.Equal(1, b.Claims);
    }
}

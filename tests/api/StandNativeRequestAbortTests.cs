using MiGO.Schedule.ReadProbe;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class StandNativeRequestAbortTests
{
    private static readonly TimeSpan TestGuard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task HandlerCanFinishBeforeDriverStartsWaiting()
    {
        using var native = new CancellationTokenSource();
        var witness = new StandNativeRequestAbort();
        witness.Bind(native.Token);
        // Старая подписка жила внутри обработчика. Воспроизводим конкретный порядок без сети, часов и гонок.
        bool oldWitness = false;
        using var handlerOwned = native.Token.Register(() => oldWitness = true);
        using (var later = native.Token.Register(() => handlerOwned.Dispose()))
            native.Cancel();
        Assert.False(oldWitness);
        Assert.True(witness.IsRequested);
        await witness.WaitAsync(CancellationToken.None).WaitAsync(TestGuard);
    }

    [Fact]
    public async Task DriverCanWaitBeforeHandlerBindsNativeToken()
    {
        using var native = new CancellationTokenSource();
        var witness = new StandNativeRequestAbort();
        var pending = witness.WaitAsync(CancellationToken.None);
        Assert.False(pending.IsCompleted);
        witness.Bind(native.Token);
        Assert.False(witness.IsRequested);
        Assert.False(pending.IsCompleted);
        native.Cancel();
        await pending.WaitAsync(TestGuard);
        Assert.True(witness.IsRequested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadlineAloneIsNeverNativeEvidence(bool bind)
    {
        var witness = new StandNativeRequestAbort();
        using var native = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        if (bind) witness.Bind(native.Token);
        var wait = witness.WaitAsync(deadline.Token);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TestGuard));
        Assert.False(witness.IsRequested);
    }

    [Fact]
    public async Task LateNativeCannotOverrideAnExpiredProofDeadline()
    {
        var witness = new StandNativeRequestAbort();
        using var native = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        witness.Bind(native.Token);
        deadline.Cancel();
        native.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => witness.WaitAsync(deadline.Token).WaitAsync(TestGuard));
    }

    [Fact]
    public void RejectsMissingOrSecondNativeToken()
    {
        var witness = new StandNativeRequestAbort();
        using var native = new CancellationTokenSource();
        Assert.Throws<InvalidOperationException>(() => witness.Bind(CancellationToken.None));
        witness.Bind(native.Token);
        Assert.Throws<InvalidOperationException>(() => witness.Bind(native.Token));
    }
}

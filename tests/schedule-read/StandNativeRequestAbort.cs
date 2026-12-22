namespace MiGO.Schedule.ReadProbe;

/// <summary>Одноразовый свидетель отмены реального запроса. Тестовый драйвер, а не HTTP-обработчик,
/// владеет ожиданием: завершение обработчика не может отписать ещё не вызванный callback.</summary>
internal sealed class StandNativeRequestAbort
{
    private readonly TaskCompletionSource<CancellationToken> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal bool IsRequested => bound.Task.IsCompletedSuccessfully && bound.Task.Result.IsCancellationRequested;

    internal void Bind(CancellationToken requestAborted)
    {
        if (!requestAborted.CanBeCanceled || !bound.TrySetResult(requestAborted))
            throw new InvalidOperationException("Expected one native, cancellable HTTP request token.");
    }

    internal async Task WaitAsync(CancellationToken deadline)
    {
        deadline.ThrowIfCancellationRequested();
        var native = await bound.Task.WaitAsync(deadline);
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Register вызывает callback и для уже отменённого native token. Deadline не может подать этот сигнал.
        using var registration = native.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), signal);
        await signal.Task.WaitAsync(deadline);
        deadline.ThrowIfCancellationRequested();
    }
}

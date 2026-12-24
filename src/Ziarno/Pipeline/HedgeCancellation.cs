using Ziarno.Activities;

namespace Ziarno.Pipeline;

#pragma warning disable ZIARNO026 // An internal attempt keeps its part in the experimental activity registry.

/// <summary>An attempt has one shared wait for its callbacks, whether it was cancelled by the parent or by the race.</summary>
internal sealed class HedgeCancellation : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _source = new();
    private readonly CancellationTokenRegistration _parent;
    private readonly AiActivity.RetainedWork? _work;
    private Task? _cancellation;
    private TaskCompletionSource? _disposal;

    internal HedgeCancellation(CancellationToken parent)
    {
        _work = AiActivity.RetainCurrentWork();
        Token = _source.Token;
        _parent = parent.UnsafeRegister(static state => _ = ((HedgeCancellation)state!).CancelAsync(), this);
    }

    internal CancellationToken Token { get; }

    internal IDisposable? UseActivity() => _work?.Use();

    internal T InvokeActivity<T>(Func<T> operation) => _work is null ? operation() : _work.Invoke(operation);

    internal Task CancelAsync()
    {
        lock (_gate)
        {
            if (_disposal is not null) return _cancellation ?? Task.CompletedTask;
            // CancelAsync sets the token state now and runs the callbacks outside the lock.
            return _cancellation ??= ObserveCancellationAsync();
        }
    }

    private async Task ObserveCancellationAsync()
    {
        try
        {
            await _source.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A callback error is observed separately. The end of the request and its settlement need their own wait.
        }
    }

    public ValueTask DisposeAsync() => DisposeAsync(stream: null);

    internal ValueTask DisposeAsync(IAsyncDisposable? stream)
    {
        TaskCompletionSource finished;
        Task? cancellation;
        lock (_gate)
        {
            if (_disposal is not null) return new ValueTask(_disposal.Task);
            finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposal = finished;
            cancellation = _cancellation;
        }
        _ = DisposeCoreAsync(stream, cancellation, finished);
        return new ValueTask(finished.Task);
    }

    private async Task DisposeCoreAsync(IAsyncDisposable? stream, Task? cancellation, TaskCompletionSource finished)
    {
        try
        {
            try
            {
                await _parent.DisposeAsync().ConfigureAwait(false);
                if (cancellation is not null) await cancellation.ConfigureAwait(false);
                if (stream is not null)
                {
                    using var activityContext = UseActivity();
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _source.Dispose();
                if (_work is not null) await _work.DisposeAsync().ConfigureAwait(false);
            }
            finished.TrySetResult();
        }
        catch (Exception error) { finished.TrySetException(error); }
    }
}

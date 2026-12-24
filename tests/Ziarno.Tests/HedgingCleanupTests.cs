using Ziarno.Pipeline;

namespace Ziarno.Tests;

public sealed class HedgingCleanupTests
{
    [Fact]
    public async Task Callback_failure_does_not_dispose_losing_stream_while_move_next_is_running()
    {
        var ct = TestContext.Current.CancellationToken;
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var moveNext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enumerator = new DisposalProbe(moveNext.Task);
        await using var cancellation = new HedgeCancellation(CancellationToken.None);
        using var registration = cancellation.Token.Register(() =>
        {
            callback.TrySetResult();
            throw new InvalidOperationException("Synthetic error of the cancellation callback.");
        });

        var cleanup = FallbackChatClient.AbandonAsync(moveNext.Task, cancellation, enumerator);
        try
        {
            await callback.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var observationWindow = Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            Assert.Same(observationWindow, await Task.WhenAny(cleanup, observationWindow));
            ct.ThrowIfCancellationRequested();
            Assert.Equal(0, enumerator.DisposeCalls);
        }
        finally
        {
            moveNext.TrySetResult();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }

        Assert.Equal(1, enumerator.DisposeCalls);
        Assert.True(enumerator.MoveNextCompletedAtDisposal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Parent_cancellation_is_observed_before_disposing_a_losing_or_winning_stream(bool winner)
    {
        var ct = TestContext.Current.CancellationToken;
        using var parent = new CancellationTokenSource();
        await using var cancellation = new HedgeCancellation(parent.Token);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Token.Register(() =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(15));
        });
        var enumerator = new DisposalProbe(Task.CompletedTask);
        Task? cleanup = null;
        try
        {
            await parent.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var callbacks = cancellation.CancelAsync();
            Assert.Same(callbacks, cancellation.CancelAsync());
            Assert.False(callbacks.IsCompleted);
            cleanup = winner
                ? cancellation.DisposeAsync(enumerator).AsTask()
                : FallbackChatClient.AbandonAsync(Task.CompletedTask, cancellation, enumerator);
            Assert.False(cleanup.IsCompleted);
            Assert.Equal(0, enumerator.DisposeCalls);
        }
        finally
        {
            release.Set();
            if (cleanup is not null) await cleanup.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        Assert.Equal(1, enumerator.DisposeCalls);
    }

    [Fact]
    public async Task Parent_cancellation_cannot_run_callbacks_once_winner_stream_disposal_has_started()
    {
        var ct = TestContext.Current.CancellationToken;
        using var parent = new CancellationTokenSource();
        await using var cancellation = new HedgeCancellation(parent.Token);
        var stream = new BlockingDisposalProbe();
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Token.Register(() => callback.TrySetResult());
        var cleanup = cancellation.DisposeAsync(stream).AsTask();
        try
        {
            await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await parent.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(cancellation.Token.IsCancellationRequested);
            Assert.False(callback.Task.IsCompleted);
        }
        finally
        {
            stream.Release.TrySetResult();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
    }

    private sealed class BlockingDisposalProbe : IAsyncDisposable
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask DisposeAsync()
        {
            Entered.TrySetResult();
            await Release.Task;
        }
    }

    private sealed class DisposalProbe(Task pendingMoveNext) : IAsyncDisposable
    {
        private int _disposeCalls;

        public int DisposeCalls => Volatile.Read(ref _disposeCalls);
        public bool MoveNextCompletedAtDisposal { get; private set; }

        public ValueTask DisposeAsync()
        {
            MoveNextCompletedAtDisposal = pendingMoveNext.IsCompleted;
            Interlocked.Increment(ref _disposeCalls);
            return ValueTask.CompletedTask;
        }
    }
}

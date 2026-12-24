using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Activities;

/// <summary>
/// Admitted work with a cutoff token. Dispose releases the root hold; holds from <see cref="Retain"/> keep the entry until writes and
/// hooks end. <see cref="Completion"/> confirms that they have ended and that the ACK was saved, not merely that cancellation was requested.
/// </summary>
[Experimental(ZiarnoDiagnostics.Activities)]
public abstract class AiActivity : IAsyncDisposable
{
    private sealed class Frame(AiActivity activity, RetainedWork? work, Frame? previous, Frame? parent)
    {
        public AiActivity Activity { get; } = activity;
        public RetainedWork? Work { get; } = work;
        public Frame? Previous { get; } = previous;
        public Frame? Parent { get; } = parent;
        public bool Closed { get; set; }
    }
    private static readonly AsyncLocal<Frame?> Ambient = new();
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _token;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _holds = 1;
    private bool _rootClosed;
    private bool _finishing;
    private bool _cancellationRequested;
    private bool _hasUnconfirmedEffect;

    protected AiActivity(AiActivityOwner owner)
    {
        Owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _token = _stop.Token;
        // The waiting side may use a barrier in another process instead of this Task; an ACK error is still observed.
        _ = _completion.Task.ContinueWith(static faulted => _ = faulted.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    public AiActivityOwner Owner { get; }
    public CancellationToken CancellationToken => _token;
    public Task Completion => _completion.Task;
    public static AiActivity? Current => Ambient.Value?.Activity;

    /// <summary>Also covers outer Use scopes in this flow. Without an explicit Use the library cannot detect that code waits for itself, so a timeout is still required.</summary>
    public static bool IsInCurrentFlow(AiActivityOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        for (var frame = Ambient.Value; frame is not null; frame = frame.Previous)
            if (frame.Activity.Owner == owner && !frame.Activity.Completion.IsCompleted) return true;
        return false;
    }

    /// <summary>Sets the scope explicitly in the caller's context. An old AsyncLocal copy does not give the right to a new activity.</summary>
    public IDisposable Use()
    {
        var parent = OwnFrame();
        return Use(parent?.Work, parent);
    }

    private Frame? OwnFrame()
    {
        for (var frame = Ambient.Value; frame is not null; frame = frame.Previous)
            if (ReferenceEquals(frame.Activity, this)) return frame;
        return null;
    }

    private IDisposable Use(RetainedWork? work, Frame? parent = null) => new AmbientScope(EnterFrame(work, parent));

    private Frame EnterFrame(RetainedWork? work, Frame? parent)
    {
        lock (_gate)
        {
            if (!IsOpenUnderLock(work, parent)) throw ClosedScope();
            var frame = new Frame(this, work, Ambient.Value, parent);
            Ambient.Value = frame;
            return frame;
        }
    }

    /// <summary>
    /// Holds work that has already started before it is released to the background, including settlement after cancellation. This is not a
    /// new admission. After the root hold has been released, it requires a current, open hold of this activity.
    /// </summary>
    public IAsyncDisposable Retain() => RetainWork();

    /// <summary>Takes a hold from the current or the root scope. <see cref="RetainedWork.Use"/> binds it to a task.</summary>
    public RetainedWork RetainWork() => TryRetainWork(OwnFrame()) ?? throw ClosedScope();

    /// <summary>
    /// Hands over a hold from the current scope while it is still open, e.g. to a write queue. Returns null when there is no scope.
    /// A closed hold that is still visible in a copy of the execution context refuses to hand work over.
    /// </summary>
    public static RetainedWork? RetainCurrentWork() => TryRetainCurrentWork(out var work) ? work : throw ClosedScope();

    /// <summary>Returns false when the copied context points to a closed scope. Returns true and null when there is no scope.</summary>
    public static bool TryRetainCurrentWork(out RetainedWork? work)
    {
        var frame = Ambient.Value;
        work = frame?.Activity.TryRetainWork(frame);
        return frame is null || work is not null;
    }

    private RetainedWork? TryRetainWork(Frame? parent)
    {
        lock (_gate)
        {
            if (!IsOpenUnderLock(parent?.Work, parent)) return null;
            var retained = new RetainedWork(this);
            _holds++;
            return retained;
        }
    }

    public ValueTask DisposeAsync()
    {
        bool finish;
        lock (_gate)
        {
            if (_rootClosed) return _finishing && !Completion.IsCompleted ? new ValueTask(Completion) : ValueTask.CompletedTask;
            _rootClosed = true;
            finish = ReleaseUnderLock();
        }
        return finish ? new ValueTask(FinishAsync()) : ValueTask.CompletedTask;
    }

    /// <summary>Durable ACK after the work has actually ended; an exception leaves the entry open, so completion is never falsely reported.</summary>
    protected abstract ValueTask OnCompletedAsync();

    /// <summary>Ends local handling without an ACK when the result of a side effect remains unknown.</summary>
    protected virtual void OnUnconfirmed() { }

    /// <summary>Diagnostics that do not change the lifetime. An implementation should not reveal the owner identifier in the log.</summary>
    protected virtual void OnFailure(Exception error) { }

    /// <summary>Requests cancellation for all callbacks outside the lock; the callback itself also keeps the activity entry alive.</summary>
    protected void RequestCancellation()
    {
        Task cancellation;
        lock (_gate)
        {
            if (_finishing || _cancellationRequested) return;
            _cancellationRequested = true;
            _holds++;
            // The token state changes synchronously before the lock is released; CancelAsync runs the callbacks on the thread pool.
            cancellation = _stop.CancelAsync();
        }
        _ = ObserveCancellationAsync(cancellation);

        async Task ObserveCancellationAsync(Task cancellation)
        {
            try { await cancellation.ConfigureAwait(false); }
            catch (Exception error) { Report(cancellation.Exception is { InnerExceptions.Count: > 1 } aggregate ? aggregate : error); }
            finally
            {
                try { await ReleaseAsync().ConfigureAwait(false); }
                catch (Exception) { /* The ACK error is already in Completion and in diagnostics; the entry stays open. */ }
            }
        }
    }

    private ValueTask ReleaseAsync()
    {
        lock (_gate)
        {
            if (!ReleaseUnderLock()) return ValueTask.CompletedTask;
        }
        return new ValueTask(FinishAsync());
    }

    private bool ReleaseUnderLock()
    {
        if (--_holds != 0) return false;
        _finishing = true;
        return true;
    }

    private bool IsOpenUnderLock(RetainedWork? work, Frame? frame)
    {
        for (var scope = frame; scope is not null; scope = scope.Parent)
            if (scope.Closed) return false;
        return !(work is null ? _rootClosed : work.Released);
    }

    private static InvalidOperationException ClosedScope() => new("The scope that performs the work is already closed.");

    private ValueTask ReleaseWorkAsync(RetainedWork work, bool unconfirmed)
    {
        bool finish;
        lock (_gate)
        {
            if (work.Released) return ValueTask.CompletedTask;
            work.Released = true;
            _hasUnconfirmedEffect |= unconfirmed;
            finish = ReleaseUnderLock();
        }
        return finish ? new ValueTask(FinishAsync()) : ValueTask.CompletedTask;
    }

    private async Task FinishAsync()
    {
        try
        {
            if (_hasUnconfirmedEffect)
            {
                OnUnconfirmed();
                throw new InvalidOperationException("The effects of the activity are unresolved. The entry remains for reconciliation.");
            }
            await OnCompletedAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Report(error);
            _stop.Dispose();
            _completion.TrySetException(error);
            throw;
        }
        _stop.Dispose();
        _completion.TrySetResult();
    }

    private void Report(Exception error)
    {
        try { OnFailure(error); }
        catch (Exception) { /* A diagnostics error must not abandon a hold or replace the ACK. */ }
    }

    /// <summary>Hold that is checked on every attempt to hand over work from this scope.</summary>
    [Experimental(ZiarnoDiagnostics.Activities)]
    public sealed class RetainedWork : IAsyncDisposable
    {
        private readonly AiActivity _activity;

        internal RetainedWork(AiActivity activity) => _activity = activity;

        internal bool Released { get; set; }

        /// <summary>Sets the hold in the current flow for the duration of an operation.</summary>
        public IDisposable Use() => _activity.Use(this);

        /// <summary>
        /// Starts an operation in the context of this hold and restores the caller's activity context.
        /// The captured context can be used until the hold is released, also in a task or a callback.
        /// </summary>
        public T Invoke<T>(Func<T> operation)
        {
            ArgumentNullException.ThrowIfNull(operation);
            var frame = _activity.EnterFrame(this, parent: null);
            try { return operation(); }
            // The caller returns to the previous context, but the started task and its callbacks use the hold until it is released.
            finally { Ambient.Value = frame.Previous; }
        }

        /// <summary>Releases the hold and allows completion to be confirmed when no work remains.</summary>
        public ValueTask DisposeAsync() => _activity.ReleaseWorkAsync(this, unconfirmed: false);

        internal async ValueTask DisposeForPipelineAsync()
        {
            try { await DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { /* The result of the confirmation stays in AiActivity.Completion. */ }
        }

        /// <summary>Releases the local hold and leaves the durable entry for reconciliation, even when the remaining tasks end.</summary>
        public ValueTask ReleaseUnconfirmedAsync() => _activity.ReleaseWorkAsync(this, unconfirmed: true);
    }

    private sealed class AmbientScope(Frame frame) : IDisposable
    {
        public void Dispose()
        {
            lock (frame.Activity._gate)
            {
                if (frame.Closed) return;
                if (!ReferenceEquals(Ambient.Value, frame))
                    throw new InvalidOperationException("Activity scopes must be closed in reverse order, in the same flow.");
                frame.Closed = true;
                Ambient.Value = frame.Previous;
            }
        }
    }
}

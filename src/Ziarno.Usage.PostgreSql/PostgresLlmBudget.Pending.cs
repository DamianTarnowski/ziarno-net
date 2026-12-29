using Microsoft.Extensions.Logging;
using Ziarno.Budgets;

namespace Ziarno.Usage.PostgreSql;

// Settlements postponed during a break in the work of the database. Meanwhile the reservation keeps its estimate in the limit until it expires,
// and the state on it (CommitSent) makes sure that a repeated settlement does not charge the cost twice.
public sealed partial class PostgresLlmBudget
{
    /// <summary>The memory limit for a long outage. Above it a settlement fails at once, as it would without the queue.</summary>
    private const int PendingCapacity = 10_000;

    /// <summary>One attempt from the queue. With a working database a settlement takes milliseconds; only a lock held by someone else takes longer.</summary>
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(100), NoticeLimit = TimeSpan.FromSeconds(10), CloseGrace = TimeSpan.FromSeconds(2);

    private readonly Lock _pendingLock = new();
    private readonly Queue<PendingSettlement> _pending = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _pendingWorker = Task.CompletedTask;
    private volatile Task _pendingNotices = Task.CompletedTask;
    private bool _pendingRunning;
    private volatile bool _pendingClosed;
    private Task? _dispose;
    private long _unsettled;

    /// <summary>How long closing may take to write postponed settlements; tests shorten it.</summary>
    internal TimeSpan CloseWindow { get; init; } = PostgresOutage.Window;

    /// <summary>
    /// How many costs this object gave up without knowing that they are in the counters: the database did not return before closing ended, the
    /// reservation expired while the result of COMMIT was unknown, or the database refused the write. The amount and the tenant of each are in the log
    /// at the error level. Errors that <see cref="SettleAsync"/> passed to the caller as exceptions are not counted.
    /// </summary>
    public long Unsettled => Interlocked.Read(ref _unsettled);

    // Without an error it only joins a queue that is already working: further calls then do not wait for the connection timeout.
    private bool TryDefer(BudgetReservation reservation, Reservation state, decimal cost, Exception? error)
    {
        lock (_pendingLock)
        {
            if (state.Queued || state.Confirmed)
            {
                return true;
            }

            if (_pendingClosed || _pending.Count >= PendingCapacity || (error is null && !_pendingRunning))
            {
                return false;
            }

            _pending.Enqueue(new PendingSettlement(reservation, state, cost));
            state.Queued = true;
            if (!_pendingRunning)
            {
                _pendingRunning = true;

                // Without the context of the request that happened to hit the outage: the queue settles other tenants too.
                using var _ = ExecutionContext.IsFlowSuppressed() ? default(IDisposable) : ExecutionContext.SuppressFlow();
                _pendingWorker = Task.Run(SettlePendingAsync);
                _logger?.LogWarning(error, "Budget: the database is unavailable; settlements wait in a queue and will be written when it returns");
            }

            return true;
        }
    }

    private async Task SettlePendingAsync()
    {
        var pause = FirstPause;
        while (true)
        {
            PendingSettlement? next;
            lock (_pendingLock)
            {
                if (!_pending.TryPeek(out next))
                {
                    _pendingRunning = false;
                    return;
                }
            }

            var done = true;
            try
            {
                // A short attempt, and after a failure the entry goes to the end: a locked counter of one tenant must not hold up the others.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                limit.CancelAfter(_pendingClosed ? QuickRetryLimit : AttemptLimit);
                var (_, updated) = await SettleInDatabaseAsync(next.Reservation, next.State, next.Cost, limit.Token).ConfigureAwait(false);
                if (updated is not null)
                {
                    _pendingNotices = NotifyPendingAsync(_pendingNotices, next, updated);
                }
            }
            catch (Exception ex) when (_stopping.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                AbandonPending();
                return;
            }
            catch (Exception ex) when (PostgresOutage.Is(ex) || ex is OperationCanceledException)
            {
                done = false;
                _logger?.LogDebug(ex, "Budget: a settlement from the queue failed; it is tried again after the others");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogAbandoned(next.Reservation.Request, next.Cost, "the database refused a write from the queue", ex);
            }

            lock (_pendingLock)
            {
                if (_pending.TryDequeue(out var tried))
                {
                    tried.State.Queued = !done;
                    if (!done) _pending.Enqueue(tried);
                }
            }

            if (done)
            {
                pause = FirstPause;
                continue;
            }

            await Task.Delay(pause, _stopping.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            pause = pause < TimeSpan.FromSeconds(1) ? pause * 2 : pause;
        }
    }

    // Threshold notifications go beside the queue, one at a time and with a limit: an application callback that never returns does not stop settlements.
    private async Task NotifyPendingAsync(Task previous, PendingSettlement settled, List<(Counter Counter, decimal Spent)> updated)
    {
        await previous.ConfigureAwait(false);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(NoticeLimit);
            var token = limit.Token;
            await Task.Run(() => NotifyThresholdsAsync(settled.Reservation, settled.State, updated, token), token).WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger?.LogWarning(ex, "Budget: the threshold notification for {Tenant} was interrupted (the callback took too long, or the application is closing)", settled.Reservation.Request.Subject.Tenant);
        }
    }

    // One line for each tenant and currency: after a long outage there may be thousands of settlements.
    private void AbandonPending()
    {
        PendingSettlement[] left;
        lock (_pendingLock)
        {
            left = [.. _pending.Where(static p => p.Cost > 0m)];
            _pending.Clear();
            _pendingRunning = false;
        }

        Interlocked.Add(ref _unsettled, left.Length);
        foreach (var group in left.GroupBy(static p => (p.Reservation.Request.Subject.Tenant, p.Reservation.Request.Currency)))
        {
            _logger?.LogError("Budget: {Cost} {Currency} for {Tenant} ({Count} settlements) not confirmed in the counters: the database did not return before the application closed",
                group.Sum(static p => p.Cost), group.Key.Currency, group.Key.Tenant, group.Count());
        }
    }

    private void LogAbandoned(BudgetRequest request, decimal cost, string reason, Exception? error)
    {
        if (cost == 0m)
        {
            return;   // only the release of a reservation; it expires without a trace in the costs
        }

        Interlocked.Increment(ref _unsettled);
        _logger?.LogError(error, "Budget: {Cost} {Currency} for {Model}, tenant {Tenant}, not confirmed in the counters: {Reason}",
            cost, request.Currency, request.Model, request.Subject.Tenant, reason);
    }

    /// <summary>Stops the work: postponed settlements get a few seconds to be written, and the amounts that remain go to the log.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_pendingLock)
        {
            return new ValueTask(_dispose ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        // Called under the lock of the queue, so nothing joins it from now on.
        _pendingClosed = true;
        if (!_pendingWorker.IsCompleted)
        {
            _stopping.CancelAfter(CloseWindow);
            await Task.WhenAny(_pendingWorker, Task.Delay(CloseWindow + CloseGrace)).ConfigureAwait(false);
            if (!_pendingWorker.IsCompleted)
            {
                AbandonPending();   // the driver did not honour the cancellation in time
            }
        }

        // The notification callback belongs to the application, so closing waits for it only briefly. The cancellation source stays open for it.
        await Task.WhenAny(_pendingNotices, Task.Delay(CloseGrace)).ConfigureAwait(false);
        await _stopping.CancelAsync().WaitAsync(CloseGrace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _dataSource.DisposeAsync().ConfigureAwait(false);
    }

    private sealed record PendingSettlement(BudgetReservation Reservation, Reservation State, decimal Cost);
}

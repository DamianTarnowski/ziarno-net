using Microsoft.Extensions.Logging;

namespace Ziarno.Budgets;

/// <summary>
/// Snapshot of a single budget counter after a cost has been settled; the input for evaluating alert thresholds
/// (<see cref="BudgetThresholdMonitor"/>).
/// </summary>
/// <param name="Counter">Kind of counter (daily/monthly, for the tenant or the user).</param>
/// <param name="Period">Counter period (<c>yyyy-MM-dd</c> or <c>yyyy-MM</c>).</param>
/// <param name="Spent">Confirmed settled spending in the period (in the currency <paramref name="Currency"/>).</param>
/// <param name="Limit">The limit configured for this counter; <c>null</c> means no limit.</param>
/// <param name="Currency">Currency of the limit and the spending (for example <c>USD</c>).</param>
public sealed record BudgetCounterSnapshot(
    BudgetCounter Counter,
    string Period,
    decimal Spent,
    decimal? Limit,
    string Currency)
{
    /// <summary>Fraction of the limit used (<c>Spent / Limit</c>); <c>null</c> when the limit is not positive.</summary>
    public decimal? UsageRatio => Limit is { } max and > 0m ? BudgetThresholdMonitor.SafeRatio(Spent, max) : null;

    /// <summary>Amount remaining to the limit (never negative); <c>null</c> when there is no limit.</summary>
    public decimal? Remaining => Limit is not { } max
        ? null
        : max <= 0m || Spent >= max
            ? 0m
            : max - Math.Max(0m, Spent);
}

/// <summary>
/// A budget threshold crossing event (for example 80% or 100% of a daily or monthly limit).
/// For tenant counters (<see cref="BudgetCounter.TenantDaily"/>, <see cref="BudgetCounter.TenantMonthly"/>)
/// <see cref="Subject"/> has <see cref="BudgetSubject.User"/> = <c>null</c>, so that a tenant alert does not point at an arbitrary person
/// and is deduplicated once per tenant and period.
/// </summary>
public sealed record BudgetThresholdCrossing(
    BudgetSubject Subject,
    BudgetCounter Counter,
    string Period,
    decimal Threshold,
    decimal Spent,
    decimal Limit,
    string Currency,
    DateTimeOffset Timestamp)
{
    /// <summary>Fraction of the limit used at the moment the threshold was crossed.</summary>
    public decimal UsageRatio => Limit > 0m ? BudgetThresholdMonitor.SafeRatio(Spent, Limit) : 0m;

    /// <summary>Whether the budget is exhausted at the time of the event (threshold of 100%, or confirmed spending ≥ limit).</summary>
    public bool IsExhausted => Threshold >= 1.0m || (Limit > 0m && Spent >= Limit);
}

/// <summary>
/// Receives notifications about crossed budget thresholds (for example to send a warning email, write a journal entry or emit a metric at
/// 80% of the limit). It is called outside locks and after the settlement transaction has been committed; its exception never reverts or
/// breaks the budget settlement. The settlement waits for it, so it must be quick and must not collect the video or batch that is being
/// settled: a batch would be counted twice, and a video whose settlement is waiting too is refused with
/// <see cref="InvalidOperationException"/>. With several application instances, deduplication works within one process instance, so the
/// observer should be idempotent with respect to the tuple <c>(Subject, Counter, Period, Threshold)</c>.
/// </summary>
public interface IBudgetThresholdObserver
{
    /// <summary>Handles a single budget threshold crossing.</summary>
    ValueTask OnThresholdCrossedAsync(BudgetThresholdCrossing crossing, CancellationToken cancellationToken = default);
}

/// <summary>
/// Settings for notifications about crossed budget thresholds, for <see cref="InMemoryLlmBudget"/> and database-backed budget
/// implementations.
/// </summary>
public sealed class BudgetThresholdOptions
{
    /// <summary>Default warning thresholds: 80% and 100% of the limit.</summary>
    public static IReadOnlyList<decimal> DefaultThresholds { get; } = [0.8m, 1.0m];

    /// <summary>
    /// Limit usage thresholds in the range <c>(0, 1]</c> (for example <c>0.8m</c> for 80% and <c>1.0m</c> for 100%).
    /// Ignored when a custom <see cref="Monitor"/> is set.
    /// </summary>
    public IReadOnlyList<decimal> Thresholds { get; set; } = DefaultThresholds;

    /// <summary>Optional asynchronous observer called after every newly crossed threshold.</summary>
    public IBudgetThresholdObserver? Observer { get; set; }

    /// <summary>
    /// Optional delegate called after every newly crossed threshold (works alone or alongside <see cref="Observer"/>). The same rules as
    /// for <see cref="IBudgetThresholdObserver"/> apply.
    /// </summary>
    public Func<BudgetThresholdCrossing, CancellationToken, ValueTask>? OnThresholdCrossed { get; set; }

    /// <summary>
    /// Optional shared monitor that deduplicates notifications. It lets the application, among other things, call
    /// <see cref="BudgetThresholdMonitor.Reset"/> after raising the limit of a tenant or user.
    /// </summary>
    public BudgetThresholdMonitor? Monitor { get; set; }

    /// <summary>Whether at least one notification recipient is configured (<see cref="Observer"/> or <see cref="OnThresholdCrossed"/>).</summary>
    public bool HasSubscriber => Observer is not null || OnThresholdCrossed is not null;

    /// <summary>
    /// Validates the thresholds and returns the configured <see cref="Monitor"/>, or creates a new <see cref="BudgetThresholdMonitor"/>.
    /// </summary>
    public BudgetThresholdMonitor CreateMonitor(TimeProvider? time = null) =>
        Monitor ?? new BudgetThresholdMonitor(Thresholds, time);
}

/// <summary>
/// Thread-safe, memory-bounded monitor of budget threshold crossings.
/// It emits an event at most once per process for each <c>(payer, counter, period, threshold)</c>, separates tenant counters from user
/// counters, removes all entries of a user from memory on GDPR anonymization (<see cref="AnonymizeUser"/>) and isolates observer
/// errors. It can be attached to the built-in budgets through <see cref="BudgetThresholdOptions"/> or called directly from a custom
/// <see cref="ILlmBudget"/>.
/// </summary>
public sealed partial class BudgetThresholdMonitor
{
    /// <summary>Default limit of remembered deduplication keys (protects the memory of a long-running process).</summary>
    public const int DefaultMaxTrackedKeys = 65_536;

    private readonly decimal[] _thresholds;
    private readonly TimeProvider _time;
    private readonly int _maxTrackedKeys;
    private readonly Lock _lock = new();
    private readonly Dictionary<NotifiedKey, LinkedListNode<NotifiedKey>> _notified = [];
    private readonly LinkedList<NotifiedKey> _order = new();

    public BudgetThresholdMonitor(
        IEnumerable<decimal>? thresholds = null,
        TimeProvider? time = null,
        int maxTrackedKeys = DefaultMaxTrackedKeys)
    {
        if (maxTrackedKeys is < 64 or > 1_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTrackedKeys), maxTrackedKeys, "maxTrackedKeys must be in the range 64–1,000,000.");
        }

        _thresholds = NormalizeThresholds(thresholds ?? BudgetThresholdOptions.DefaultThresholds);
        _time = time ?? TimeProvider.System;
        _maxTrackedKeys = maxTrackedKeys;
    }

    /// <summary>Unique thresholds in the range <c>(0, 1]</c>, in ascending order.</summary>
    public IReadOnlyList<decimal> Thresholds => _thresholds;

    /// <summary>
    /// Checks the given counter snapshots and returns only newly crossed thresholds (in the order of counters and ascending thresholds),
    /// marking them as reported for the current period.
    /// </summary>
    public IReadOnlyList<BudgetThresholdCrossing> Evaluate(
        BudgetSubject subject,
        IReadOnlyList<BudgetCounterSnapshot> counters)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(counters);
        if (counters.Count == 0)
        {
            return [];
        }

        var timestamp = _time.GetUtcNow();
        List<BudgetThresholdCrossing>? crossings = null;

        lock (_lock)
        {
            for (var i = 0; i < counters.Count; i++)
            {
                var counter = counters[i];
                if (counter is null || counter.Limit is not { } limit || limit <= 0m || counter.Spent <= 0m || string.IsNullOrEmpty(counter.Period))
                {
                    continue;
                }

                var isUser = counter.Counter is BudgetCounter.UserDaily or BudgetCounter.UserMonthly;
                if (isUser && string.IsNullOrEmpty(subject.User))
                {
                    continue;
                }

                var effectiveSubject = isUser ? subject : new BudgetSubject(subject.Tenant);
                var userKey = isUser ? subject.User! : "";

                for (var t = 0; t < _thresholds.Length; t++)
                {
                    var threshold = _thresholds[t];
                    if (!HasCrossed(counter.Spent, limit, threshold))
                    {
                        break; // thresholds are sorted in ascending order
                    }

                    var key = new NotifiedKey(isUser ? "user" : "tenant", subject.Tenant, userKey, counter.Counter, counter.Period, threshold);
                    if (!_notified.ContainsKey(key))
                    {
                        var node = _order.AddLast(key);
                        _notified[key] = node;
                        TrimLocked();
                        (crossings ??= []).Add(new BudgetThresholdCrossing(
                            effectiveSubject,
                            counter.Counter,
                            counter.Period,
                            threshold,
                            counter.Spent,
                            limit,
                            counter.Currency,
                            timestamp));
                    }
                }
            }
        }

        return crossings is null ? [] : crossings;
    }

    /// <summary>
    /// Evaluates the thresholds and notifies the given recipients outside the lock. Recipient errors (other than the caller's cancellation
    /// or <see cref="OutOfMemoryException"/>) are logged without revealing the user identifier and never interrupt the budget settlement.
    /// </summary>
    public async ValueTask<IReadOnlyList<BudgetThresholdCrossing>> EvaluateAndNotifyAsync(
        BudgetSubject subject,
        IReadOnlyList<BudgetCounterSnapshot> counters,
        IBudgetThresholdObserver? observer,
        Func<BudgetThresholdCrossing, CancellationToken, ValueTask>? callback = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        var crossings = Evaluate(subject, counters);
        await NotifyCrossingsAsync(crossings, observer, callback, logger, cancellationToken).ConfigureAwait(false);
        return crossings;
    }

    /// <summary>
    /// Notifies the given recipients about previously computed threshold crossings (outside the lock) with full exception isolation.
    /// </summary>
    public static async ValueTask NotifyCrossingsAsync(
        IReadOnlyList<BudgetThresholdCrossing> crossings,
        IBudgetThresholdObserver? observer,
        Func<BudgetThresholdCrossing, CancellationToken, ValueTask>? callback = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(crossings);
        if (crossings.Count == 0 || (observer is null && callback is null))
        {
            return;
        }

        CompositeLlmBudget.LeaveForObserver();
        for (var i = 0; i < crossings.Count; i++)
        {
            var crossing = crossings[i];
            if (observer is not null)
            {
                try
                {
                    await observer.OnThresholdCrossedAsync(crossing, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (logger is not null)
                    {
                        LogObserverFailed(logger, crossing.Subject.Tenant, crossing.Counter, crossing.Period, crossing.Threshold, LoggedException.From(ex));
                    }
                }
            }

            if (callback is not null)
            {
                try
                {
                    await callback(crossing, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (logger is not null)
                    {
                        LogObserverFailed(logger, crossing.Subject.Tenant, crossing.Counter, crossing.Period, crossing.Threshold, LoggedException.From(ex));
                    }
                }
            }
        }
    }

    /// <summary>
    /// GDPR account deletion: immediately removes from the monitor's memory exactly the deduplication entries of the user
    /// (in the given tenant or in all tenants).
    /// </summary>
    public int AnonymizeUser(string? tenant, string user)
    {
        ArgumentException.ThrowIfNullOrEmpty(user);
        lock (_lock)
        {
            return RemoveWhereLocked(k =>
                k.Scope == "user" && k.User == user && (tenant is null || BudgetTier.BelongsTo(k.Tenant, tenant)));
        }
    }

    /// <summary>
    /// Clears the remembered thresholds: for everyone (<c>null</c>), for a whole tenant (a payer without a user; this includes its users)
    /// or for a given (tenant, user) pair. Useful after raising a limit during a period.
    /// </summary>
    public void Reset(BudgetSubject? subject = null)
    {
        lock (_lock)
        {
            if (subject is null)
            {
                _notified.Clear();
                _order.Clear();
                return;
            }

            if (subject.User is null)
            {
                _ = RemoveWhereLocked(k => BudgetTier.BelongsTo(k.Tenant, subject.Tenant));
            }
            else
            {
                _ = RemoveWhereLocked(k => k.Scope == "user" && k.Tenant == subject.Tenant && k.User == subject.User);
            }
        }
    }

    internal static decimal SafeRatio(decimal spent, decimal limit)
    {
        if (spent <= 0m || limit <= 0m)
        {
            return 0m;
        }

        try
        {
            return spent / limit;
        }
        catch (OverflowException)
        {
            return decimal.MaxValue;
        }
    }

    private static bool HasCrossed(decimal spent, decimal limit, decimal threshold)
    {
        // threshold is in (0, 1], so limit * threshold never exceeds decimal.MaxValue.
        var target = limit * threshold;
        return target > 0m ? spent >= target : SafeRatio(spent, limit) >= threshold;
    }

    private static decimal[] NormalizeThresholds(IEnumerable<decimal> thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        var set = new SortedSet<decimal>();
        foreach (var value in thresholds)
        {
            if (value <= 0m || value > 1.0m)
            {
                throw new ArgumentOutOfRangeException(nameof(thresholds), value, "Every budget threshold must be in the range (0, 1] (for example 0.8 for 80%).");
            }

            set.Add(value);
        }

        if (set.Count == 0)
        {
            throw new ArgumentException("Provide at least one budget threshold in the range (0, 1].", nameof(thresholds));
        }

        return [.. set];
    }

    private int RemoveWhereLocked(Func<NotifiedKey, bool> predicate)
    {
        var removed = 0;
        var node = _order.First;
        while (node is not null)
        {
            var next = node.Next;
            if (predicate(node.Value))
            {
                _notified.Remove(node.Value);
                _order.Remove(node);
                removed++;
            }

            node = next;
        }

        return removed;
    }

    private void TrimLocked()
    {
        while (_notified.Count > _maxTrackedKeys && _order.First is { } oldest)
        {
            _notified.Remove(oldest.Value);
            _order.RemoveFirst();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Budget: the observer of threshold {Threshold:P0} for counter {Counter} ({Period}), tenant {Tenant}, reported an error")]
    private static partial void LogObserverFailed(ILogger logger, string tenant, BudgetCounter counter, string period, decimal threshold, LoggedException exception);

    private readonly record struct NotifiedKey(string Scope, string Tenant, string User, BudgetCounter Counter, string Period, decimal Threshold);
}

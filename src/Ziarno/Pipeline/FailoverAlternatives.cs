namespace Ziarno.Pipeline;

/// <summary>
/// Whether failover still has another model to try for this call. <see cref="FallbackChatClient"/> passes this information to the retry
/// layer: a timeout is not retried on the same model while a fallback is available
/// (<see cref="RetryOptions.TimeoutRetriesWithFallback"/>). It travels in the flow context (<see cref="AsyncLocal{T}"/>) rather than in
/// <c>ChatOptions</c>: nothing has to be stripped before the provider, and it does not reach the request, traces or records.
/// </summary>
internal static class FailoverAlternatives
{
    private static readonly AsyncLocal<Func<bool>?> Current = new();

    /// <summary>An answer that is always "yes" / always "no": without hedging the model order is fixed at the start of the call.</summary>
    public static readonly Func<bool> Yes = static () => true;

    /// <inheritdoc cref="Yes"/>
    public static readonly Func<bool> No = static () => false;

    /// <summary>
    /// Reads the value at the start of a candidate's call (retry layer) and clears it, so below this point (the provider, its HTTP, anything
    /// called on the way) the value is gone and cannot reach another, nested pipeline. Null: the call does not come from failover (e.g. a
    /// custom pipeline with <see cref="RetryingChatClient"/>), so there is no fallback and the regular retries apply. A change of an
    /// <see cref="AsyncLocal{T}"/> inside an async method does not flow back to the caller, so failover does not notice it.
    /// </summary>
    public static Func<bool>? Take()
    {
        var value = Current.Value;
        if (value is not null)
        {
            Current.Value = null;
        }

        return value;
    }

    /// <summary>
    /// Starts a candidate's call with the answer about the fallback in place. The value is set only for the synchronous start: async methods
    /// below capture the flow context at their first <c>await</c>, so they see it until the end of their call, while nothing remains at the
    /// caller (also in a stream iterator).
    /// </summary>
    public static T Start<T>(Func<bool> hasAlternative, Func<T> start)
    {
        var previous = Current.Value;
        Current.Value = hasAlternative;
        try
        {
            return start();
        }
        finally
        {
            Current.Value = previous;
        }
    }
}

/// <summary>
/// Fallbacks in a hedging race: the candidates failover can still start (the queue). A running candidate asks at the moment of its
/// timeout, from a different thread than the race loop, hence a counter instead of reading the queue. Models already running do not count:
/// it is not known whether they will answer (they may be waiting for a retry after a 429 or be just as silent), and handing over to them
/// blindly would end the race with an error and no retries by anyone. In that case the regular retries apply.
/// </summary>
internal sealed class RaceAlternatives(int queued)
{
    private int _queued = queued;

    public bool Any() => Volatile.Read(ref _queued) > 0;

    /// <summary>Candidates removed from the queue: one was started, or the queue was cleared after an error without failover.</summary>
    public void Dequeued(int count = 1) => Interlocked.Add(ref _queued, -count);
}

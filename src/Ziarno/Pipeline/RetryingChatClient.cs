using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Ziarno.Pipeline;

/// <summary>
/// Retries a call after a transient error (<see cref="LlmException.IsTransient"/>), using the provider's Retry-After or exponential backoff
/// with jitter. A stream is retried only if no chunk has been emitted yet. For a task that still has a fallback model, a timeout is retried
/// at most <see cref="RetryOptions.TimeoutRetriesWithFallback"/> times (by default not at all): a silent provider then does not hold the
/// user for (1 + <see cref="RetryOptions.MaxRetries"/>) × the timeout, but hands over to failover immediately. Other transient errors are
/// retried <see cref="RetryOptions.RetriesWithFallback"/> times while a healthy fallback is waiting.
/// </summary>
internal sealed partial class RetryingChatClient(IChatClient innerClient, RetryOptions retry, ILogger logger, bool stopOnBillingFailure)
    : DelegatingChatClient(innerClient)
{
    /// <summary>The client below belongs to the provider's client cache, which disposes it.</summary>
    protected override void Dispose(bool disposing)
    {
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = messages as IList<ChatMessage> ?? [.. messages];
        var next = FailoverAlternatives.Take();
        var timeouts = 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await base.GetResponseAsync(history, options, cancellationToken).ConfigureAwait(false);
            }
            catch (LlmException ex) when (ShouldRetry(ex, attempt, ref timeouts, next, out var delay))
            {
                ProviderUsageProgress.AddRetried(ex);
                LogRetry(logger, ex.Provider, ex.ProviderModel ?? ex.ModelAlias, ex.Kind, attempt + 1, (long)delay.TotalMilliseconds);
                await PauseAsync(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = messages as IList<ChatMessage> ?? [.. messages];
        var next = FailoverAlternatives.Take();   // the iterator body starts in the first MoveNextAsync, i.e. under failover
        var timeouts = 0;
        for (var attempt = 0; ; attempt++)
        {
            var yielded = false;
            TimeSpan? retryDelay = null;
            await using (var updates = base.GetStreamingResponseAsync(history, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken))
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await updates.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (LlmException ex) when (!yielded && ShouldRetry(ex, attempt, ref timeouts, next, out var delay))
                    {
                        ProviderUsageProgress.AddRetried(ex);
                        LogRetry(logger, ex.Provider, ex.ProviderModel ?? ex.ModelAlias, ex.Kind, attempt + 1, (long)delay.TotalMilliseconds);
                        retryDelay = delay;
                        break;
                    }

                    if (!hasNext)
                    {
                        yield break;
                    }

                    yielded = true;
                    yield return updates.Current;
                }
            }

            if (retryDelay is { } wait)
            {
                await PauseAsync(wait, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private const string PauseKey = "ziarno.internal.cancelled_between_attempts";

    /// <summary>
    /// Cancellation in the pause before a retry: no request is on its way, and <see cref="ProviderUsageProgress.AddRetried"/> has already noted what
    /// the earlier attempts cost (rejections, 429 and 5xx, cost nothing).
    /// </summary>
    internal static bool CancelledBetweenAttempts(Exception? error) => error is OperationCanceledException && error.Data.Contains(PauseKey);

    private static async Task PauseAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            ex.Data[PauseKey] = true;
            throw;
        }
    }

    // timeouts: how many timeouts this call has already had, counted separately from 429/5xx.
    private bool ShouldRetry(LlmException error, int attempt, ref int timeouts, FailoverNext? next, out TimeSpan delay)
    {
        if (stopOnBillingFailure && error.IsProviderBillingFailure)
        {
            delay = default;
            return false;
        }

        var timeoutsBefore = timeouts;
        if (error.Kind == LlmErrorKind.Timeout)
        {
            timeouts++;
        }

        if (RetryPolicy.ShouldRetry(error, attempt, retry, next?.Any, timeoutsBefore, out delay, next?.Ready))
        {
            return true;
        }

        if (error.Kind == LlmErrorKind.Timeout && attempt < retry.MaxRetries && next?.Any() == true)
        {
            LogTimeoutToFailover(logger, error.Provider, error.ProviderModel ?? error.ModelAlias, attempt + 1);
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{Provider}/{Model} returned {Kind}; retry {Attempt} in {DelayMs} ms")]
    private static partial void LogRetry(ILogger logger, string? provider, string? model, LlmErrorKind kind, int attempt, long delayMs);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "{Provider}/{Model}: timeout exceeded (attempt {Attempt}); not retrying, the task has a fallback model")]
    private static partial void LogTimeoutToFailover(ILogger logger, string? provider, string? model, int attempt);
}

/// <summary>Decides whether to retry and how long to wait.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class RetryPolicy
{
    public static bool ShouldRetry(LlmException error, int attempt, RetryOptions options, out TimeSpan delay) =>
        ShouldRetry(error, attempt, options, hasAlternative: null, timeoutsBefore: 0, out delay);

    /// <param name="error">Error from the provider.</param>
    /// <param name="attempt">Zero-based number of the failed attempt (shared by all error kinds; limited by <see cref="RetryOptions.MaxRetries"/>).</param>
    /// <param name="options">Retry settings.</param>
    /// <param name="hasAlternative">
    /// Whether failover has another model for this call; asked only on a timeout. Null = it has none.
    /// </param>
    /// <param name="timeoutsBefore">How many timeouts this call had before this error (429/5xx do not count).</param>
    /// <param name="delay">Time to wait before the retry.</param>
    /// <param name="readyAlternative">
    /// Whether a healthy model is waiting that should also get 429, 5xx and broken connections; asked only about them. Null: the full number
    /// of retries. That is how speech, images and video work, where another model means another voice or style.
    /// </param>
    internal static bool ShouldRetry(
        LlmException error, int attempt, RetryOptions options, Func<bool>? hasAlternative, int timeoutsBefore, out TimeSpan delay,
        Func<bool>? readyAlternative = null)
    {
        delay = TimeSpan.Zero;
        if (!error.IsTransient || attempt >= options.MaxRetries || TimeoutGoesToFailover(error, options, hasAlternative, timeoutsBefore)
            || GoesToFailover(error, options, readyAlternative, attempt - timeoutsBefore))
        {
            return false;
        }

        if (attempt >= 1 && string.Equals(error.ProviderCode, LlmException.SchemaEnforcementFailedCode, StringComparison.Ordinal))
        {
            // The output does not match the schema: one retry, because every attempt is charged and a second failure usually points to the schema.
            return false;
        }

        if (error.RetryAfter is { } retryAfter)
        {
            // The provider asks to wait longer than we want, or longer than a timer can; it is better to hand over to failover than to hang.
            if (retryAfter > TimeSpan.FromSeconds(options.MaxRetryAfterSeconds) || retryAfter > TimerLimits.Max)
            {
                return false;
            }

            delay = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter;   // ProviderHttp clamps the headers, but a provider can set the value itself
            return true;
        }

        var baseMs = options.BaseDelayMs * Math.Pow(2, attempt);
        var jitter = Random.Shared.NextDouble() * 0.3 * baseMs;
        delay = TimeSpan.FromMilliseconds(Math.Min(baseMs + jitter, options.MaxDelayMs));
        return true;
    }

    /// <summary>
    /// A timeout when failover still has another model and the retries after a timeout have already reached
    /// <see cref="RetryOptions.TimeoutRetriesWithFallback"/>: the call is handed over to failover (the total is still at most
    /// <see cref="RetryOptions.MaxRetries"/>). Separate from 429, 5xx and broken connections, because a silent provider costs the full
    /// timeout on every attempt.
    /// </summary>
    private static bool TimeoutGoesToFailover(LlmException error, RetryOptions options, Func<bool>? hasAlternative, int timeoutsBefore) =>
        error.Kind == LlmErrorKind.Timeout && error.ChatRecovery == ChatRecoveryMode.Default
        && timeoutsBefore >= Math.Max(options.TimeoutRetriesWithFallback, 0)
        && hasAlternative is not null && hasAlternative();

    /// <summary>
    /// 429, 5xx or a broken connection while a healthy fallback is waiting: the retries are used up, or the provider asks to wait longer than
    /// <see cref="RetryOptions.MaxRetryAfterSecondsWithFallback"/>.
    /// </summary>
    private static bool GoesToFailover(LlmException error, RetryOptions options, Func<bool>? readyAlternative, int errorsBefore) =>
        error.Kind != LlmErrorKind.Timeout && error.ChatRecovery == ChatRecoveryMode.Default   // SameRouteOnly will not reach the fallback
        && (errorsBefore >= options.RetriesWithFallback || error.RetryAfter > TimeSpan.FromSeconds(options.MaxRetryAfterSecondsWithFallback))
        && readyAlternative is not null && readyAlternative();
}

using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Ziarno.Pipeline;

/// <summary>
/// Timeout of a single call from <see cref="ZiarnoKeys.TimeoutSeconds"/>, placed just above the provider's client and below the round
/// timeout and retries, i.e. where the task's <see cref="TaskOptions.TimeoutSeconds"/> applies (the provider client's timeout).
/// Without the key: the provider's client with the task's timeouts, unchanged. With the key in a non-streaming call: a client of the same
/// provider with the whole-call timeout raised to one day (<paramref name="longClient"/>, one per provider and headers timeout), while
/// this layer enforces the actual timeout from the key; exceeding it is a <see cref="LlmException"/> with <see cref="LlmErrorKind.Timeout"/>,
/// as with the task timeout. This lets the key work both ways (shorter and longer than the task timeout) without a separate provider
/// client for each value. When streaming, the key is only removed (the task timeout does not apply to a stream).
/// </summary>
internal sealed class CallTimeoutChatClient(IChatClient innerClient, Func<IChatClient> longClient, ModelRoute model, string task)
    : DelegatingChatClient(innerClient)
{
    /// <summary>Whole-call timeout of the provider's client below this layer when the key sets the timeout (one day; fits in <c>CancelAfter</c>).</summary>
    internal const int LongClientTimeoutSeconds = 86_400;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (!TryTake(ref options, out var seconds))
        {
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }

        if (seconds is not { } limit)
        {
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);   // invalid value
        }

        var timeout = TimeSpan.FromSeconds(limit);
        using var expired = new CancellationTokenSource(timeout);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expired.Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(expired.Token, AttemptDeadline.Current);
        AttemptDeadline.Set(deadline.Token);
        try
        {
            return await longClient().GetResponseAsync(messages, options, call.Token).ConfigureAwait(false);
        }
        // Only an interruption by this timeout: a cancellation, or a provider error caused by the cancellation (no HTTP status). A real 503/529
        // response that coincided with the end of the timeout stays as it is, with its status, Retry-After and details.
        catch (Exception ex) when (call.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                                   && ex is OperationCanceledException or LlmException { Kind: LlmErrorKind.Unavailable or LlmErrorKind.Timeout, StatusCode: null })
        {
            throw BilledUsage.Move(ex, new LlmException(
                LlmErrorKind.Timeout,
                string.Create(CultureInfo.InvariantCulture,
                    $"{model.Provider}: no response within {timeout.TotalSeconds:0.#} s ({model.ModelId}; call timeout {ZiarnoKeys.TimeoutSeconds}, task {task})."),
                model.Provider,
                model.ModelId,
                innerException: ex));
        }
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        TryTake(ref options, out _);
        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    /// <summary>
    /// Removes the key from the options (a copy; the caller's object stays unchanged, and retries and the fallback model still see it).
    /// Returns whether the key was present; <paramref name="seconds"/> is the timeout when the value is a positive number (above one day:
    /// one day), otherwise null.
    /// </summary>
    internal static bool TryTake(ref ChatOptions? options, out double? seconds)
    {
        seconds = null;
        if (options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.TimeoutSeconds, out var value) != true)
        {
            return false;
        }

        var copy = options!.Clone();
        copy.AdditionalProperties!.Remove(ZiarnoKeys.TimeoutSeconds);
        if (copy.AdditionalProperties.Count == 0)
        {
            copy.AdditionalProperties = null;
        }

        options = copy;
        double? parsed = value switch
        {
            int i => i,
            long l => l,
            double d => d,
            float f => f,
            decimal m => (double)m,
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetDouble(out var d) => d,
            _ => null,
        };
        if (parsed is { } number && double.IsFinite(number) && number > 0)
        {
            seconds = Math.Min(number, LongClientTimeoutSeconds);
        }

        return true;
    }
}

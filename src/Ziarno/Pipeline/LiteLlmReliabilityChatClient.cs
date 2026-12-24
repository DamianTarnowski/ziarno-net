using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Pipeline;

/// <summary>Ends an ambiguous attempt without retries and passes a stream to the consumer only after it has been verified.</summary>
internal sealed class LiteLlmReliabilityChatClient(IChatClient innerClient, int defaultSeconds, int? roundLimit, bool nativeStream)
    : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        CallTimeoutChatClient.TryTake(ref options, out var requested);
        var seconds = Math.Min(requested ?? defaultSeconds, roundLimit ?? CallTimeoutChatClient.LongClientTimeoutSeconds);
        using var attempt = new LiteLlmReliabilityAttempt(seconds, cancellationToken);
        using var scope = attempt.Enter();
        try { return await base.GetResponseAsync(messages, options, attempt.Token).ConfigureAwait(false); }
        catch (LlmException e) when (attempt.PossiblyDispatched)
        {
            if (attempt.CanHaveReachedProvider(e)) throw UnknownOutcome(e);
            if (e.ChatRecovery != ChatRecoveryMode.Stop) throw e.WithoutRecovery();
            throw;
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw Timeout(attempt, e);
        }
        catch (OperationCanceledException) when (attempt.PossiblyDispatched)
        {
            ModelTransportObservation.MarkLiteLlmOutcomeUnknown();
            throw;
        }
        catch (Exception e) when (attempt.PossiblyDispatched && e is IOException or HttpRequestException or JsonException)
        {
            throw UnknownOutcome(new LlmException(LlmErrorKind.Unavailable, "Receiving the LiteLLM response was interrupted.", innerException: e));
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (!nativeStream)
            throw new LlmException(LlmErrorKind.InvalidRequest,
                "This LiteLLM route requires a non-streaming response. The end of the provider's stream cannot be confirmed on it.")
            { ChatRecovery = ChatRecoveryMode.Stop };

        CallTimeoutChatClient.TryTake(ref options, out _);
        using var attempt = new LiteLlmReliabilityAttempt(Math.Min(defaultSeconds, CallTimeoutChatClient.LongClientTimeoutSeconds), cancellationToken);
        List<ChatResponseUpdate> buffered = [];
        using (attempt.Enter())
        {
            try
            {
                UsageDetails? usage = null;
                var finished = false;
                var chars = 0L;
                await foreach (var update in base.GetStreamingResponseAsync(messages, options, attempt.Token).ConfigureAwait(false))
                {
                    if (update.FinishReason == ChatFinishReason.ContentFilter)
                        throw Refused(LlmErrorKind.ContentFiltered, "The gateway blocked the stream content.", update);
                    if (update.FinishReason == ChatFinishReason.Length)
                        throw Refused(LlmErrorKind.OutputTruncated, "The model ended the stream after reaching the output limit.", update);
                    if (update.Contents.OfType<ErrorContent>().Any() || finished && (update.Contents.Count > 0 || update.FinishReason is not null))
                        throw new LlmException(LlmErrorKind.Unavailable, "Invalid order of the LiteLLM stream ending.");
                    if (update.FinishReason is { } finish)
                    {
                        if ((finish != ChatFinishReason.Stop && finish != ChatFinishReason.ToolCalls)
                            || !update.Contents.OfType<UsageContent>().Any(part =>
                                part.Details.InputTokenCount is > 0 && part.Details.OutputTokenCount is >= 0))
                            throw new LlmException(LlmErrorKind.Unavailable, "The gateway ended the stream without full confirmation of its end and usage.");
                        finished = true;
                        usage = update.Contents.OfType<UsageContent>().Last().Details;
                    }
                    chars += BufferedSize(update.Contents);
                    if (buffered.Count == 65_536 || chars > 32L * 1024 * 1024)
                        throw new LlmException(LlmErrorKind.Unavailable, "The stream exceeded the size of a confirmed LiteLLM response.");
                    buffered.Add(update);
                }
                if (!finished)
                    throw new LlmException(LlmErrorKind.Unavailable, "The gateway ended the stream without full confirmation of its end and usage.");
                // The answer is complete here, also when the caller stops before its last update.
                ModelTransportObservation.MarkAnswered();
                ProviderUsageProgress.StoppedAfter(usage);
            }
            catch (LlmException e) when (attempt.PossiblyDispatched)
            {
                if (attempt.CanHaveReachedProvider(e)) throw UnknownOutcome(e);
                if (e.ChatRecovery != ChatRecoveryMode.Stop) throw e.WithoutRecovery();
                throw;
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested) { throw Timeout(attempt, e); }
            catch (OperationCanceledException) when (attempt.PossiblyDispatched)
            {
                ModelTransportObservation.MarkLiteLlmOutcomeUnknown();
                throw;
            }
            catch (Exception e) when (attempt.PossiblyDispatched && e is IOException or HttpRequestException or JsonException)
            {
                throw UnknownOutcome(new LlmException(LlmErrorKind.Unavailable, "Receiving the LiteLLM stream was interrupted.", innerException: e));
            }
        }

        foreach (var update in buffered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return update;
        }
    }

    /// <summary>
    /// A refusal with the usage of the response: the gateway finished and charged it, so the cost goes with the error. A provider that reported
    /// the request for settlement itself has already counted it.
    /// </summary>
    private static LlmException Refused(LlmErrorKind kind, string message, ChatResponseUpdate update)
    {
        var error = new LlmException(kind, message) { ChatRecovery = ChatRecoveryMode.Stop };
        return ProviderUsageProgress.AttemptCounted ? error : BilledUsage.Attach(error, UsageOf(update));
    }

    private static UsageDetails? UsageOf(ChatResponseUpdate update) => update.Contents.OfType<UsageContent>().LastOrDefault()?.Details;

    private static long BufferedSize(IEnumerable<AIContent> contents) => contents.Sum(content => content switch
    {
        TextContent text => (long)(text.Text?.Length ?? 0),
        TextReasoningContent reasoning => (long)(reasoning.Text?.Length ?? 0) + (reasoning.ProtectedData?.Length ?? 0),
        DataContent data => data.Data.Length,
        FunctionCallContent call => ZiarnoJson.SerializeArguments(call.Arguments).Length,
        _ => 0L,
    });

    private static LlmException Timeout(LiteLlmReliabilityAttempt attempt, OperationCanceledException error)
    {
        var timeout = new LlmException(LlmErrorKind.Timeout, "The timeout of a single LiteLLM attempt was exceeded.", innerException: error);
        return attempt.PossiblyDispatched ? UnknownOutcome(timeout) : timeout;
    }

    private static LlmException UnknownOutcome(LlmException error)
    {
        ModelTransportObservation.MarkLiteLlmOutcomeUnknown();
        return error.WithoutRecovery("The outcome of the call through LiteLLM remains unknown.");
    }
}

internal sealed class LiteLlmReliabilityAttempt : IDisposable
{
    private static readonly AsyncLocal<LiteLlmReliabilityAttempt?> CurrentValue = new();
    private readonly CancellationTokenSource _deadline;
    private readonly double _seconds;
    private readonly long _began = Stopwatch.GetTimestamp();
    private int _dispatched;

    internal LiteLlmReliabilityAttempt(double seconds, CancellationToken caller)
    {
        _seconds = seconds;
        _deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
    }

    internal static LiteLlmReliabilityAttempt? Current => CurrentValue.Value;
    internal CancellationToken Token => _deadline.Token;
    internal double GatewaySeconds => Math.Max(.001, _seconds - Stopwatch.GetElapsedTime(_began).TotalSeconds - Math.Min(.15, _seconds / 10));
    internal bool PossiblyDispatched => Volatile.Read(ref _dispatched) != 0;
    internal void Dispatched() => Interlocked.Exchange(ref _dispatched, 1);
    internal bool CanHaveReachedProvider(LlmException error) => PossiblyDispatched
        && (error.IsTransient || error.Kind is LlmErrorKind.Timeout or LlmErrorKind.Unavailable or LlmErrorKind.ServerError or LlmErrorKind.Unknown);

    public void Dispose() => _deadline.Dispose();

    internal IDisposable Enter()
    {
        var restore = new Restore(CurrentValue.Value);
        CurrentValue.Value = this;
        return restore;
    }

    private sealed class Restore(LiteLlmReliabilityAttempt? previous) : IDisposable
    {
        public void Dispose() => CurrentValue.Value = previous;
    }
}

using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Tokens;

/// <summary>
/// Token counter of a model. Options are merged with the model and the task as in chat and batches (<see cref="ModelDefaultsChatClient.Apply"/>:
/// task instructions before instructions from code, model), so the estimate and the provider count concern the same request that would go to
/// the model. Counting by the provider: one request, no retries, with a timeout; an error gives an estimate with the reason (calibrated when
/// the model already has enough samples, <see cref="TokenCountMethod.Calibrated"/>). The provider count
/// calibrates the model estimate (ratios, not the tokenizer) but creates no usage record (counting is free).
/// </summary>
internal sealed partial class ZiarnoTokenCounter(
    ModelRoute model,
    TokenEstimator estimator,
    Func<ITokenCountProvider>? provider,
    string? unavailableReason,
    TimeSpan timeout,
    ILogger logger) : IZiarnoTokenCounter
{
    public string ModelAlias => model.ModelAlias;

    public TokenCountMethod EstimateMethod => estimator.Method;

    public bool CanCountExactly => provider is not null;

    public TokenCount Estimate(string? text) => new(estimator.EstimateText(text), estimator.Method, model.ModelAlias);

    public TokenCount Estimate(IEnumerable<ChatMessage> messages, ChatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return new(estimator.EstimateRequest(messages, ModelDefaultsChatClient.Apply(options, model)), estimator.Method, model.ModelAlias);
    }

    public async Task<TokenCount> CountAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var merged = ModelDefaultsChatClient.Apply(options, model);
        if (provider is null)
        {
            return Fallback(list, merged, unavailableReason ?? "the provider has no token counting endpoint");
        }

        using var activity = ZiarnoTelemetry.StartCall("count_tokens", model.Provider, model.ModelId);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            var (tokens, estimated) = await provider().CountInputTokensAsync(list, merged, timeoutSource.Token).ConfigureAwait(false);
            activity?.SetTag("gen_ai.usage.input_tokens", tokens);
            if (estimated != 0)
            {
                // Not a calibration sample: the estimate must not learn from itself.
                return new(tokens, TokenCountMethod.ProviderWithEstimate, model.ModelAlias);
            }

            estimator.Observe(list, merged, tokens);
            return new(tokens, TokenCountMethod.Provider, model.ModelAlias);
        }
        catch (LlmException ex)
        {
            activity.RecordError(ex);
            LogCountFailed(logger, model.ModelAlias, ex.Kind, ex.Message);
            return Fallback(list, merged, $"counting at the provider failed ({ex.Kind})");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Timeout");
            LogCountFailed(logger, model.ModelAlias, LlmErrorKind.Timeout, $"no response within {timeout.TotalSeconds:0} s");
            return Fallback(list, merged, "counting at the provider timed out");
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // CountAsync promises that a counting error yields an estimate, not an exception (e.g. an error reading credentials, an unexpected provider exception).
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            LogCountFailed(logger, model.ModelAlias, LlmErrorKind.Unknown, ex.GetType().Name);
            return Fallback(list, merged, $"counting at the provider failed ({ex.GetType().Name})");
        }
    }

    // Estimate instead of a provider count: the best one available, with the model calibration when it already has enough samples.
    private TokenCount Fallback(IReadOnlyList<ChatMessage> messages, ChatOptions options, string reason)
    {
        var (tokens, method) = estimator.EstimateBest(messages, options);
        return new(tokens, method, model.ModelAlias) { FallbackReason = reason };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Token counter {Model}: {Kind}; using an estimate instead of the provider count ({Detail})")]
    private static partial void LogCountFailed(ILogger logger, string model, LlmErrorKind kind, string detail);
}

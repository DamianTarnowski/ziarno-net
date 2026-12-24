using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Batch;

namespace Ziarno.Providers;

/// <summary>
/// The provider's Batch API: submitting a batch, status, results, cancellation. Ziarno passes requests with options already merged with the
/// task and the model (the same <see cref="ChatOptions"/> as in chat, with <see cref="ChatOptions.ModelId"/>), so the provider builds the
/// body exactly as in a regular call. HTTP errors are a <see cref="LlmException"/>; an error of a single request is a
/// <see cref="BatchItemOutcome.Failed"/> result with an exception, not an exception of the whole operation.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public interface IBatchProvider
{
    /// <summary>Maximum number of requests in one batch (OpenAI 50,000, Anthropic 100,000).</summary>
    int MaxRequests { get; }

    Task<ProviderBatch> SubmitAsync(string modelId, IReadOnlyList<ProviderBatchRequest> requests, string task, CancellationToken cancellationToken);

    Task<ProviderBatch> GetAsync(string batchId, string modelId, CancellationToken cancellationToken);

    Task<ProviderBatch> CancelAsync(string batchId, string modelId, CancellationToken cancellationToken);

    /// <summary>Results of a finished batch (<paramref name="batch"/> from <see cref="GetAsync"/>, with the provider's state).</summary>
    Task<IReadOnlyList<ProviderBatchResult>> GetResultsAsync(ProviderBatch batch, string modelId, CancellationToken cancellationToken);
}

/// <summary>A batch request with options merged with the task and the model.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record ProviderBatchRequest(string CustomId, IReadOnlyList<ChatMessage> Messages, ChatOptions Options);

/// <summary>A batch at the provider; <see cref="State"/> holds the data the provider needs to fetch the results (files, results address).</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record ProviderBatch(string Id, BatchStatus Status, BatchCounts Counts)
{
    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public string? Error { get; init; }

    public object? State { get; init; }
}

/// <summary>Result of a batch request at the provider (a response from the provider's parser or an error).</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record ProviderBatchResult(string CustomId, BatchItemOutcome Outcome, ChatResponse? Response, LlmException? Error)
{
    /// <summary>
    /// Chargeability based on the provider's response, independent of <see cref="Outcome"/>. A parser exception after execution remains
    /// potentially chargeable. The default Unknown keeps the state undetermined for older and custom providers.
    /// </summary>
    public BatchChargeability Chargeability { get; init; }
}

/// <summary>Passes the raw <c>usage</c> counters of a batch response to pricing in the core, without exposing content.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class ProviderBatchUsage
{
    public static void MarkRawMetrics(ChatResponse response, JsonElement body, bool anthropic) =>
        BatchUsageAccounting.MarkInvalidMetrics(response, body, anthropic);
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>Embeddings through <c>POST /embeddings</c>, in batches (<see cref="EmbeddingRoute.BatchSize"/>), with optional dimension truncation.</summary>
internal sealed class OpenAIEmbeddingGenerator(OpenAISettings settings, EmbeddingRoute route, IHttpClientFactory httpClientFactory)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly EmbeddingGeneratorMetadata _metadata = new(settings.TelemetryName, settings.BaseUri, route.ModelId, route.Dimensions);

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var inputs = values.ToArray();
        var model = options?.ModelId ?? route.ModelId;
        var dimensions = options?.Dimensions ?? route.Dimensions;
        if (settings.FixedEmbeddingDimensions && (route.Dimensions is not > 0 || dimensions != route.Dimensions))
        {
            throw new LlmException(LlmErrorKind.InvalidRequest, $"Model {model} requires dimensions that match the positive dimension of the embedding route.",
                settings.ProviderName, model);
        }
        var result = new GeneratedEmbeddings<Embedding<float>>(inputs.Length);
        long? inputTokens = 0;
        long? totalTokens = 0;
        long providerInputTokens = 0;
        var reported = false;   // at least one answer said how many input tokens it used, possibly zero
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;

        var batchOptions = new EmbeddingBatchOptions
        {
            MaxItemsPerBatch = Math.Max(1, route.BatchSize),
            MaxTokensPerBatch = route.MaxTokensPerBatch,
            MaxTokensPerItem = route.MaxTokensPerItem,
            ProviderType = route.ProviderType,
        };
        IReadOnlyList<string[]> batches;
        try
        {
            batches = EmbeddingBatchPlanner.Plan(inputs, batchOptions);
        }
        catch (InvalidOperationException ex)
        {
            throw new LlmException(LlmErrorKind.ContextTooLong, ex.Message, settings.ProviderName, model, innerException: ex);
        }

        try
        {
            foreach (var batch in batches)
            {
                var body = new JsonObject
                {
                    ["model"] = model,
                    ["input"] = new JsonArray([.. batch.Select(text => JsonValue.Create(text))]),
                    ["encoding_format"] = "float",
                };
                if (!settings.FixedEmbeddingDimensions && dimensions is { } size)
                {
                    body["dimensions"] = size;
                }

                using var request = await settings.CreateRequestAsync("embeddings", body.ToJsonString(), stream: false, cancellationToken).ConfigureAwait(false);
                using var response = await ProviderHttp.SendAsync(
                    http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
                var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, payload, settings.ProviderName, model);
                }

                // A corrupted response (truncated, gateway HTML, fields of another type) → LlmException ServerError instead of a parser exception.
                long? reportedInput = null, reportedTotal = null;
                var vectors = ProviderHttp.ParseJson(payload, settings.ProviderName, model, root =>
                {
                    // Before the vectors are checked: the provider charges for an answer that is rejected below too.
                    var usage = root.TryGetProperty("usage", out var reportedUsage) ? reportedUsage : default;
                    reportedInput = NonNegative(ResponsesParser.Long(usage, "prompt_tokens"));
                    reportedTotal = NonNegative(ResponsesParser.Long(usage, "total_tokens"));
                    if (reportedInput is { } known)
                    {
                        reported = true;
                        inputTokens = Sum(inputTokens, known);
                        providerInputTokens = known > long.MaxValue - providerInputTokens ? long.MaxValue : providerInputTokens + known;
                    }

                    if (reportedTotal is { } total) totalTokens = Sum(totalTokens, total);
                    if (ResponsesParser.Error(root, settings.ProviderName, model, binding: null) is { } error)
                    {
                        throw error;
                    }

                    var data = root.GetProperty("data");
                    var indices = data.EnumerateArray().Select(i => ResponsesParser.Long(i, "index")).ToArray();
                    // A response without any indices keeps the input order. When the API does return indices, a full bijection is required.
                    var orderedIndices = indices.Order().SequenceEqual(Enumerable.Range(0, batch.Length).Select(i => (long?)i));
                    if (data.GetArrayLength() != batch.Length
                        || ((settings.FixedEmbeddingDimensions || indices.Any(i => i.HasValue)) && !orderedIndices))
                    {
                        throw new LlmException(LlmErrorKind.ServerError, "The embeddings endpoint returned batch indices that do not match the input.", settings.ProviderName, model);
                    }
                    var parsed = data.EnumerateArray()
                        .OrderBy(item => item.TryGetProperty("index", out var index) ? index.GetInt32() : 0)
                        .Select(item => new Embedding<float>(item.GetProperty("embedding").EnumerateArray().Select(value => value.GetSingle()).ToArray())
                        {
                            ModelId = ResponsesParser.String(root, "model") ?? model,
                            CreatedAt = DateTimeOffset.UtcNow,
                        })
                        .ToList();
                    var expected = dimensions ?? (result.Count > 0 ? result[0].Vector.Length : parsed[0].Vector.Length);
                    if (parsed.Any(v => v.Vector.Length != expected || v.Vector.IsEmpty || ContainsNonFinite(v.Vector.Span)))
                    {
                        throw new LlmException(LlmErrorKind.ServerError, "The embeddings endpoint returned an invalid vector.", settings.ProviderName, model);
                    }
                    return parsed;
                });
                result.AddRange(vectors);

                // An incomplete batch poisons the aggregate: a sum of partial tokens must not pass for the full MEAI usage.
                if (reportedInput is null) inputTokens = null;
                if (reportedTotal is null) totalTokens = null;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var done = new Embedding<float>?[inputs.Length];
            for (var i = 0; i < result.Count; i++)
            {
                done[i] = result[i];
            }

            PartialEmbeddings.Attach(ex, done, reported || inputTokens is null ? Usage() : null);
            throw;
        }

        result.Usage = Usage();
        return result;

        UsageDetails Usage()
        {
            var usage = new UsageDetails { InputTokenCount = inputTokens, TotalTokenCount = totalTokens };
            if (inputTokens is null && reported)
                usage.AdditionalCounts = new() { [ZiarnoKeys.EmbeddingProviderInputTokens] = providerInputTokens };
            return usage;
        }
    }

    private static bool ContainsNonFinite(ReadOnlySpan<float> values)
    {
        foreach (var value in values)
        {
            if (!float.IsFinite(value)) return true;
        }
        return false;
    }

    private static long? NonNegative(long? value) => value is >= 0 ? value : null;

    private static long? Sum(long? total, long? value)
    {
        if (total is null || value is null) return null;
        try { return checked(total.Value + value.Value); }
        // An invalid usage sum does not invalidate correct vectors and must not force a zero settlement after an exception.
        catch (OverflowException) { return null; }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata
        : serviceType == typeof(ModelTransportSupport) ? ModelTransportSupport.Complete
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }
}

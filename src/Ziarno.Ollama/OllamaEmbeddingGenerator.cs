using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Ollama;

/// <summary>
/// Embeddings through <c>POST /api/embed</c> (e.g. <c>bge-m3</c>, <c>nomic-embed-text</c>). When a batch gets a "Compute error"
/// (no memory for the compute buffer — observed in November 2026 on a machine with gemma4:26b pinned in memory: a single text passed,
/// a batch of three did not), the texts of that batch are sent one at a time.
/// </summary>
internal sealed class OllamaEmbeddingGenerator(OllamaSettings settings, EmbeddingRoute route, IHttpClientFactory httpClientFactory)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly EmbeddingGeneratorMetadata _metadata = new("ollama", settings.BaseUri, route.ModelId, route.Dimensions);

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var inputs = values as IList<string> ?? [.. values];
        var model = options?.ModelId ?? route.ModelId;
        var dimensions = options?.Dimensions ?? route.Dimensions;
        var result = new GeneratedEmbeddings<Embedding<float>>(inputs.Count);
        long tokens = 0;
        var reported = false;  // at least one answer gave its count, possibly zero
        var missing = false;   // batch without prompt_eval_count: the sum is not the complete usage reported by the provider
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;

        var inputList = inputs as IReadOnlyList<string> ?? [.. inputs];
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
            batches = EmbeddingBatchPlanner.Plan(inputList, batchOptions);
        }
        catch (InvalidOperationException ex)
        {
            throw new LlmException(LlmErrorKind.ContextTooLong, ex.Message, settings.ProviderName, model, innerException: ex);
        }

        try
        {
            foreach (var batch in batches)
            {
                try
                {
                    missing |= !await EmbedAsync(http, batch, model, dimensions, result, Count, cancellationToken).ConfigureAwait(false);
                }
                catch (LlmException ex) when (batch.Length > 1 && ex.Message.Contains("Compute error", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var text in batch)
                    {
                        missing |= !await EmbedAsync(http, [text], model, dimensions, result, Count, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var done = new Embedding<float>?[inputs.Count];
            for (var i = 0; i < result.Count; i++)
            {
                done[i] = result[i];
            }

            PartialEmbeddings.Attach(ex, done, reported || missing ? Usage() : null);
            throw;
        }

        result.Usage = Usage();
        return result;

        void Count(long? used)
        {
            if (used is not { } known) return;
            reported = true;
            tokens = known > long.MaxValue - tokens ? long.MaxValue : tokens + known;
        }

        // A complete count from the provider goes into InputTokenCount (record with TokenSource = Provider); without it null, and the known part
        // is the lower bound of the estimate (TokenSource = Estimate), as for OpenAI and Vertex.
        UsageDetails Usage()
        {
            var usage = new UsageDetails { InputTokenCount = missing ? null : tokens };
            if (missing && reported)
            {
                usage.AdditionalCounts = new() { [ZiarnoKeys.EmbeddingProviderInputTokens] = tokens };
            }

            return usage;
        }
    }

    /// <summary>
    /// Sends a batch through <c>/api/embed</c>. <paramref name="count"/> gets <c>prompt_eval_count</c> (null when missing) before the vectors are checked, so an
    /// answer rejected here is counted too; false when the response lacks the number.
    /// </summary>
    private async Task<bool> EmbedAsync(
        HttpClient http,
        string[] batch,
        string model,
        int? dimensions,
        GeneratedEmbeddings<Embedding<float>> result,
        Action<long?> count,
        CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["input"] = new JsonArray([.. batch.Select(text => JsonValue.Create(text))]),
            ["truncate"] = true,
        };
        if (dimensions is { } size)
        {
            body["dimensions"] = size;
        }

        if (settings.KeepAlive is { Length: > 0 } keepAlive)
        {
            body["keep_alive"] = keepAlive;
        }

        using var request = settings.CreateRequest("api/embed", body.ToJsonString());
        using var response = await ProviderHttp.SendAsync(
            http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string errorBody;
            try
            {
                errorBody = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (LlmException)
            {
                errorBody = "";
            }

            throw OllamaErrors.FromHttp((int)response.StatusCode, response.Headers, errorBody, settings.ProviderName, model);
        }

        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);

        // A corrupted response or a mismatched number of vectors → LlmException ServerError; vectors are added only as a complete set.
        var (vectors, counted) = ProviderHttp.ParseJson(payload, settings.ProviderName, model, root =>
        {
            var used = OllamaChatClient.Long(root, "prompt_eval_count") is >= 0 and var reported ? reported : (long?)null;
            count(used);
            var parsed = new List<Embedding<float>>();
            foreach (var vector in root.GetProperty("embeddings").EnumerateArray())
            {
                var values = vector.EnumerateArray().Select(v =>
                {
                    var f = v.GetSingle();
                    if (!float.IsFinite(f))
                    {
                        throw new InvalidOperationException("the embedding vector contains a non-finite value");
                    }

                    return f;
                }).ToArray();
                var expected = dimensions ?? (result.Count > 0 ? result[0].Vector.Length : parsed.Count > 0 ? parsed[0].Vector.Length : values.Length);
                if (values.Length == 0 || values.Length != expected)
                {
                    throw new InvalidOperationException($"the embedding vector has {values.Length} dimensions instead of {expected}");
                }

                parsed.Add(new Embedding<float>(values)
                {
                    ModelId = OllamaChatClient.Str(root, "model") ?? model,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            }

            if (parsed.Count != batch.Length)
            {
                throw new InvalidOperationException($"Ollama returned {parsed.Count} vectors for a batch of {batch.Length} texts");
            }

            // Ollama omits a prompt_eval_count equal to zero (omitempty); when all texts are empty, that means zero.
            return (Vectors: parsed, Counted: used is not null || batch.All(string.IsNullOrWhiteSpace));
        });
        foreach (var embedding in vectors)
        {
            result.Add(embedding);
        }

        return counted;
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

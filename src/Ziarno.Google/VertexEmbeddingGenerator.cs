using System.Globalization;
using System.Numerics.Tensors;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Vertex AI embeddings. <c>gemini-embedding-2</c> (and newer) through <c>:embedContent</c> — one text per request, sent
/// in parallel; older models (<c>gemini-embedding-001</c>, <c>text-embedding-*</c>) through <c>:predict</c> in batches. As of
/// November 2026 <c>gemini-embedding-2</c> works only in the <c>global</c> location and only through <c>:embedContent</c>.
/// Truncated vectors (Matryoshka) are normalized to length 1.
/// <para>Gemini API with a key: <c>models/{model}:batchEmbedContents</c> with up to <see cref="GeminiApiBatchLimit"/> texts (API limit),
/// batches in parallel; text type and dimensions as in Vertex, usage from <c>usageMetadata.promptTokenCount</c> of the batch. Verified in
/// November 2026 with gemini-embedding-2 (the newest embedding model available with a key; the <c>GET v1beta/models</c> list also shows
/// gemini-embedding-001 and -2-preview).</para>
/// </summary>
internal sealed class VertexEmbeddingGenerator(
    VertexSettings settings,
    EmbeddingRoute route,
    GoogleAccessTokens tokens,
    IHttpClientFactory httpClientFactory) : IEmbeddingGenerator<string, Embedding<float>>
{
    private const int Parallelism = 8;

    /// <summary>Maximum number of texts in one Gemini API <c>batchEmbedContents</c> call.</summary>
    internal const int GeminiApiBatchLimit = 100;

    private readonly EmbeddingGeneratorMetadata _metadata = new(settings.SystemName, settings.ApiBase ?? new Uri($"https://{settings.Host}/"), route.ModelId, route.Dimensions);

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var inputs = values as IList<string> ?? [.. values];
        var model = options?.ModelId ?? route.ModelId;
        var dimensions = options?.Dimensions ?? route.Dimensions;
        var task = TaskType(options);
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;

        var vectors = new float[]?[inputs.Count];
        long tokensUsed = 0;
        var missing = 0;   // responses without a token count: the sum is then not the complete usage reported by the provider

        // Called before the vectors are checked: the provider charges for a rejected answer too.
        var reported = false;   // at least one answer said how many tokens it used, possibly zero
        void Count(long? known)
        {
            if (known is { } tokens)
            {
                Interlocked.Add(ref tokensUsed, tokens);
                Volatile.Write(ref reported, true);
            }
        }

        // The known part stays a lower bound also in a batch where not every text had a count.
        void Accepted(bool countComplete)
        {
            if (!countComplete)
            {
                Interlocked.Increment(ref missing);
            }
        }

        var inputList = inputs as IReadOnlyList<string> ?? [.. inputs];
        try
        {
            if (settings.IsGeminiApi)
            {
                var indexed = inputList.Select((text, index) => (text, index)).ToArray();
                IReadOnlyList<(string text, int index)[]> batches;
                try
                {
                    batches = EmbeddingBatchPlanner.Plan(
                        indexed,
                        static item => item.text,
                        new EmbeddingBatchOptions
                        {
                            MaxItemsPerBatch = Math.Max(1, Math.Min(route.BatchSize, GeminiApiBatchLimit)),
                            MaxTokensPerBatch = route.MaxTokensPerBatch,
                            MaxTokensPerItem = route.MaxTokensPerItem,
                            ProviderType = route.ProviderType,
                        });
                }
                catch (InvalidOperationException ex)
                {
                    throw new LlmException(LlmErrorKind.ContextTooLong, ex.Message, settings.ProviderName, model, innerException: ex);
                }

                await Parallel.ForEachAsync(
                    batches,
                    new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
                    async (batch, ct) =>
                    {
                        var (batchVectors, counted) = await BatchEmbedAsync(http, model, [.. batch.Select(b => b.text)], task, dimensions, Count, ct)
                            .ConfigureAwait(false);
                        for (var i = 0; i < batch.Length; i++)
                        {
                            vectors[batch[i].index] = batchVectors[i];
                        }

                        Accepted(counted);
                    }).ConfigureAwait(false);
            }
            else if (UsesPredict(model))
            {
                var single = model.Equals("gemini-embedding-001", StringComparison.OrdinalIgnoreCase);   // this model takes one text per request
                IReadOnlyList<string[]> batches;
                try
                {
                    batches = EmbeddingBatchPlanner.Plan(
                        inputList,
                        new EmbeddingBatchOptions
                        {
                            MaxItemsPerBatch = single ? 1 : Math.Max(1, Math.Min(route.BatchSize, 250)),
                            MaxTokensPerBatch = route.MaxTokensPerBatch,
                            MaxTokensPerItem = route.MaxTokensPerItem,
                            ProviderType = route.ProviderType,
                        });
                }
                catch (InvalidOperationException ex)
                {
                    throw new LlmException(LlmErrorKind.ContextTooLong, ex.Message, settings.ProviderName, model, innerException: ex);
                }

                var offsets = new int[batches.Count];
                for (var i = 1; i < offsets.Length; i++)
                {
                    offsets[i] = offsets[i - 1] + batches[i - 1].Length;
                }

                await Parallel.ForEachAsync(
                    Enumerable.Range(0, batches.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = single ? Parallelism : 1, CancellationToken = cancellationToken },
                    async (i, ct) =>
                    {
                        var (batchVectors, counted) = await PredictAsync(http, model, batches[i], task, dimensions, Count, ct).ConfigureAwait(false);
                        batchVectors.CopyTo(vectors, offsets[i]);
                        Accepted(counted);
                    }).ConfigureAwait(false);
            }
            else
            {
                if (route.MaxTokensPerItem is int maxPerItem && route.MaxTokensPerBatch is int maxPerBatch && maxPerItem > maxPerBatch)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(route),
                        $"The token limit of a single text ({maxPerItem}) must not exceed the token limit of a batch ({maxPerBatch}).");
                }

                if (route.MaxTokensPerItem is int itemLimit)
                {
                    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(itemLimit, 0, nameof(route.MaxTokensPerItem));
                    // Fail closed, without allocating arrays, before sending parallel :embedContent requests.
                    for (var i = 0; i < inputList.Count; i++)
                    {
                        var itemTokens = EmbeddingBatchPlanner.EstimateTokens(inputList[i], route.ProviderType);
                        if (itemTokens > itemLimit)
                        {
                            throw new LlmException(
                                LlmErrorKind.ContextTooLong,
                                $"Ziarno: a single text (index {i}) exceeds the embedding token limit ({itemTokens} > {itemLimit}).",
                                settings.ProviderName,
                                model);
                        }
                    }
                }

                await Parallel.ForEachAsync(
                    Enumerable.Range(0, inputList.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
                    async (index, ct) =>
                    {
                        var (vector, counted) = await EmbedContentAsync(http, model, inputList[index], task, dimensions, Count, ct).ConfigureAwait(false);
                        vectors[index] = vector;
                        Accepted(counted);
                    }).ConfigureAwait(false);
            }

            if (!OneWidth())
            {
                throw InvalidVector(model, "the vectors of one call have different dimensions");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Parallel.ForEachAsync ends only after all requests, so the vectors and the counter no longer change. Among vectors of different
            // widths nothing says which are right, so none is kept.
            PartialEmbeddings.Attach(ex, OneWidth() ? [.. vectors.Select(v => v is null ? null : ToEmbedding(v))] : new Embedding<float>?[vectors.Length],
                reported || missing > 0 ? Usage() : null);
            throw;
        }

        return new(vectors.Select(v => ToEmbedding(v!))) { Usage = Usage() };

        bool OneWidth() => vectors.Where(v => v is not null).Select(v => v!.Length).Distinct().Count() <= 1;

        Embedding<float> ToEmbedding(float[] vector)
        {
            if (dimensions is not null)
            {
                Normalize(vector);
            }

            return new(vector) { ModelId = model, CreatedAt = DateTimeOffset.UtcNow };
        }

        // Token count from the provider (same as for OpenAI): when complete, in InputTokenCount (record with TokenSource = Provider); when
        // any response lacked it, InputTokenCount is null and the known part is the lower bound of the estimate (TokenSource = Estimate).
        UsageDetails Usage()
        {
            var complete = missing == 0;
            var usage = new UsageDetails { InputTokenCount = complete ? tokensUsed : null, TotalTokenCount = complete ? tokensUsed : null };
            if (!complete && reported)
            {
                usage.AdditionalCounts = new() { [ZiarnoKeys.EmbeddingProviderInputTokens] = tokensUsed };
            }

            return usage;
        }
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

    internal static bool UsesPredict(string model) =>
        model.StartsWith("text-", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("textembedding", StringComparison.OrdinalIgnoreCase)
        || model.Equals("gemini-embedding-001", StringComparison.OrdinalIgnoreCase);

    private static string? TaskType(EmbeddingGenerationOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.EmbeddingTask, out var value) == true
            ? (value as string) switch
            {
                ZiarnoKeys.EmbeddingQuery => "RETRIEVAL_QUERY",
                ZiarnoKeys.EmbeddingDocument => "RETRIEVAL_DOCUMENT",
                "similarity" => "SEMANTIC_SIMILARITY",
                "classification" => "CLASSIFICATION",
                "clustering" => "CLUSTERING",
                _ => null,
            }
            : null;

    private async Task<(float[] Vector, bool Counted)> EmbedContentAsync(
        HttpClient http, string model, string text, string? task, int? dimensions, Action<long?> count, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["content"] = new JsonObject { ["parts"] = new JsonArray().AddNode(new JsonObject { ["text"] = text }) },
        };
        if (task is not null)
        {
            body["taskType"] = task;
        }

        if (dimensions is { } size)
        {
            body["outputDimensionality"] = size;
        }

        var payload = await PostAsync(http, model, "embedContent", body, cancellationToken).ConfigureAwait(false);
        return ProviderHttp.ParseJson(payload, settings.ProviderName, model, root =>
        {
            var used = PromptTokens(root);
            count(used);
            // Empty text: zero tokens, and JSON from protobuf omits fields equal to zero.
            return (Vector: Vector(root.GetProperty("embedding"), model, dimensions), Counted: used is not null || string.IsNullOrWhiteSpace(text));
        });
    }

    /// <summary>Gemini API batch: <c>{"requests":[{"model":"models/…","content":…,"taskType":…,"outputDimensionality":…}]}</c>.</summary>
    internal static JsonObject BatchBody(string modelResource, IReadOnlyList<string> texts, string? task, int? dimensions)
    {
        var requests = new JsonArray();
        foreach (var text in texts)
        {
            var request = new JsonObject
            {
                ["model"] = modelResource,
                ["content"] = new JsonObject { ["parts"] = new JsonArray().AddNode(new JsonObject { ["text"] = text }) },
            };
            if (task is not null)
            {
                request["taskType"] = task;
            }

            if (dimensions is { } size)
            {
                request["outputDimensionality"] = size;
            }

            requests.AddNode(request);
        }

        return new JsonObject { ["requests"] = requests };
    }

    private async Task<(float[][] Vectors, bool Counted)> BatchEmbedAsync(
        HttpClient http, string model, string[] texts, string? task, int? dimensions, Action<long?> count, CancellationToken cancellationToken)
    {
        var payload = await PostAsync(http, model, "batchEmbedContents", BatchBody(settings.ModelResource(model), texts, task, dimensions), cancellationToken)
            .ConfigureAwait(false);
        return ProviderHttp.ParseJson(payload, settings.ProviderName, model, root =>
        {
            var used = PromptTokens(root);
            count(used);
            var vectors = root.GetProperty("embeddings").EnumerateArray()
                .Select(e => Vector(e, model, dimensions)).ToArray();
            if (vectors.Length != texts.Length)
            {
                throw new LlmException(LlmErrorKind.ServerError,
                    $"{settings.ProviderName} ({model}): batchEmbedContents returned {vectors.Length} vectors for {texts.Length} texts.", settings.ProviderName, model);
            }

            return (vectors, used is not null || texts.All(string.IsNullOrWhiteSpace));
        });
    }

    /// <summary>
    /// Input tokens from <c>usageMetadata.promptTokenCount</c> (<c>embedContent</c>, <c>batchEmbedContents</c>); null when the response lacks
    /// this number or the number is invalid (negative).
    /// </summary>
    internal static long? PromptTokens(JsonElement root)
    {
        if (!root.TryGetProperty("usageMetadata", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // JSON from protobuf omits a field equal to zero, so usageMetadata without promptTokenCount means zero tokens.
        return usage.TryGetProperty("promptTokenCount", out var count)
            ? GeminiParser.Long(usage, "promptTokenCount") is >= 0 and var tokens ? tokens : null
            : 0;
    }

    private async Task<(float[][] Vectors, bool Counted)> PredictAsync(
        HttpClient http, string model, string[] batch, string? task, int? dimensions, Action<long?> count, CancellationToken cancellationToken)
    {
        var instances = new JsonArray();
        foreach (var text in batch)
        {
            var instance = new JsonObject { ["content"] = text };
            if (task is not null)
            {
                instance["task_type"] = task;
            }

            instances.AddNode(instance);
        }

        var parameters = new JsonObject { ["autoTruncate"] = true };
        if (dimensions is { } size)
        {
            parameters["outputDimensionality"] = size;
        }

        var payload = await PostAsync(http, model, "predict", new JsonObject { ["instances"] = instances, ["parameters"] = parameters }, cancellationToken)
            .ConfigureAwait(false);
        return ProviderHttp.ParseJson(payload, settings.ProviderName, model, root =>
        {
            var predictions = root.GetProperty("predictions").EnumerateArray().ToArray();
            // Text without statistics.token_count: the batch has no complete token count.
            var counts = predictions.Select(TokenCount).ToArray();
            count(counts.Any(value => value is not null) ? counts.Sum() : null);
            var vectors = predictions.Select(prediction => Vector(prediction.GetProperty("embeddings"), model, dimensions)).ToArray();
            if (vectors.Length != batch.Length)
            {
                throw new LlmException(LlmErrorKind.ServerError,
                    $"{settings.ProviderName} ({model}): predict returned {vectors.Length} vectors for {batch.Length} texts.", settings.ProviderName, model);
            }

            return (vectors, counts.All(value => value is not null));
        });

        // The number is sometimes written as 6.0, so it is read as floating point too.
        static long? TokenCount(JsonElement prediction) =>
            prediction.ValueKind == JsonValueKind.Object
            && prediction.TryGetProperty("embeddings", out var embeddings) && embeddings.ValueKind == JsonValueKind.Object
            && embeddings.TryGetProperty("statistics", out var statistics) && statistics.ValueKind == JsonValueKind.Object
            && statistics.TryGetProperty("token_count", out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var tokens) && tokens is >= 0 and <= int.MaxValue ? (long)tokens : null;
    }

    /// <summary>Body of a 2xx response; JSON is read through <see cref="ProviderHttp.ParseJson{T}"/>.</summary>
    private async Task<string> PostAsync(HttpClient http, string model, string method, JsonObject body, CancellationToken cancellationToken)
    {
        using var request = await settings.CreateRequestAsync(tokens, settings.ModelUri(model, method), body.ToJsonString(), cancellationToken)
            .ConfigureAwait(false);
        using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw GoogleErrors.FromHttp((int)response.StatusCode, response.Headers, payload, settings.ProviderName, model);
        }

        return payload;
    }

    /// <summary>The <c>values</c> of one embedding. A vector of another size or with a non-finite value would spoil the index of the application.</summary>
    private float[] Vector(JsonElement embedding, string model, int? dimensions)
    {
        var vector = embedding.GetProperty("values").EnumerateArray().Select(v => v.GetSingle()).ToArray();
        if (vector.Length == 0 || (dimensions is { } expected && vector.Length != expected))
        {
            throw InvalidVector(model, $"the embedding vector has {vector.Length} dimensions, requested: {dimensions?.ToString(CultureInfo.InvariantCulture) ?? "default"}");
        }

        return vector.All(float.IsFinite) ? vector : throw InvalidVector(model, "the embedding vector contains a non-finite value");
    }

    private LlmException InvalidVector(string model, string detail) =>
        new(LlmErrorKind.ServerError, $"{settings.ProviderName} ({model}): {detail}.", settings.ProviderName, model);

    private static void Normalize(float[] vector)
    {
        var norm = TensorPrimitives.Norm(vector);
        if (norm > 0)
        {
            TensorPrimitives.Divide(vector, norm, vector);
        }
    }
}

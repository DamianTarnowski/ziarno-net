namespace Ziarno;

/// <summary>
/// Settings for planning embedding batches within a token budget (<see cref="EmbeddingBatchPlanner"/>).
/// Protects against HTTP 400 errors (exceeding the token limit of a single request or a single text) for dense
/// legal, financial and tabular documents, without additional dependencies.
/// <para>The estimate is based on the measured token estimator of model families (<see cref="Tokens.TokenEstimator"/>) with a
/// conservative lower bound for long runs without spaces (base64, JSON, codes) and for non-Latin characters (CJK). For models
/// with a different vocabulary (e.g. <c>cl100k_base</c> in <c>text-embedding-3-*</c>) leave a margin of about 15% below the hard API limit.</para>
/// </summary>
public sealed record EmbeddingBatchOptions
{
    /// <summary>Default number of texts in one batch (consistent with <see cref="EmbeddingModelOptions.BatchSize"/>).</summary>
    public const int DefaultMaxItemsPerBatch = 128;

    private readonly int _maxItemsPerBatch = DefaultMaxItemsPerBatch;
    private readonly int? _maxTokensPerBatch;
    private readonly int? _maxTokensPerItem;

    /// <summary>Default settings (only the limit of 128 items per batch, no token limits).</summary>
    public static EmbeddingBatchOptions Default { get; } = new();

    /// <summary>Maximum number of texts in one batch (positive, 128 by default).</summary>
    public int MaxItemsPerBatch
    {
        get => _maxItemsPerBatch;
        init => _maxItemsPerBatch = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(MaxItemsPerBatch), value, "The limit of texts per batch must be positive.");
    }

    /// <summary>
    /// Maximum estimated token budget of one batch (e.g. 24,000 for OpenAI/Azure). <c>null</c> means no batch token limit.
    /// When <see cref="MaxTokensPerItem"/> is not set, a single item that exceeds this limit is sent separately in a one-item batch.
    /// </summary>
    public int? MaxTokensPerBatch
    {
        get => _maxTokensPerBatch;
        init => _maxTokensPerBatch = value is null or > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(MaxTokensPerBatch), value, "The batch token limit must be positive.");
    }

    /// <summary>
    /// Maximum estimated token count of a single text (e.g. 7,000 for models with an 8,192-token window). <c>null</c> means that
    /// single texts are not rejected before sending. When set together with <see cref="MaxTokensPerBatch"/>, it must not exceed it.
    /// </summary>
    public int? MaxTokensPerItem
    {
        get => _maxTokensPerItem;
        init => _maxTokensPerItem = value is null or > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(MaxTokensPerItem), value, "The token limit of a single text must be positive.");
    }

    /// <summary>
    /// Optional provider type (<c>OpenAI</c>, <c>AzureOpenAI</c>, <c>Vertex</c>, <c>GeminiApi</c>, <c>Ollama</c>…) that selects the
    /// measured token estimation profile of the model family. <c>null</c> selects the conservative profile (<see cref="Tokens.TokenEstimator.Default"/>).
    /// </summary>
    public string? ProviderType { get; init; }
}

/// <summary>
/// Deterministic planner of text batches for embeddings with an item count budget and a token budget.
/// Uses the same measured token estimator of model families as the Ziarno budget (<see cref="Tokens.TokenEstimator"/>), with a
/// conservative lower bound for dense runs without spaces and for non-Latin characters.
/// </summary>
public static class EmbeddingBatchPlanner
{
    private const int DenseRunThreshold = 24;

    /// <summary>
    /// Deterministic estimate of the token count of a single text (0 for an empty text, at least 1 for a non-empty one)
    /// based on the provider profile, with conservative protection for dense runs without spaces (base64, hashes, minified JSON)
    /// and for CJK characters and surrogates, which take many times more tokens than prose in BPE (<c>cl100k_base</c>/<c>o200k_base</c>).
    /// </summary>
    public static long EstimateTokens(string? text, string? providerType = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        return EstimateTokensCore(text, Tokens.TokenEstimator.ForProviderType(providerType));
    }

    /// <summary>
    /// Splits a list of texts into batches that respect <see cref="EmbeddingBatchOptions.MaxItemsPerBatch"/>,
    /// <see cref="EmbeddingBatchOptions.MaxTokensPerBatch"/> and (fail-closed) <see cref="EmbeddingBatchOptions.MaxTokensPerItem"/>.
    /// Preserves the order of items.
    /// </summary>
    public static IReadOnlyList<string[]> Plan(IReadOnlyList<string> texts, EmbeddingBatchOptions? options = null) =>
        Plan(texts, static s => s, options);

    /// <summary>
    /// Splits any list of items into batches by the text returned from <paramref name="textSelector"/>, preserving the order.
    /// When <see cref="EmbeddingBatchOptions.MaxTokensPerItem"/> is set and a single item exceeds that limit, it
    /// throws <see cref="InvalidOperationException"/> before any HTTP request is sent (provider generators
    /// convert it to <see cref="LlmException"/> with the kind <see cref="LlmErrorKind.ContextTooLong"/>).
    /// </summary>
    public static IReadOnlyList<T[]> Plan<T>(
        IReadOnlyList<T> items,
        Func<T, string?> textSelector,
        EmbeddingBatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(textSelector);
        var opt = options ?? EmbeddingBatchOptions.Default;

        if (opt.MaxTokensPerItem is int maxPerItem && opt.MaxTokensPerBatch is int maxPerBatch && maxPerItem > maxPerBatch)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"The token limit of a single text ({maxPerItem}) must not exceed the batch token limit ({maxPerBatch}).");
        }

        if (items.Count == 0)
        {
            return [];
        }

        var maxItems = opt.MaxItemsPerBatch;
        var batchLimit = opt.MaxTokensPerBatch;
        var itemLimit = opt.MaxTokensPerItem;

        // Fast path without token limits: plain chunking by MaxItemsPerBatch, without scanning the text or overflowing int.
        if (batchLimit is null && itemLimit is null)
        {
            var batchCount = ((items.Count - 1) / maxItems) + 1;
            var chunked = new List<T[]>(batchCount);
            for (var start = 0; start < items.Count;)
            {
                var len = Math.Min(maxItems, items.Count - start);
                var slice = new T[len];
                for (var j = 0; j < len; j++)
                {
                    slice[j] = items[start + j];
                }

                chunked.Add(slice);
                start += len;
            }

            return chunked;
        }

        var estimator = Tokens.TokenEstimator.ForProviderType(opt.ProviderType);
        var batches = new List<T[]>();
        var current = new List<T>(Math.Min(items.Count, maxItems));
        long currentTokens = 0;

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var text = textSelector(item);
            var itemTokens = string.IsNullOrEmpty(text) ? 0L : EstimateTokensCore(text, estimator);

            if (itemLimit is int perItem && itemTokens > perItem)
            {
                throw new InvalidOperationException(
                    $"Ziarno: a single text (index {i}) exceeds the embedding token limit ({itemTokens} > {perItem}).");
            }

            if (current.Count > 0
                && (current.Count >= maxItems || (batchLimit is int perBatch && currentTokens + itemTokens > perBatch)))
            {
                batches.Add(current.ToArray());
                current.Clear();
                currentTokens = 0;
            }

            current.Add(item);
            currentTokens += itemTokens;

            // When the current batch reaches or exceeds the token limit, close it right away, before the next item.
            if (batchLimit is int limit && currentTokens >= limit)
            {
                batches.Add(current.ToArray());
                current.Clear();
                currentTokens = 0;
            }
        }

        if (current.Count > 0)
        {
            batches.Add(current.ToArray());
        }

        return batches;
    }

    private static long EstimateTokensCore(string text, Tokens.TokenEstimator estimator)
    {
        var baseEstimate = estimator.EstimateText(text);
        long denseChars = 0;
        long nonLatinChars = 0;
        var run = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                if (run >= DenseRunThreshold)
                {
                    denseChars += run;
                }

                run = 0;
                continue;
            }

            if (ch >= '\u2E80' || char.IsSurrogate(ch))
            {
                nonLatinChars++;
                if (run >= DenseRunThreshold)
                {
                    denseChars += run;
                }

                run = 0;
                continue;
            }

            run++;
        }

        if (run >= DenseRunThreshold)
        {
            denseChars += run;
        }

        if (denseChars == 0 && nonLatinChars == 0)
        {
            return Math.Max(1L, baseEstimate);
        }

        var floor = (long)Math.Ceiling((nonLatinChars * 1.5) + (denseChars * 0.55));
        return Math.Max(1L, Math.Max(baseEstimate, floor));
    }
}

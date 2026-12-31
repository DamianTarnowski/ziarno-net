using System.Diagnostics.CodeAnalysis;

namespace Ziarno;

/// <summary>
/// A verified entry of the built-in catalog of reference model prices (<see cref="KnownModelPricing"/>).
/// Every call to <see cref="KnownModelPricing.TryGet(string, string, string?, out PricingCatalogEntry?)"/> and
/// <see cref="KnownModelPricing.All"/> returns an independent deep copy of <see cref="Pricing"/>, so an application that modifies the
/// object never changes the catalog.
/// </summary>
public sealed record PricingCatalogEntry
{
    public required string ProviderType { get; init; }

    public required string ModelId { get; init; }

    /// <summary>Billing region (e.g. <c>eu</c> for Azure Data Zone EU), or <see langword="null"/> for the global rate.</summary>
    public string? Residency { get; init; }

    /// <summary>Date when the rates were last verified against the provider's official price list.</summary>
    public required DateOnly VerifiedAt { get; init; }

    /// <summary>Source of the rates (e.g. the official pricing page or the Azure Retail Prices API).</summary>
    public required string Source { get; init; }

    /// <summary>Additional notes (e.g. the end date of an introductory price or the long-context threshold).</summary>
    public string? Notes { get; init; }

    /// <summary>An independent copy of <see cref="ModelPricing"/>, ready to assign in configuration or to use in cost calculations.</summary>
    public required ModelPricing Pricing { get; init; }
}

/// <summary>
/// Built-in catalog of reference prices for models verified in Ziarno's tests.
/// By default it does not override configuration: an application can use it manually through <see cref="TryGet(string, string, string?, out PricingCatalogEntry?)"/>
/// or enable it globally for models without an explicit <c>Pricing</c> with the <see cref="ZiarnoOptions.UseKnownPricing"/> flag.
/// An explicit <c>Pricing</c> in configuration always wins, and unverified models or regions return <see langword="false"/> (fail-closed).
/// </summary>
public static class KnownModelPricing
{
    private static readonly DateTimeOffset Dec2026Utc = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    // From this day Google charges cache writes in the Gemini 4 family: 1.25 × input.
    private static readonly DateTimeOffset GeminiCacheWritesUtc = new(2027, 1, 12, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Jan2027Utc = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed record CatalogTemplate(
        string ProviderType,
        string ModelId,
        string? Residency,
        DateOnly VerifiedAt,
        string Source,
        string? Notes,
        ModelPricing Template);

    private static readonly CatalogTemplate[] Templates = BuildTemplates();

    /// <summary>
    /// Looks up reference pricing for the pair (<paramref name="providerType"/>, <paramref name="modelId"/>) without a data residency
    /// (for Azure deployments with the <c>-eu</c> suffix it recognizes the Azure Data Zone EU rate).
    /// </summary>
    public static bool TryGet(
        string providerType,
        string modelId,
        [NotNullWhen(true)] out PricingCatalogEntry? entry) =>
        TryGet(providerType, modelId, residency: null, out entry);

    /// <summary>
    /// Looks up reference pricing for a provider type, a model ID and an optional data residency (e.g. <c>eu</c>).
    /// Returns <see langword="false"/> (fail-closed) when the model or the given region (e.g. <c>us</c>, the multi-region <c>eu,us</c>,
    /// regional Vertex) has no verified pricing.
    /// </summary>
    public static bool TryGet(
        string providerType,
        string modelId,
        string? residency,
        [NotNullWhen(true)] out PricingCatalogEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(providerType) || string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        var normalizedProvider = providerType.Trim();
        var (normalizedModel, hasEuSuffix) = NormalizeModelId(modelId);
        if (normalizedModel.Length == 0)
        {
            return false;
        }

        // Fail closed for unverified or multi-region residencies:
        // only no residency, an explicit "global" or an explicit single "eu" is supported.
        var explicitEu = false;
        var explicitGlobal = false;
        if (!string.IsNullOrWhiteSpace(residency))
        {
            var regions = ZiarnoCompliance.Regions(residency);
            if (regions.Count > 1)
            {
                return false;
            }

            if (regions.Count == 1)
            {
                if (regions.Contains("eu"))
                {
                    explicitEu = true;
                }
                else if (regions.Contains("global"))
                {
                    explicitGlobal = true;
                }
                else
                {
                    return false;
                }
            }
        }

        if (string.Equals(normalizedProvider, "AzureOpenAI", StringComparison.OrdinalIgnoreCase))
        {
            if (explicitGlobal && hasEuSuffix)
            {
                return false;
            }

            var isEu = explicitEu || hasEuSuffix;
            var targetResidency = isEu ? "eu" : null;
            return TryMatch("AzureOpenAI", "AzureOpenAI", isEu ? normalizedModel + "-eu" : normalizedModel, targetResidency, out entry)
                || TryMatch("AzureOpenAI", "AzureOpenAI", normalizedModel, targetResidency, out entry);
        }

        if (string.Equals(normalizedProvider, "OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            if (explicitEu || hasEuSuffix)
            {
                return false;
            }

            return TryMatch("OpenAI", "OpenAI", normalizedModel, null, out entry);
        }

        if (string.Equals(normalizedProvider, "Vertex", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedProvider, "GeminiApi", StringComparison.OrdinalIgnoreCase))
        {
            // EU rates are confirmed only for Vertex and only for models with a separate "eu" entry; the rest still has no pricing.
            var isGeminiApi = string.Equals(normalizedProvider, "GeminiApi", StringComparison.OrdinalIgnoreCase);
            if (hasEuSuffix || (explicitEu && isGeminiApi))
            {
                return false;
            }

            var materializedType = isGeminiApi ? "GeminiApi" : "Vertex";
            return TryMatch("Vertex", materializedType, normalizedModel, explicitEu ? "eu" : null, out entry);
        }

        if (string.Equals(normalizedProvider, "Anthropic", StringComparison.OrdinalIgnoreCase))
        {
            if (explicitEu || hasEuSuffix)
            {
                return false;
            }

            return TryMatch("Anthropic", "Anthropic", normalizedModel, null, out entry);
        }

        return false;
    }

    /// <summary>Returns all verified catalog entries with independent copies of their pricing.</summary>
    public static IReadOnlyList<PricingCatalogEntry> All()
    {
        var result = new PricingCatalogEntry[Templates.Length];
        for (var i = 0; i < Templates.Length; i++)
        {
            result[i] = Materialize(Templates[i], Templates[i].ProviderType);
        }

        return Array.AsReadOnly(result);
    }

    private static bool TryMatch(
        string templateProviderType,
        string materializedProviderType,
        string modelId,
        string? residency,
        [NotNullWhen(true)] out PricingCatalogEntry? entry)
    {
        for (var i = 0; i < Templates.Length; i++)
        {
            var t = Templates[i];
            if (string.Equals(t.ProviderType, templateProviderType, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.ModelId, modelId, StringComparison.Ordinal)
                && string.Equals(t.Residency, residency, StringComparison.OrdinalIgnoreCase))
            {
                entry = Materialize(t, materializedProviderType);
                return true;
            }
        }

        entry = null;
        return false;
    }

    private static PricingCatalogEntry Materialize(CatalogTemplate t, string providerType) => new()
    {
        ProviderType = providerType,
        ModelId = t.ModelId,
        Residency = t.Residency,
        VerifiedAt = t.VerifiedAt,
        Source = t.Source,
        Notes = t.Notes,
        Pricing = Clone(t.Template),
    };

    /// <summary>
    /// Normalizes a model ID: removes paths (<c>models/</c>, <c>publishers/.../models/</c>), Vertex versions (<c>@20261101</c>), the
    /// <c>-eu</c> zone suffix (returned separately) and snapshot dates (<c>-20261110</c> and <c>-2026-11-10</c>), and lowercases it.
    /// </summary>
    internal static (string BaseModelId, bool HasEuSuffix) NormalizeModelId(string modelId)
    {
        var span = modelId.AsSpan().Trim();
        var slash = span.LastIndexOf('/');
        if (slash >= 0)
        {
            span = span[(slash + 1)..];
        }

        var at = span.IndexOf('@');
        if (at >= 0)
        {
            span = span[..at].TrimEnd();
        }

        var hasEu = false;
        if (span.Length > 3 && span.EndsWith("-eu", StringComparison.OrdinalIgnoreCase))
        {
            hasEu = true;
            span = span[..^3];
        }

        span = StripSnapshotDate(span);
        return (span.ToString().ToLowerInvariant(), hasEu);

        static ReadOnlySpan<char> StripSnapshotDate(ReadOnlySpan<char> s)
        {
            // ISO format: -YYYY-MM-DD (11 characters)
            if (s.Length > 11 && s[^11] == '-' && s[^6] == '-' && s[^3] == '-'
                && AllAsciiDigits(s[^10..^6]) && AllAsciiDigits(s[^5..^3]) && AllAsciiDigits(s[^2..]))
            {
                return s[..^11];
            }

            // Compact format: -YYYYMMDD (9 characters)
            if (s.Length > 9 && s[^9] == '-' && AllAsciiDigits(s[^8..]))
            {
                return s[..^9];
            }

            return s;
        }

        static bool AllAsciiDigits(ReadOnlySpan<char> s)
        {
            for (var i = 0; i < s.Length; i++)
            {
                if (s[i] is < '0' or > '9')
                {
                    return false;
                }
            }

            return true;
        }
    }

    internal static ModelPricing Clone(ModelPricing source) => new()
    {
        Currency = source.Currency,
        InputPerMillion = source.InputPerMillion,
        CachedInputPerMillion = source.CachedInputPerMillion,
        OutputPerMillion = source.OutputPerMillion,
        CacheWriteInputPerMillion = source.CacheWriteInputPerMillion,
        CacheWrite1hInputPerMillion = source.CacheWrite1hInputPerMillion,
        LongContextThresholdTokens = source.LongContextThresholdTokens,
        LongContextInputPerMillion = source.LongContextInputPerMillion,
        LongContextCachedInputPerMillion = source.LongContextCachedInputPerMillion,
        LongContextCacheWriteInputPerMillion = source.LongContextCacheWriteInputPerMillion,
        LongContextCacheWrite1hInputPerMillion = source.LongContextCacheWrite1hInputPerMillion,
        LongContextOutputPerMillion = source.LongContextOutputPerMillion,
        UseProviderCost = source.UseProviderCost,
        BatchMultiplier = source.BatchMultiplier,
        FastMultiplier = source.FastMultiplier,
        EffectiveFrom = source.EffectiveFrom,
        Changes = source.Changes is { Count: > 0 } changes ? [.. changes.Select(Clone)] : null,
        AudioInputPerMillion = source.AudioInputPerMillion,
        CachedAudioInputPerMillion = source.CachedAudioInputPerMillion,
        AudioOutputPerMillion = source.AudioOutputPerMillion,
        ImageInputPerMillion = source.ImageInputPerMillion,
        CachedImageInputPerMillion = source.CachedImageInputPerMillion,
        ImageOutputPerMillion = source.ImageOutputPerMillion,
        PerImage = source.PerImage,
        AudioInputPerMinute = source.AudioInputPerMinute,
        CharactersPerMillion = source.CharactersPerMillion,
        VideoOutputPerMillion = source.VideoOutputPerMillion,
        VideoPerSecond = source.VideoPerSecond,
        VideoWithAudioPerSecond = source.VideoWithAudioPerSecond,
        VideoPerSecondByResolution = source.VideoPerSecondByResolution is { } v1
            ? new Dictionary<string, decimal>(v1, StringComparer.OrdinalIgnoreCase)
            : null,
        VideoWithAudioPerSecondByResolution = source.VideoWithAudioPerSecondByResolution is { } v2
            ? new Dictionary<string, decimal>(v2, StringComparer.OrdinalIgnoreCase)
            : null,
    };

    private static CatalogTemplate[] BuildTemplates()
    {
        var solGlobal = new ModelPricing
        {
            InputPerMillion = 2.00m,
            CachedInputPerMillion = 0.10m,
            OutputPerMillion = 10.00m,
            CacheWriteInputPerMillion = 2.50m,
            LongContextThresholdTokens = 272_000,
            LongContextInputPerMillion = 4.00m,
            LongContextCachedInputPerMillion = 0.20m,
            LongContextCacheWriteInputPerMillion = 5.00m,
            LongContextOutputPerMillion = 15.00m,
        };
        var solEu = new ModelPricing
        {
            InputPerMillion = 2.40m,
            CachedInputPerMillion = 0.12m,
            OutputPerMillion = 12.00m,
            CacheWriteInputPerMillion = 3.00m,
            LongContextThresholdTokens = 272_000,
            LongContextInputPerMillion = 4.80m,
            LongContextCachedInputPerMillion = 0.24m,
            LongContextCacheWriteInputPerMillion = 6.00m,
            LongContextOutputPerMillion = 18.00m,
        };
        var terraGlobal = new ModelPricing
        {
            InputPerMillion = 1.00m,
            CachedInputPerMillion = 0.05m,
            OutputPerMillion = 5.00m,
            CacheWriteInputPerMillion = 1.25m,
            LongContextThresholdTokens = 272_000,
            LongContextInputPerMillion = 2.00m,
            LongContextCachedInputPerMillion = 0.10m,
            LongContextCacheWriteInputPerMillion = 2.50m,
            LongContextOutputPerMillion = 7.50m,
        };
        var lunaGlobal = new ModelPricing
        {
            InputPerMillion = 0.10m,
            CachedInputPerMillion = 0.01m,
            OutputPerMillion = 0.50m,
            CacheWriteInputPerMillion = 0.125m,
            LongContextThresholdTokens = 272_000,
            LongContextInputPerMillion = 0.20m,
            LongContextCachedInputPerMillion = 0.02m,
            LongContextCacheWriteInputPerMillion = 0.25m,
            LongContextOutputPerMillion = 0.75m,
        };
        var lunaEu = new ModelPricing
        {
            InputPerMillion = 0.12m,
            CachedInputPerMillion = 0.012m,
            OutputPerMillion = 0.60m,
            CacheWriteInputPerMillion = 0.15m,
            LongContextThresholdTokens = 272_000,
            LongContextInputPerMillion = 0.24m,
            LongContextCachedInputPerMillion = 0.024m,
            LongContextCacheWriteInputPerMillion = 0.30m,
            LongContextOutputPerMillion = 0.90m,
        };
        var flash = new ModelPricing
        {
            InputPerMillion = 0.75m,
            CachedInputPerMillion = 0.075m,
            OutputPerMillion = 3.75m,
            Changes =
            [
                new ModelPricing
                {
                    EffectiveFrom = Jan2027Utc,
                    InputPerMillion = 1.50m,
                    CachedInputPerMillion = 0.15m,
                    OutputPerMillion = 7.50m,
                },
            ],
        };
        var flashLite35 = new ModelPricing
        {
            InputPerMillion = 0.30m,
            CachedInputPerMillion = 0.03m,
            OutputPerMillion = 2.50m,
        };
        // Gemini 4 with a flat rate; regions and multi-regions (eu, us) cost 1.1 × global (Vertex pricing, 2026-12-22).
        static ModelPricing Gemini4(decimal input, decimal output) => new()
        {
            InputPerMillion = input,
            CachedInputPerMillion = input * 0.05m,
            OutputPerMillion = output,
            Changes =
            [
                new ModelPricing
                {
                    EffectiveFrom = GeminiCacheWritesUtc,
                    InputPerMillion = input,
                    CachedInputPerMillion = input * 0.05m,
                    CacheWriteInputPerMillion = input * 1.25m,
                    OutputPerMillion = output,
                },
            ],
        };
        // The GPT-6 family in Azure: cache read 5% (GPT-6 Astra 10%), write 125%, long context 2 × input and 1.5 × output. The EU Data Zone is 1.2 × global.
        static ModelPricing Gpt6(decimal input, decimal output, decimal cachedShare = 0.05m) => new()
        {
            InputPerMillion = input,
            CachedInputPerMillion = input * cachedShare,
            OutputPerMillion = output,
            CacheWriteInputPerMillion = input * 1.25m,
            LongContextThresholdTokens = 272_000,
            LongContextInputPerMillion = input * 2,
            LongContextCachedInputPerMillion = input * 2 * cachedShare,
            LongContextCacheWriteInputPerMillion = input * 2.5m,
            LongContextOutputPerMillion = output * 1.5m,
        };
        var astra = new ModelPricing
        {
            InputPerMillion = 8.00m,
            CachedInputPerMillion = 0.40m,
            OutputPerMillion = 40.00m,
            CacheWriteInputPerMillion = 10.00m,
            LongContextThresholdTokens = 272_000,
            LongContextInputPerMillion = 16.00m,
            LongContextCachedInputPerMillion = 0.80m,
            LongContextCacheWriteInputPerMillion = 20.00m,
            LongContextOutputPerMillion = 60.00m,
        };
        var carbon = new ModelPricing
        {
            InputPerMillion = 2.00m,
            CachedInputPerMillion = 0.10m,
            OutputPerMillion = 10.00m,
            Changes =
            [
                new ModelPricing
                {
                    EffectiveFrom = Dec2026Utc,
                    InputPerMillion = 4.00m,
                    CachedInputPerMillion = 0.20m,
                    OutputPerMillion = 20.00m,
                },
            ],
        };
        static ModelPricing GeminiTts(decimal audio) => new()
        {
            InputPerMillion = 0.50m,
            OutputPerMillion = audio,
            AudioOutputPerMillion = audio,
            Changes =
            [
                new ModelPricing
                {
                    EffectiveFrom = Jan2027Utc,
                    InputPerMillion = 1.00m,
                    OutputPerMillion = 2 * audio,
                    AudioOutputPerMillion = 2 * audio,
                },
            ],
        };
        var haiku = new ModelPricing
        {
            InputPerMillion = 0.10m,
            CachedInputPerMillion = 0.01m,
            CacheWriteInputPerMillion = 0.125m,
            CacheWrite1hInputPerMillion = 0.20m,
            OutputPerMillion = 0.50m,
            LongContextThresholdTokens = 100_000,
            LongContextInputPerMillion = 0.50m,
            LongContextCachedInputPerMillion = 0.05m,
            LongContextCacheWriteInputPerMillion = 0.625m,
            LongContextCacheWrite1hInputPerMillion = 1.00m,
            LongContextOutputPerMillion = 2.50m,
        };
        var sonnet = new ModelPricing
        {
            InputPerMillion = 2.00m,
            CachedInputPerMillion = 0.10m,
            CacheWriteInputPerMillion = 2.50m,
            CacheWrite1hInputPerMillion = 4.00m,
            OutputPerMillion = 10.00m,
        };
        var opus56 = new ModelPricing
        {
            InputPerMillion = 4.00m,
            CachedInputPerMillion = 0.20m,
            CacheWriteInputPerMillion = 5.00m,
            CacheWrite1hInputPerMillion = 8.00m,
            OutputPerMillion = 20.00m,
        };
        var opus55 = new ModelPricing
        {
            InputPerMillion = 4.00m,
            CachedInputPerMillion = 0.20m,
            CacheWriteInputPerMillion = 5.00m,
            CacheWrite1hInputPerMillion = 8.00m,
            OutputPerMillion = 20.00m,
            FastMultiplier = 2.0m,
        };
        var fable = new ModelPricing
        {
            InputPerMillion = 8.00m,
            CachedInputPerMillion = 0.20m,
            CacheWriteInputPerMillion = 10.00m,
            CacheWrite1hInputPerMillion = 16.00m,
            OutputPerMillion = 40.00m,
            FastMultiplier = 2.0m,
        };

        return
        [
            // OpenAI Global
            new("OpenAI", "gpt-6.1-sol", null, new(2026, 11, 6), "OpenAI / Azure Global Standard", "Long-context threshold > 272,000 tokens.", solGlobal),
            new("OpenAI", "gpt-6.2-sol", null, new(2026, 12, 22), "developers.openai.com/api/docs/pricing", "Long-context threshold > 272,000 tokens.", solGlobal),
            new("OpenAI", "gpt-6.2-astra", null, new(2026, 12, 22), "developers.openai.com/api/docs/pricing", "Long-context threshold > 272,000 tokens.", astra),
            new("OpenAI", "gpt-6.3-astra", null, new(2026, 12, 22), "developers.openai.com/api/docs/pricing", "Long-context threshold > 272,000 tokens.", astra),
            new("OpenAI", "gpt-6.1-terra", null, new(2026, 11, 7), "developers.openai.com/api/docs/pricing", "Long-context threshold > 272,000 tokens.", terraGlobal),
            new("OpenAI", "gpt-6-luna", null, new(2026, 11, 6), "OpenAI / Azure Global Standard", "Long-context threshold > 272,000 tokens.", lunaGlobal),
            new("OpenAI", "text-embedding-3-large", null, new(2026, 11, 6), "developers.openai.com/api/docs/pricing", null, new ModelPricing { InputPerMillion = 0.13m }),
            new("OpenAI", "gpt-live-transcribe", null, new(2026, 11, 7), "developers.openai.com/api/docs/pricing", "Live transcription billed per minute.", new ModelPricing { AudioInputPerMinute = 0.017m }),
            new("OpenAI", "gpt-realtime-whisper", null, new(2026, 11, 7), "developers.openai.com/api/docs/pricing", "Live transcription billed per minute.", new ModelPricing { AudioInputPerMinute = 0.017m }),
            new("OpenAI", "omni-moderation-latest", null, new(2026, 11, 6), "developers.openai.com/api/docs/pricing", "Free moderation classifier.", new ModelPricing { InputPerMillion = 0m, OutputPerMillion = 0m }),

            // Azure OpenAI Global & Data Zone EU
            new("AzureOpenAI", "gpt-6.1-sol", null, new(2026, 11, 6), "Azure Retail Prices API (Global Standard)", "Long-context threshold > 272,000 tokens.", solGlobal),
            new("AzureOpenAI", "gpt-6.1-sol-eu", "eu", new(2026, 11, 6), "Azure Retail Prices API (Data Zone EU)", "Long-context threshold > 272,000 tokens.", solEu),
            new("AzureOpenAI", "gpt-6.2-sol", null, new(2026, 12, 23), "Azure Retail Prices API (Global Standard)", "Long-context threshold > 272,000 tokens.", solGlobal),
            new("AzureOpenAI", "gpt-6.2-sol-eu", "eu", new(2026, 12, 23), "Azure Retail Prices API (Data Zone EU)", "Long-context threshold > 272,000 tokens.", solEu),
            new("AzureOpenAI", "gpt-6.1-terra", null, new(2026, 12, 23), "Azure Retail Prices API (Global Standard)", "Long-context threshold > 272,000 tokens.", terraGlobal),
            new("AzureOpenAI", "gpt-6.1-terra-eu", "eu", new(2026, 12, 23), "Azure Retail Prices API (Data Zone EU)", "Long-context threshold > 272,000 tokens.", Gpt6(1.20m, 6.00m)),
            new("AzureOpenAI", "gpt-6-astra", null, new(2026, 12, 23), "Azure Retail Prices API (Global Standard)", "Long-context threshold > 272,000 tokens.", Gpt6(10.00m, 50.00m, cachedShare: 0.10m)),
            new("AzureOpenAI", "gpt-6-astra-eu", "eu", new(2026, 12, 23), "Azure Retail Prices API (Data Zone EU)", "Long-context threshold > 272,000 tokens.", Gpt6(12.00m, 60.00m, cachedShare: 0.10m)),
            new("AzureOpenAI", "gpt-6.2-astra", null, new(2026, 12, 23), "Azure Retail Prices API (Global Standard)", "Long-context threshold > 272,000 tokens.", astra),
            new("AzureOpenAI", "gpt-6.2-astra-eu", "eu", new(2026, 12, 23), "Azure Retail Prices API (Data Zone EU)", "Long-context threshold > 272,000 tokens.", Gpt6(9.60m, 48.00m)),
            new("AzureOpenAI", "gpt-6.3-astra", null, new(2026, 12, 23), "Azure Retail Prices API (Global Standard)", "Long-context threshold > 272,000 tokens.", astra),
            new("AzureOpenAI", "gpt-6.3-astra-eu", "eu", new(2026, 12, 23), "Azure Retail Prices API (Data Zone EU)", "Long-context threshold > 272,000 tokens.", Gpt6(9.60m, 48.00m)),
            new("AzureOpenAI", "gpt-6-luna", null, new(2026, 11, 6), "Azure Retail Prices API (Global Standard)", "Long-context threshold > 272,000 tokens.", lunaGlobal),
            new("AzureOpenAI", "gpt-6-luna-eu", "eu", new(2026, 11, 6), "Azure Retail Prices API (Data Zone EU)", "Long-context threshold > 272,000 tokens.", lunaEu),
            new("AzureOpenAI", "text-embedding-3-large", null, new(2026, 11, 6), "Azure Retail Prices API (Global Standard)", null, new ModelPricing { InputPerMillion = 0.13m }),
            new("AzureOpenAI", "text-embedding-3-large", "eu", new(2026, 11, 6), "Azure Retail Prices API (Data Zone EU)", null, new ModelPricing { InputPerMillion = 0.143m }),

            // Anthropic
            new("Anthropic", "claude-haiku-5-5", null, new(2026, 11, 6), "platform.claude.com/docs/en/about-claude/pricing", "Long context > 100,000 tokens (5×).", haiku),
            new("Anthropic", "claude-sonnet-5-5", null, new(2026, 11, 6), "platform.claude.com/docs/en/about-claude/pricing", "No surcharge for long context.", sonnet),
            new("Anthropic", "claude-sonnet-5-6", null, new(2026, 12, 22), "platform.claude.com/docs/en/models/sonnet-5-6/overview", "No surcharge for long context.", sonnet),
            new("Anthropic", "claude-opus-5-6", null, new(2026, 12, 22), "platform.claude.com/docs/en/models/opus-5-6/overview", "No Fast Mode in the Anthropic API.", opus56),
            new("Anthropic", "claude-opus-5-5", null, new(2026, 11, 12), "platform.claude.com/docs/en/about-claude/pricing", "Fast Mode 2× (FastMultiplier = 2.0).", opus55),
            new("Anthropic", "claude-fable-5-2", null, new(2026, 11, 11), "platform.claude.com/docs/en/about-claude/pricing", "Fast Mode 2× (FastMultiplier = 2.0).", fable),

            // Google Vertex & GeminiApi (Global)
            new("Vertex", "gemini-3.8-flash", null, new(2026, 11, 13), "aistudio.google.com/docs/pricing", "Introductory price until 2026-12-31; from 2027-01-01 USD 1.50 / 0.15 / 7.50.", flash),
            new("Vertex", "gemini-3.7-flash", null, new(2026, 11, 13), "aistudio.google.com/docs/pricing", "Introductory price until 2026-12-31; from 2027-01-01 USD 1.50 / 0.15 / 7.50.", flash),
            new("Vertex", "gemini-3.6-flash", null, new(2026, 11, 13), "aistudio.google.com/docs/pricing", "Introductory price until 2026-12-31; from 2027-01-01 USD 1.50 / 0.15 / 7.50.", flash),
            new("Vertex", "gemini-3.5-flash-lite", null, new(2026, 11, 7), "aistudio.google.com/docs/pricing", null, flashLite35),
            new("Vertex", "gemini-4-neon", null, new(2026, 12, 22), "cloud.google.com/vertex-ai/generative-ai/pricing", "From 2027-01-12 cache writes cost 1.25 × input.", Gemini4(3.00m, 15.00m)),
            new("Vertex", "gemini-4-neon", "eu", new(2026, 12, 22), "cloud.google.com/vertex-ai/generative-ai/pricing", "Region or multi-region: 1.1 × global. From 2027-01-12 cache writes cost 1.25 × input.", Gemini4(3.3m, 16.5m)),
            new("Vertex", "gemini-4-hydrogen", null, new(2026, 12, 22), "cloud.google.com/vertex-ai/generative-ai/pricing", "From 2027-01-12 cache writes cost 1.25 × input.", Gemini4(1.50m, 7.50m)),
            new("Vertex", "gemini-4-hydrogen", "eu", new(2026, 12, 22), "cloud.google.com/vertex-ai/generative-ai/pricing", "Region or multi-region: 1.1 × global. From 2027-01-12 cache writes cost 1.25 × input.", Gemini4(1.65m, 8.25m)),
            new("Vertex", "gemini-helium", null, new(2026, 12, 22), "cloud.google.com/vertex-ai/generative-ai/pricing", "From 2027-01-12 cache writes cost 1.25 × input.", Gemini4(1.50m, 7.50m)),
            new("Vertex", "gemini-helium", "eu", new(2026, 12, 22), "cloud.google.com/vertex-ai/generative-ai/pricing", "Region or multi-region: 1.1 × global. From 2027-01-12 cache writes cost 1.25 × input.", Gemini4(1.65m, 8.25m)),
            new("Vertex", "gemini-4-carbon", null, new(2026, 11, 11), "Vertex / AI Studio pricing", "Introductory price until 2026-11-30; from 2026-12-01 USD 4.00 / 0.20 / 20.00.", carbon),
            new("Vertex", "gemini-embedding-2", null, new(2026, 11, 6), "Vertex / AI Studio pricing", null, new ModelPricing { InputPerMillion = 0.20m }),
            new("Vertex", "gemini-3.5-transcribe", null, new(2026, 11, 7), "aistudio.google.com/docs/pricing", null, new ModelPricing { InputPerMillion = 2.00m, OutputPerMillion = 12.00m }),
            new("Vertex", "gemini-3.8-flash-tts", null, new(2026, 12, 31), "aistudio.google.com/docs/pricing", "Introductory price until 2026-12-31; from 2027-01-01 USD 1.00 / 18.00.", GeminiTts(9.00m)),
            new("Vertex", "gemini-3.8-flash-lite-tts", null, new(2026, 12, 31), "aistudio.google.com/docs/pricing", "Introductory price until 2026-12-31; from 2027-01-01 USD 1.00 / 12.00.", GeminiTts(6.00m)),
        ];
    }
}

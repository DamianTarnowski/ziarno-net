using Microsoft.Extensions.AI;

namespace Ziarno.Tests;

/// <summary>
/// Long context pricing: when the input exceeds the threshold, the whole call (input, cache, cache write, output) is charged at the long
/// context rates. Rates from the price lists of 2026-11-06: Azure Data Zone gpt-6-luna (meters "ShortCo" / "LongCo", threshold 272,000 as
/// at OpenAI), Anthropic Claude Haiku 5.5 (threshold 100,000, 5×), Vertex Gemini 3.1 Pro (threshold 200,000).
/// </summary>
public sealed class LongContextPricingTests
{
    private static readonly ModelPricing Luna = new()
    {
        InputPerMillion = 0.12m, CachedInputPerMillion = 0.012m, CacheWriteInputPerMillion = 0.15m, OutputPerMillion = 0.60m,
        LongContextThresholdTokens = 272_000,
        LongContextInputPerMillion = 0.24m, LongContextCachedInputPerMillion = 0.024m, LongContextCacheWriteInputPerMillion = 0.30m,
        LongContextOutputPerMillion = 0.90m,
    };

    private static readonly ModelPricing Haiku = new()
    {
        InputPerMillion = 0.10m, CachedInputPerMillion = 0.01m, CacheWriteInputPerMillion = 0.125m, OutputPerMillion = 0.50m,
        LongContextThresholdTokens = 100_000,
        LongContextInputPerMillion = 0.50m, LongContextCachedInputPerMillion = 0.05m, LongContextCacheWriteInputPerMillion = 0.625m,
        LongContextOutputPerMillion = 2.50m,
    };

    [Fact]
    public void Exactly_at_the_threshold_is_short_context_and_one_token_more_is_long_for_the_whole_call()
    {
        Assert.Equal(((272_000 * 0.12m) + (1000 * 0.60m)) / 1_000_000m, Luna.Calculate(272_000, 0, 1000));
        Assert.False(Luna.IsLongContext(272_000));

        // The whole call at long context rates, including the first 272,000 tokens and the output, not only the excess.
        Assert.Equal(((272_001 * 0.24m) + (1000 * 0.90m)) / 1_000_000m, Luna.Calculate(272_001, 0, 1000));
        Assert.True(Luna.IsLongContext(272_001));
    }

    [Fact]
    public void Cache_read_and_write_above_the_threshold_use_long_context_rates()
    {
        // 300,000 input tokens: 200,000 from the cache, 50,000 written to the cache, 50,000 fresh; 2,000 output tokens.
        var expected = ((50_000 * 0.24m) + (200_000 * 0.024m) + (50_000 * 0.30m) + (2000 * 0.90m)) / 1_000_000m;
        Assert.Equal(expected, Luna.Calculate(300_000, 200_000, 2000, 50_000));

        var usage = new UsageDetails
        {
            InputTokenCount = 300_000, CachedInputTokenCount = 200_000, OutputTokenCount = 2000,
            AdditionalCounts = new() { [ZiarnoKeys.CacheWriteTokens] = 50_000 },
        };
        Assert.Equal(expected, Luna.Calculate(usage));
    }

    [Fact]
    public void Threshold_counts_the_whole_input_including_cache_like_Anthropic()
    {
        // Haiku 5.5: 95,000 cache read + 10,000 fresh = 105,000 > 100,000. "prompt length counts all input tokens,
        // including cache reads and cache writes", so the higher rates apply although most of the input is a cache hit.
        Assert.Equal(((10_000 * 0.50m) + (95_000 * 0.05m) + (500 * 2.50m)) / 1_000_000m, Haiku.Calculate(105_000, 95_000, 500));
        Assert.Equal(((10_000 * 0.10m) + (90_000 * 0.01m) + (500 * 0.50m)) / 1_000_000m, Haiku.Calculate(100_000, 90_000, 500));
    }

    [Fact]
    public void Missing_long_context_rates_come_from_the_input_multiplier_and_output_is_unchanged()
    {
        // Gemini 3.1 Pro on Vertex: input 2.00 → 4.00, cache 0.20 → 0.40 (from the multiplier), output 12.00 → 18.00 (given).
        var pro = new ModelPricing
        {
            InputPerMillion = 2.00m, CachedInputPerMillion = 0.20m, OutputPerMillion = 12.00m,
            LongContextThresholdTokens = 200_000, LongContextInputPerMillion = 4.00m, LongContextOutputPerMillion = 18.00m,
        };
        Assert.Equal(((150_000 * 4.00m) + (100_000 * 0.40m) + (1000 * 18.00m)) / 1_000_000m, pro.Calculate(250_000, 100_000, 1000));

        // Without a long context output rate, output uses the regular rate; the cache write rate comes from the input multiplier.
        var partial = new ModelPricing
        {
            InputPerMillion = 0.12m, CacheWriteInputPerMillion = 0.15m, OutputPerMillion = 0.60m,
            LongContextThresholdTokens = 272_000, LongContextInputPerMillion = 0.24m,
        };
        Assert.Equal(((280_000 * 0.24m) + (20_000 * 0.30m) + (1000 * 0.60m)) / 1_000_000m, partial.Calculate(300_000, 0, 1000, 20_000));

        // The multiplier does not use a rounded quotient: 0.15 × 0.50 / 0.30 is exactly 0.25 (the quotient 1.666… would leave a rounding remainder).
        var periodic = new ModelPricing
        {
            InputPerMillion = 0.30m, CacheWriteInputPerMillion = 0.15m, LongContextThresholdTokens = 10, LongContextInputPerMillion = 0.50m,
        };
        Assert.Equal(0.25m, periodic.Calculate(1_000_000, 0, 0, 1_000_000));

        // Without any cache rate, a cache read is charged as fresh long context input (the same as in short context).
        var noCache = new ModelPricing { InputPerMillion = 1m, OutputPerMillion = 2m, LongContextThresholdTokens = 10, LongContextInputPerMillion = 3m };
        Assert.Equal(((20 * 3m) + (2 * 2m)) / 1_000_000m, noCache.Calculate(20, 5, 2));
    }

    [Fact]
    public void Without_a_threshold_pricing_is_unchanged()
    {
        var plain = new ModelPricing { InputPerMillion = 0.12m, CachedInputPerMillion = 0.012m, OutputPerMillion = 0.60m };
        Assert.Equal(((900_000 * 0.12m) + (100_000 * 0.012m) + (1000 * 0.60m)) / 1_000_000m, plain.Calculate(1_000_000, 100_000, 1000));
        Assert.False(plain.IsLongContext(long.MaxValue));
    }

    [Fact]
    public void Breakdown_by_kind_above_the_threshold_changes_text_rates_but_not_audio_rates()
    {
        var pricing = new ModelPricing
        {
            InputPerMillion = 1m, OutputPerMillion = 4m, AudioInputPerMillion = 10m, AudioOutputPerMillion = 20m,
            LongContextThresholdTokens = 1000, LongContextInputPerMillion = 2m, LongContextOutputPerMillion = 6m,
        };
        var usage = new UsageDetails
        {
            InputTokenCount = 1500, InputAudioTokenCount = 500, InputTextTokenCount = 1000, OutputTokenCount = 300, OutputAudioTokenCount = 100,
        };

        Assert.Equal(((1000 * 2m) + (500 * 10m) + (200 * 6m) + (100 * 20m)) / 1_000_000m, pricing.Calculate(usage));
    }

    [Fact]
    public void Threshold_and_rates_are_validated_at_startup()
    {
        var options = CatalogTests.Config();
        options.Models["sol"].Pricing = new() { InputPerMillion = 2.4m, OutputPerMillion = 12m, LongContextInputPerMillion = 4.8m };
        options.Embeddings["e"] = new() { Provider = "azure", Model = "text-embedding-3-large", Pricing = new() { InputPerMillion = 0.13m, LongContextThresholdTokens = 0 } };

        options.Models["stary"].Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 2m, LongContextThresholdTokens = 200_000, LongContextCachedInputPerMillion = 0.2m };

        var error = Assert.Throws<InvalidOperationException>(() => ZiarnoCatalog.Build(options, ["AzureOpenAI", "OpenAI", "Ollama"])).Message;

        Assert.Contains("Models:sol:Pricing: LongContext… rates without LongContextThresholdTokens", error, StringComparison.Ordinal);
        Assert.Contains("Models:stary:Pricing: LongContextThresholdTokens without LongContextInputPerMillion or LongContextOutputPerMillion", error, StringComparison.Ordinal);
        Assert.Contains("Embeddings:e:Pricing:LongContextThresholdTokens must be positive", error, StringComparison.Ordinal);
    }
}

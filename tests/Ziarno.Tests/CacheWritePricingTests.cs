using Microsoft.Extensions.AI;
using Ziarno.Anthropic;

namespace Ziarno.Tests;

/// <summary>
/// Price of a prompt cache write: Anthropic charges a write at 1.25 × input (5-minute cache), not at the regular input price.
/// Usage from the Anthropic parser (no model) gives a cost based on three input prices.
/// </summary>
public sealed class CacheWritePricingTests
{
    private static readonly ModelPricing Haiku = new()
    {
        InputPerMillion = 0.10m, CachedInputPerMillion = 0.01m, CacheWriteInputPerMillion = 0.125m, OutputPerMillion = 0.50m,
    };

    [Fact]
    public void Cache_write_and_read_use_their_own_prices_and_the_rest_is_input()
    {
        // Anthropic: 2000 regular input, 2000 cache read, 6000 cache write, 100 output.
        var usage = AnthropicParser.Usage(input: 2000, cacheRead: 2000, cacheWrite: 6000, output: 100);

        Assert.Equal(10_000, usage.InputTokenCount);
        Assert.Equal(6000, ModelPricing.CacheWriteTokens(usage));
        Assert.Equal((2000 * 0.10m + 2000 * 0.01m + 6000 * 0.125m + 100 * 0.50m) / 1_000_000m, Haiku.Calculate(usage));

        // Without a write price, a write counts as regular input; the three-argument overload has no write.
        var legacy = new ModelPricing { InputPerMillion = 0.10m, CachedInputPerMillion = 0.01m, OutputPerMillion = 0.50m };
        Assert.Equal((8000 * 0.10m + 2000 * 0.01m + 100 * 0.50m) / 1_000_000m, legacy.Calculate(usage));
        Assert.Equal(legacy.Calculate(10_000, 2000, 100), Haiku.Calculate(10_000, 2000, 100));
    }

    [Fact]
    public void Write_above_the_input_is_clamped_and_missing_usage_is_zero()
    {
        Assert.Equal((1000 * 0.01m + 0 * 0.125m) / 1_000_000m, Haiku.Calculate(1000, 1000, 0, 500)); // the cache read already took the whole input
        Assert.Equal(0, Haiku.Calculate((UsageDetails?)null));
        Assert.Equal(0, ModelPricing.CacheWriteTokens(new UsageDetails { InputTokenCount = 100 }));
    }
}

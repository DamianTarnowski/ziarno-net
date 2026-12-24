namespace Ziarno.Tests;

/// <summary>Catalog prices of the newer models, with regional rates and the cache write charge that starts on 2027-01-12.</summary>
public sealed class NewModelPricingTests
{
    [Fact]
    public void Regional_rates_and_the_cache_write_charge_from_12_January()
    {
        Assert.True(KnownModelPricing.TryGet("OpenAI", "gpt-6.3-astra", out var astra));
        Assert.Equal((8m, 0.40m, 40m), (astra.Pricing.InputPerMillion, astra.Pricing.CachedInputPerMillion, astra.Pricing.OutputPerMillion));
        Assert.True(KnownModelPricing.TryGet("OpenAI", "gpt-6.2-sol", out _));

        Assert.True(KnownModelPricing.TryGet("Vertex", "gemini-4-neon", "eu", out var neon));
        Assert.Equal((3.3m, 0.165m, 16.5m), (neon.Pricing.InputPerMillion, neon.Pricing.CachedInputPerMillion, neon.Pricing.OutputPerMillion));
        Assert.Null(neon.Pricing.CacheWriteInputPerMillion);
        var january = Assert.Single(neon.Pricing.Changes!);
        Assert.Equal(new DateTimeOffset(2027, 1, 12, 0, 0, 0, TimeSpan.Zero), january.EffectiveFrom);
        Assert.Equal(4.125m, january.CacheWriteInputPerMillion);

        Assert.True(KnownModelPricing.TryGet("GeminiApi", "gemini-helium", out var helium));
        Assert.Equal((1.5m, 0.075m, 7.5m), (helium.Pricing.InputPerMillion, helium.Pricing.CachedInputPerMillion, helium.Pricing.OutputPerMillion));

        // Without a confirmed rate there is still no pricing, not the global price.
        Assert.False(KnownModelPricing.TryGet("GeminiApi", "gemini-helium", "eu", out _));
        Assert.False(KnownModelPricing.TryGet("Vertex", "gemini-3.8-flash", "eu", out _));
        Assert.False(KnownModelPricing.TryGet("Vertex", "gemini-4-neon", "us", out _));
    }
}

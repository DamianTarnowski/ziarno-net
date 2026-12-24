using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Ziarno.Tests;

/// <summary>
/// A price that applies from a given date (<see cref="ModelPricing.Changes"/>): the end of the introductory price of Gemini 4 Carbon on
/// Vertex (USD 2.00 / 0.10 / 10.00 per million until 2026-11-30, then 4.00 / 0.20 / 20.00). Covers the date boundary, inheritance of the
/// remaining rates, validation and binding from appsettings.
/// </summary>
public sealed class ModelPricingChangesTests
{
    private static readonly DateTimeOffset Increase = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static ModelPricing Carbon() => new()
    {
        InputPerMillion = 2.00m, CachedInputPerMillion = 0.10m, OutputPerMillion = 10.00m, BatchMultiplier = 0.5m,
        LongContextThresholdTokens = 200_000, LongContextInputPerMillion = 4.00m, LongContextOutputPerMillion = 15.00m,
        Changes = [new() { EffectiveFrom = Increase, InputPerMillion = 4.00m, CachedInputPerMillion = 0.20m, OutputPerMillion = 20.00m }],
    };

    [Fact]
    public void Date_boundary_of_a_price_increase()
    {
        var pricing = Carbon();
        var usage = new UsageDetails { InputTokenCount = 100_000, CachedInputTokenCount = 50_000, OutputTokenCount = 10_000 };

        var before = pricing.At(Increase.AddTicks(-1));
        var after = pricing.At(Increase);
        Assert.Null(before.Changes); // snapshot of the price before the change: its Calculate does not depend on the current date
        Assert.Equal((50_000 * 2.00m + 50_000 * 0.10m + 10_000 * 10.00m) / 1_000_000m, before.Calculate(usage));
        Assert.Equal((50_000 * 4.00m + 50_000 * 0.20m + 10_000 * 20.00m) / 1_000_000m, after.Calculate(usage));

        // The same instant in another time zone (December 1, 01:00 in Warsaw = December 1, 00:00 UTC) already has the new price.
        Assert.Same(after, pricing.At(new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.FromHours(1))));
        Assert.Same(before, pricing.At(new DateTimeOffset(2026, 12, 1, 0, 59, 59, TimeSpan.FromHours(1))));

        // The base long context carries over to the new price (LongContext… rates from the base, threshold 200,000).
        var longCall = new UsageDetails { InputTokenCount = 300_000, OutputTokenCount = 1_000 };
        Assert.Equal((300_000 * 4.00m + 1_000 * 15.00m) / 1_000_000m, after.Calculate(longCall));

        // Rates that the entry does not give carry over from the base pricing (batch, long context).
        Assert.Equal(0.5m, after.BatchRate);
        Assert.Equal(200_000, after.LongContextThresholdTokens);
        Assert.Equal(after.Calculate(usage) * 0.5m, after.CalculateBatch(usage));

        // Without changes the pricing returns itself.
        var plain = new ModelPricing { InputPerMillion = 1m, OutputPerMillion = 2m };
        Assert.Same(plain, plain.At(Increase));
    }

    [Fact]
    public void Calculate_without_a_date_uses_the_price_at_the_current_time()
    {
        // A change dated in the past applies immediately; one dated in the distant future does not apply yet.
        var past = new ModelPricing
        {
            InputPerMillion = 1m, OutputPerMillion = 1m,
            Changes = [new() { EffectiveFrom = DateTimeOffset.UtcNow.AddDays(-1), InputPerMillion = 3m, OutputPerMillion = 3m }],
        };
        var future = new ModelPricing
        {
            InputPerMillion = 1m, OutputPerMillion = 1m,
            Changes = [new() { EffectiveFrom = DateTimeOffset.UtcNow.AddYears(50), InputPerMillion = 3m, OutputPerMillion = 3m }],
        };

        Assert.Equal(6m, past.Calculate(1_000_000, 0, 1_000_000));
        Assert.Equal(2m, future.Calculate(1_000_000, 0, 1_000_000));
    }

    [Fact]
    public void Validation_of_pricing_changes()
    {
        var pricing = new ModelPricing
        {
            InputPerMillion = 2m, OutputPerMillion = 10m,
            Changes =
            [
                new() { EffectiveFrom = Increase, InputPerMillion = 4m, OutputPerMillion = 20m },
                new() { EffectiveFrom = Increase.AddDays(-1), InputPerMillion = 5m, OutputPerMillion = 25m },
                new() { InputPerMillion = 6m, OutputPerMillion = 30m },
                new() { EffectiveFrom = Increase.AddDays(30), InputPerMillion = -1m, OutputPerMillion = 30m, Changes = [new()] },
            ],
        };
        var errors = new List<string>();
        pricing.Validate("Models:carbon:Pricing", errors);

        Assert.Contains(errors, e => e.StartsWith("Models:carbon:Pricing:Changes:1:EffectiveFrom", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Models:carbon:Pricing:Changes:2: missing EffectiveFrom", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Models:carbon:Pricing:Changes:3: a pricing change cannot", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Models:carbon:Pricing:Changes:3: pricing rates must not be negative", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Contains("Changes:0", StringComparison.Ordinal));
    }

    [Fact]
    public void Binding_from_appsettings()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ziarno:Models:carbon:Provider"] = "vertex",
            ["Ziarno:Models:carbon:Model"] = "gemini-4-carbon",
            ["Ziarno:Models:carbon:Pricing:InputPerMillion"] = "2.0",
            ["Ziarno:Models:carbon:Pricing:CachedInputPerMillion"] = "0.1",
            ["Ziarno:Models:carbon:Pricing:OutputPerMillion"] = "10.0",
            ["Ziarno:Models:carbon:Pricing:Changes:0:EffectiveFrom"] = "2026-12-01T00:00:00Z",
            ["Ziarno:Models:carbon:Pricing:Changes:0:InputPerMillion"] = "4.0",
            ["Ziarno:Models:carbon:Pricing:Changes:0:CachedInputPerMillion"] = "0.2",
            ["Ziarno:Models:carbon:Pricing:Changes:0:OutputPerMillion"] = "20.0",
        }).Build();
        var services = new ServiceCollection();
        services.AddOptions<ZiarnoOptions>().Bind(configuration.GetSection(ZiarnoOptions.SectionName));
        using var provider = services.BuildServiceProvider();

        var pricing = provider.GetRequiredService<IOptions<ZiarnoOptions>>().Value.Models["carbon"].Pricing!;
        var change = Assert.Single(pricing.Changes!);
        Assert.Equal(Increase, change.EffectiveFrom);
        Assert.Equal(20.0m, pricing.At(Increase).OutputPerMillion);
        Assert.Equal(10.0m, pricing.At(Increase.AddSeconds(-1)).OutputPerMillion);
    }
}

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Google;

namespace Ziarno.Tests;

/// <summary>Startup warning when the price in the configuration is a copy of the provider's price from before an announced change.</summary>
public sealed class PricingDriftTests
{
    private static ZiarnoOptions Options(ModelPricing? pricing, string model = "gemini-3.8-flash", string? location = null, bool local = false)
    {
        var provider = new ProviderOptions { Type = "Vertex" };
        if (location is not null)
        {
            provider.Settings["Location"] = location;
        }

        return new() { Providers = { ["p"] = provider }, Models = { ["fast"] = new() { Provider = "p", Model = model, Local = local, Pricing = pricing } } };
    }

    private static ModelPricing Old(params ModelPricing[] changes) => new()
    {
        InputPerMillion = 0.75m, CachedInputPerMillion = 0.075m, OutputPerMillion = 3.75m, Changes = changes.Length == 0 ? null : [.. changes],
    };

    private static DateTimeOffset Day(int year, int month, int day) => new(year, month, day, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The global price copied to a model that runs in the EU makes the cost about 9% too low.</summary>
    [Fact]
    public void Global_price_at_a_model_in_the_EU_gives_a_warning_with_both_rates()
    {
        Assert.True(KnownModelPricing.TryGet("Vertex", "gemini-4-hydrogen", out var global));
        Assert.True(KnownModelPricing.TryGet("Vertex", "gemini-4-hydrogen", "eu", out var eu));

        var warning = Assert.Single(PricingDrift.Warnings(Options(global.Pricing, "gemini-4-hydrogen", location: "eu"), Day(2026, 12, 24)));

        Assert.Contains("runs in the region eu, and Pricing in the configuration has the global rate: InputPerMillion 1.5 → 1.65", warning, StringComparison.Ordinal);
        Assert.Empty(PricingDrift.Warnings(Options(eu.Pricing, "gemini-4-hydrogen", location: "eu"), Day(2026, 12, 24)));
        Assert.Empty(PricingDrift.Warnings(Options(global.Pricing, "gemini-4-hydrogen"), Day(2026, 12, 24)));
    }

    /// <summary>The name of an Azure deployment usually has the region in it („-eu”), and the residency is read from it.</summary>
    [Fact]
    public void Global_price_at_an_Azure_deployment_with_the_region_in_its_name_gives_a_warning()
    {
        Assert.True(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-sol", out var global));
        Assert.True(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-sol-eu", out var eu));
        static ZiarnoOptions Azure(ModelPricing pricing) => new()
        {
            Providers = { ["p"] = new() { Type = "AzureOpenAI" } },
            Models = { ["sol"] = new() { Provider = "p", Model = "gpt-6.1-sol-eu", Pricing = pricing } },
        };

        var warning = Assert.Single(PricingDrift.Warnings(Azure(global.Pricing), Day(2026, 12, 24)));

        Assert.Contains("runs in the region eu, and Pricing in the configuration has the global rate", warning, StringComparison.Ordinal);
        Assert.Empty(PricingDrift.Warnings(Azure(eu.Pricing), Day(2026, 12, 24)));
    }

    [Fact]
    public void Old_price_without_a_change_entry_gives_the_date_and_the_new_rates()
    {
        var before = Assert.Single(PricingDrift.Warnings(Options(Old()), Day(2026, 12, 23)));
        Assert.Contains("'fast' (gemini-3.8-flash): the provider changes the price on 2027-01-01", before, StringComparison.Ordinal);
        Assert.Contains("InputPerMillion 0.75 → 1.5, CachedInputPerMillion 0.075 → 0.15, OutputPerMillion 3.75 → 7.5.", before, StringComparison.Ordinal);
        Assert.Contains("the provider changed the price on 2027-01-01", Assert.Single(PricingDrift.Warnings(Options(Old()), Day(2027, 1, 1))), StringComparison.Ordinal);
        Assert.Empty(PricingDrift.Warnings(Options(Old()), Day(2026, 10, 1)));
    }

    [Fact]
    public void Entry_with_the_provider_date_removes_the_warning_and_an_incomplete_one_shows_the_missing_rate()
    {
        Assert.Empty(PricingDrift.Warnings(Options(Old(new ModelPricing { EffectiveFrom = Day(2027, 1, 1), InputPerMillion = 1.5m, CachedInputPerMillion = 0.15m, OutputPerMillion = 7.5m })), Day(2026, 12, 23)));
        var partial = Assert.Single(PricingDrift.Warnings(Options(Old(new ModelPricing { EffectiveFrom = Day(2027, 1, 1), InputPerMillion = 1.5m, OutputPerMillion = 7.5m })), Day(2026, 12, 23)));
        Assert.Contains("old rate: CachedInputPerMillion 0.075 → 0.15.", partial, StringComparison.Ordinal);
    }

    [Fact]
    public void No_warning_for_a_custom_new_regional_or_local_price_and_without_pricing()
    {
        var now = Day(2026, 12, 23);
        Assert.Empty(PricingDrift.Warnings(Options(new() { InputPerMillion = 0.60m, OutputPerMillion = 3.00m }), now));
        Assert.Empty(PricingDrift.Warnings(Options(new() { InputPerMillion = 0.75m, OutputPerMillion = 3.00m }), now));
        Assert.Empty(PricingDrift.Warnings(Options(new() { InputPerMillion = 1.50m, CachedInputPerMillion = 0.15m, OutputPerMillion = 7.50m }), now));
        Assert.Empty(PricingDrift.Warnings(Options(new() { Currency = "PLN", InputPerMillion = 0.75m, OutputPerMillion = 3.75m }), now));
        Assert.Empty(PricingDrift.Warnings(Options(Old(), location: "europe-west4"), now));
        Assert.Empty(PricingDrift.Warnings(Options(Old(), local: true), now));
        Assert.Empty(PricingDrift.Warnings(Options(null), now));
    }

    /// <summary>Google starts charging cache writes in Gemini 4 on 2027-01-12: a copied price does not have this rate, so it would lower the cost.</summary>
    [Fact]
    public void New_rate_missing_from_the_configuration_is_reported_too()
    {
        Assert.True(KnownModelPricing.TryGet("Vertex", "gemini-4-neon", out var neon));
        var copy = new ModelPricing { InputPerMillion = neon.Pricing.InputPerMillion, CachedInputPerMillion = neon.Pricing.CachedInputPerMillion, OutputPerMillion = neon.Pricing.OutputPerMillion };
        var warning = Assert.Single(PricingDrift.Warnings(Options(copy, "gemini-4-neon"), Day(2026, 12, 23)));
        Assert.Contains("on 2027-01-12", warning, StringComparison.Ordinal);
        Assert.Contains("CacheWriteInputPerMillion none → ", warning, StringComparison.Ordinal);
        copy.CacheWriteInputPerMillion = 0;   // an explicit zero is the same old rate
        Assert.Single(PricingDrift.Warnings(Options(copy, "gemini-4-neon"), Day(2026, 12, 23)));
        Assert.Empty(PricingDrift.Warnings(Options(neon.Pricing, "gemini-4-neon"), Day(2026, 12, 23)));
    }

    /// <summary>From the configuration to the log: without this test, correct warning code might never be called.</summary>
    [Fact]
    public void Application_start_logs_the_warning_once()
    {
        var logs = new WarningLog();
        var services = new ServiceCollection().AddLogging(b => b.AddProvider(logs));
        services.AddZiarno(o =>
        {
            o.Providers["gemini"] = new() { Type = "GeminiApi", ApiKey = "test-key" };
            o.Models["old"] = new() { Provider = "gemini", Model = "gemini-3.8-flash", Pricing = Old() };
            o.Models["custom"] = new() { Provider = "gemini", Model = "gemini-3.8-flash", Pricing = new() { InputPerMillion = 0.60m, OutputPerMillion = 3m } };
            o.Tasks["default"] = new() { Model = "old", Fallback = ["custom"] };
        }).AddGoogle();
        using var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<IZiarno>();

        Assert.Contains("'old' (gemini-3.8-flash)", Assert.Single(logs.Messages, m => m.Contains("Pricing in the configuration has the old rate", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    internal sealed class WarningLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Messages.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}

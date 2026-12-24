using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.OpenAI;
using Ziarno.Ollama;
using Ziarno.Pipeline;

namespace Ziarno.Tests;

public sealed class CatalogTests
{
    private static readonly string[] Types = ["AzureOpenAI", "OpenAI", "Ollama"];

    internal static ZiarnoOptions Config() => new()
    {
        Providers =
        {
            ["azure"] = new() { Type = "AzureOpenAI", Endpoint = "https://example.openai.azure.com", ApiKey = "klucz" },
            ["mac"] = new() { Type = "Ollama", Endpoint = "http://mac:11434" },
        },
        Models =
        {
            ["sol"] = new()
            {
                Provider = "azure", Model = "gpt-6.1-sol-eu", Reasoning = "low", MinReasoning = "low",
                Pricing = new() { InputPerMillion = 2.2m, CachedInputPerMillion = 0.22m, OutputPerMillion = 11m },
            },
            ["stary"] = new() { Provider = "azure", Model = "gpt-6-sol" },
            ["gemma"] = new() { Provider = "mac", Model = "gemma4:26b", Local = true },
        },
        Tasks =
        {
            ["default"] = new() { Model = "sol", Fallback = ["stary"] },
            ["prywatne"] = new() { Model = "gemma", Sensitive = true },
            ["ocr"] = new() { Model = "sol", Reasoning = "medium", MaxOutputTokens = 8000, Instructions = "Odczytuj faktury." },
        },
        RetiredModels = { ["gpt-6-sol"] = "gpt-6.1-sol-eu" },
    };

    [Fact]
    public void Valid_configuration_builds_routes_with_fallback_models()
    {
        var catalog = ZiarnoCatalog.Build(Config(), Types);
        var route = catalog.GetTask("default");

        Assert.Equal(["sol", "stary"], route.Candidates.Select(c => c.ModelAlias));
        Assert.Equal("gpt-6.1-sol-eu", route.Primary.ModelId);
        Assert.Equal(ReasoningEffort.Low, route.Primary.Reasoning);
        Assert.Equal(ReasoningEffort.Low, route.Primary.MinReasoning);
    }

    [Fact]
    public void Task_settings_override_model_settings()
    {
        var route = ZiarnoCatalog.Build(Config(), Types).GetTask("ocr");

        Assert.Equal(ReasoningEffort.Medium, route.Primary.Reasoning);
        Assert.Equal(8000, route.Primary.MaxOutputTokens);
        Assert.Equal("Odczytuj faktury.", route.Primary.Instructions);
    }

    [Fact]
    public void Retired_model_is_replaced_with_a_warning()
    {
        var catalog = ZiarnoCatalog.Build(Config(), Types);

        Assert.Equal("gpt-6.1-sol-eu", catalog.GetTask("default").Candidates[1].ModelId);
        Assert.Contains(catalog.Warnings, w => w.Contains("gpt-6-sol", StringComparison.Ordinal));
    }

    [Fact]
    public void Sensitive_task_with_a_cloud_model_fails_validation()
    {
        var options = Config();
        options.Tasks["prywatne"].Fallback.Add("sol");

        var errors = ZiarnoCatalog.Validate(options, Types);

        Assert.Contains(errors, e => e.Contains("prywatne", StringComparison.Ordinal) && e.Contains("Sensitive", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => ZiarnoCatalog.Build(options, Types));
    }

    [Fact]
    public void Unknown_task_throws_with_a_list_of_available_ones()
    {
        var catalog = ZiarnoCatalog.Build(Config(), Types);

        var error = Assert.Throws<InvalidOperationException>(() => catalog.GetTask("ocrr"));

        Assert.Contains("ocrr", error.Message, StringComparison.Ordinal);
        Assert.Contains("default, ocr, prywatne", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_alone_of_an_unused_provider_from_shared_secrets_does_not_block_startup()
    {
        var options = Config();
        options.Providers["anthropic"] = new() { ApiKey = "klucz" };

        Assert.Empty(ZiarnoCatalog.Validate(options, Types));

        options.Models["claude"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5" };
        Assert.Contains(ZiarnoCatalog.Validate(options, Types), e => e.Contains("anthropic", StringComparison.Ordinal) && e.Contains("Type", StringComparison.Ordinal));
    }

    [Fact]
    public void Validation_collects_all_errors_at_once()
    {
        var options = Config();
        options.Providers["azure"].Type = "Bedrock";
        options.Models["sol"].Reasoning = "bardzo-duzo";
        options.Tasks["default"].Fallback.Add("nie-ma");

        var errors = ZiarnoCatalog.Validate(options, Types);

        Assert.Contains(errors, e => e.Contains("Bedrock", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("bardzo-duzo", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("nie-ma", StringComparison.Ordinal));
    }

    [Fact]
    public void Reasoning_below_the_model_minimum_is_raised_and_the_call_options_stay_untouched()
    {
        var route = ZiarnoCatalog.Build(Config(), Types).GetTask("default").Primary;
        var callOptions = new ChatOptions().WithReasoning(ReasoningEffort.None);

        var applied = ModelDefaultsChatClient.Apply(callOptions, route);

        Assert.Equal(ReasoningEffort.Low, applied.Reasoning!.Effort);
        Assert.Equal("gpt-6.1-sol-eu", applied.ModelId);
        Assert.Equal(ReasoningEffort.None, callOptions.Reasoning!.Effort);
        Assert.Null(callOptions.ModelId);
    }

    [Fact]
    public void Task_instructions_come_before_call_instructions()
    {
        var route = ZiarnoCatalog.Build(Config(), Types).GetTask("ocr").Primary;

        var applied = ModelDefaultsChatClient.Apply(new ChatOptions { Instructions = "Zwróć JSON." }, route);

        Assert.StartsWith("Odczytuj faktury.", applied.Instructions, StringComparison.Ordinal);
        Assert.EndsWith("Zwróć JSON.", applied.Instructions, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("none", ReasoningEffort.None)]
    [InlineData("LOW", ReasoningEffort.Low)]
    [InlineData("xhigh", ReasoningEffort.ExtraHigh)]
    [InlineData("max", ReasoningEffort.ExtraHigh)]
    public void Reasoning_levels_from_configuration(string value, ReasoningEffort expected)
    {
        Assert.True(ReasoningLevels.TryParse(value, out var effort));
        Assert.Equal(expected, effort);
    }

    [Fact]
    public void Cost_counts_cache_separately()
    {
        var pricing = new ModelPricing { InputPerMillion = 2.2m, CachedInputPerMillion = 0.22m, OutputPerMillion = 11m };

        // 600k fresh × 2.2 + 400k cached × 0.22 + 100k output × 11 (per million).
        Assert.Equal(2.508m, pricing.Calculate(1_000_000, 400_000, 100_000));
    }

    [Fact]
    public void DI_registers_clients_by_task_key_and_rejects_typos()
    {
        using var services = new ServiceCollection()
            .AddZiarno(o => Copy(Config(), o))
            .AddOpenAI()
            .AddOllama()
            .Services.BuildServiceProvider();

        var ai = services.GetRequiredService<IZiarno>();
        Assert.True(ai.Route("prywatne").Primary.Local);
        Assert.NotNull(services.GetRequiredKeyedService<IChatClient>("ocr"));
        Assert.NotNull(services.GetRequiredService<IChatClient>());
        Assert.Throws<InvalidOperationException>(() => services.GetRequiredKeyedService<IChatClient>("ocrr"));
    }

    [Fact]
    public void DI_without_an_API_key_ends_with_a_configuration_error()
    {
        var options = Config();
        options.Providers["azure"].ApiKey = null;
        using var services = new ServiceCollection()
            .AddZiarno(o => Copy(options, o))
            .AddOpenAI()
            .AddOllama()
            .Services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IZiarno>());
        Assert.Contains("ApiKey", error.Message, StringComparison.Ordinal);
    }

    internal static void Copy(ZiarnoOptions source, ZiarnoOptions target)
    {
        foreach (var (key, value) in source.Providers)
        {
            target.Providers[key] = value;
        }

        foreach (var (key, value) in source.Models)
        {
            target.Models[key] = value;
        }

        foreach (var (key, value) in source.Tasks)
        {
            target.Tasks[key] = value;
        }

        foreach (var (key, value) in source.RetiredModels)
        {
            target.RetiredModels[key] = value;
        }
    }

    [Theory]
    [InlineData(0, 1000, 30_000, "Tools:MaxRounds")]
    [InlineData(10, 1000, -1, "Retry:MaxDelayMs")]
    [InlineData(10, -1, 30_000, "Retry:BaseDelayMs")]
    public void Global_loop_and_retry_limits_are_checked_at_startup(int rounds, int baseDelay, int maxDelay, string expected)
    {
        var options = Config();
        Assert.Empty(ZiarnoCatalog.Validate(options, Types));

        options.Tools.MaxRounds = rounds;
        options.Retry.BaseDelayMs = baseDelay;
        options.Retry.MaxDelayMs = maxDelay;

        Assert.Contains(expected, Assert.Single(ZiarnoCatalog.Validate(options, Types)), StringComparison.Ordinal);
    }
}

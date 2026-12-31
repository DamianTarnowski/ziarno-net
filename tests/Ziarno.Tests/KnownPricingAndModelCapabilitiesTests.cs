using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Built-in model price catalog (<see cref="KnownModelPricing"/> and <see cref="ZiarnoOptions.UseKnownPricing"/>), the public
/// model capability profile (<see cref="ModelCapabilityProfile"/>, <see cref="IZiarno.GetModelCapabilities"/>,
/// <see cref="IZiarno.TryGetModelCapabilities"/>) and the rejection of <c>Local: true</c> for Ollama Cloud models and endpoints.
/// </summary>
public sealed class KnownPricingAndModelCapabilitiesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Rates read from the Azure Retail Prices API in December 2026: input, cached, cache write, output, then the same for a long context.</summary>
    [Theory]
    [InlineData("gpt-6.2-sol", "2 0.1 2.5 10 4 0.2 5 15")]
    [InlineData("gpt-6.2-sol-eu", "2.4 0.12 3 12 4.8 0.24 6 18")]
    [InlineData("gpt-6.1-terra", "1 0.05 1.25 5 2 0.1 2.5 7.5")]
    [InlineData("gpt-6.1-terra-eu", "1.2 0.06 1.5 6 2.4 0.12 3 9")]
    [InlineData("gpt-6-astra", "10 1 12.5 50 20 2 25 75")]
    [InlineData("gpt-6-astra-eu", "12 1.2 15 60 24 2.4 30 90")]
    [InlineData("gpt-6.2-astra", "8 0.4 10 40 16 0.8 20 60")]
    [InlineData("gpt-6.2-astra-eu", "9.6 0.48 12 48 19.2 0.96 24 72")]
    [InlineData("gpt-6.3-astra-eu", "9.6 0.48 12 48 19.2 0.96 24 72")]
    public void Azure_has_prices_of_the_newer_GPT_6_models(string deployment, string expected)
    {
        Assert.True(KnownModelPricing.TryGet("AzureOpenAI", deployment, out var entry));
        var p = entry.Pricing;
        decimal?[] rates =
        [
            p.InputPerMillion, p.CachedInputPerMillion, p.CacheWriteInputPerMillion, p.OutputPerMillion,
            p.LongContextInputPerMillion, p.LongContextCachedInputPerMillion, p.LongContextCacheWriteInputPerMillion, p.LongContextOutputPerMillion,
        ];
        Assert.Equal(expected, string.Join(' ', rates.Select(r => r?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Equal(deployment.EndsWith("-eu", StringComparison.Ordinal) ? "eu" : null, entry.Residency);
        Assert.Equal(272_000, p.LongContextThresholdTokens);
    }

    [Fact]
    public void KnownModelPricing_returns_verified_rates_and_independent_copies_and_fails_closed_for_unverified_regions()
    {
        var all = KnownModelPricing.All();
        Assert.True(all.Count >= 26);

        foreach (var item in all)
        {
            var errors = new List<string>();
            item.Pricing.Validate($"{item.ProviderType}:{item.ModelId}", errors);
            Assert.Empty(errors);
            Assert.True(item.VerifiedAt >= new DateOnly(2026, 11, 1));
            Assert.False(string.IsNullOrWhiteSpace(item.Source));
        }

        // OpenAI Global vs Azure Data Zone EU (-eu and explicit eu residency), a snapshot date before -eu, and the ISO date format
        Assert.True(KnownModelPricing.TryGet("OpenAI", "gpt-6.1-sol-2026-11-06", out var solOpenAi));
        Assert.Equal("OpenAI", solOpenAi.ProviderType);
        Assert.Equal(2.00m, solOpenAi.Pricing.InputPerMillion);
        Assert.Equal(10.00m, solOpenAi.Pricing.OutputPerMillion);
        Assert.Equal(272_000, solOpenAi.Pricing.LongContextThresholdTokens);

        Assert.True(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-sol-20261106-eu", out var solAzureEu));
        Assert.Equal("AzureOpenAI", solAzureEu.ProviderType);
        Assert.Equal("eu", solAzureEu.Residency);
        Assert.Equal(2.40m, solAzureEu.Pricing.InputPerMillion);
        Assert.Equal(12.00m, solAzureEu.Pricing.OutputPerMillion);

        Assert.True(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-sol", "eu", out var solAzureByResidency));
        Assert.Equal(2.40m, solAzureByResidency.Pricing.InputPerMillion);

        Assert.True(KnownModelPricing.TryGet("AzureOpenAI", "text-embedding-3-large", "eu", out var embAzureEu));
        Assert.Equal(0.143m, embAzureEu.Pricing.InputPerMillion);

        // Claude Opus 5.5
        Assert.True(KnownModelPricing.TryGet("Anthropic", "claude-opus-5-5", out var opus55));
        Assert.Equal(4.00m, opus55.Pricing.InputPerMillion);
        Assert.Equal(20.00m, opus55.Pricing.OutputPerMillion);
        Assert.Equal(2.0m, opus55.Pricing.FastRate);

        // Fail closed for unverified, contradictory or multi-region residency
        Assert.False(KnownModelPricing.TryGet("OpenAI", "gpt-6.1-sol-eu", out _));
        Assert.False(KnownModelPricing.TryGet("OpenAI", "gpt-6.1-sol", "eu", out _));
        Assert.False(KnownModelPricing.TryGet("OpenAI", "gpt-6.1-sol", "us", out _));
        Assert.False(KnownModelPricing.TryGet("Anthropic", "claude-haiku-5-5", "us", out _));
        Assert.False(KnownModelPricing.TryGet("Vertex", "gemini-4-carbon", "eu", out _));
        Assert.False(KnownModelPricing.TryGet("Vertex", "gemini-4-carbon", "us", out _));
        Assert.False(KnownModelPricing.TryGet("Vertex", "gemini-4-carbon", "europe-west4", out _));
        Assert.False(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-sol", "us", out _));
        Assert.False(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-sol", "polandcentral", out _));
        Assert.False(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-sol", "eu,us", out _));
        Assert.False(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-sol-eu", "us", out _));
        Assert.False(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-sol-eu", "global", out _));
        Assert.False(KnownModelPricing.TryGet("AzureOpenAI", "gpt-6.1-terra", "us", out _));
        Assert.False(KnownModelPricing.TryGet("Ollama", "gemma4:26b", out _));
        Assert.False(KnownModelPricing.TryGet("", "gpt-6.1-sol", out _));

        // Normalization of paths, Vertex versions (@... with a space before @) and snapshot dates (-YYYYMMDD), with GeminiApi behavior preserved
        Assert.True(KnownModelPricing.TryGet("Anthropic", "publishers/anthropic/models/claude-haiku-5-5-20261110", out var haiku));
        Assert.Equal(0.10m, haiku.Pricing.InputPerMillion);
        Assert.Equal(100_000, haiku.Pricing.LongContextThresholdTokens);

        Assert.True(KnownModelPricing.TryGet("GeminiApi", "models/gemini-4-carbon @20261111", out var carbon));
        Assert.Equal("GeminiApi", carbon.ProviderType);
        Assert.Equal(2.00m, carbon.Pricing.At(new DateTimeOffset(2026, 11, 30, 23, 59, 59, TimeSpan.Zero)).InputPerMillion);
        Assert.Equal(4.00m, carbon.Pricing.At(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)).InputPerMillion);

        Assert.True(KnownModelPricing.TryGet("Vertex", "gemini-3.8-flash", "global", out var flash));
        Assert.Equal("Vertex", flash.ProviderType);
        Assert.Equal(0.75m, flash.Pricing.At(new DateTimeOffset(2026, 12, 31, 23, 59, 59, TimeSpan.Zero)).InputPerMillion);
        Assert.Equal(1.50m, flash.Pricing.At(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)).InputPerMillion);

        Assert.True(KnownModelPricing.TryGet("GeminiApi", "gemini-3.8-flash-tts", out var speech));
        Assert.Equal((0.50m, 9.00m), (speech.Pricing.InputPerMillion, speech.Pricing.AudioOutputPerMillion));
        var speechIn2027 = speech.Pricing.At(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal((1.00m, 18.00m), (speechIn2027.InputPerMillion, speechIn2027.AudioOutputPerMillion));

        // Mutation isolation: changing the returned ModelPricing and its Changes does not affect later catalog reads.
        flash.Pricing.InputPerMillion = 999m;
        flash.Pricing.Changes![0].InputPerMillion = 888m;
        Assert.True(KnownModelPricing.TryGet("Vertex", "gemini-3.8-flash", out var flashFresh));
        Assert.Equal(0.75m, flashFresh.Pricing.InputPerMillion);
        Assert.Equal(1.50m, flashFresh.Pricing.Changes![0].InputPerMillion);
    }

    [Fact]
    public async Task UseKnownPricing_fills_chat_embeddings_speech_and_realtime_without_overriding_explicit_local_or_regional_Vertex_pricing()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZiarno(o =>
        {
            o.UseKnownPricing = true;
            o.RetiredModels["claude-fable-5-1"] = "claude-fable-5-2";
            o.Providers["openai"] = new ProviderOptions { Type = OpenAIProvider.OpenAIType, ApiKey = "k" };
            o.Providers["anthropic"] = new ProviderOptions { Type = AnthropicProvider.Type, ApiKey = "k" };
            o.Providers["vertex-global"] = new ProviderOptions { Type = GoogleProvider.VertexType, Settings = { ["Location"] = "global" } };
            o.Providers["vertex-eu"] = new ProviderOptions { Type = GoogleProvider.VertexType, Settings = { ["Location"] = "eu" } };

            o.Models["sol-auto"] = new ModelOptions { Provider = "openai", Model = "gpt-6.1-sol" };
            o.Models["sol-custom"] = new ModelOptions
            {
                Provider = "openai",
                Model = "gpt-6.1-sol",
                Pricing = new ModelPricing { InputPerMillion = 9.99m, OutputPerMillion = 19.99m },
            };
            o.Models["fable-retired"] = new ModelOptions { Provider = "anthropic", Model = "claude-fable-5-1" };
            o.Models["local-model"] = new ModelOptions { Provider = "openai", Model = "gpt-6.1-sol", Local = true };
            o.Models["carbon-global"] = new ModelOptions { Provider = "vertex-global", Model = "gemini-4-carbon" };
            o.Models["carbon-eu"] = new ModelOptions { Provider = "vertex-eu", Model = "gemini-4-carbon" };
            o.Models["transcribe"] = new ModelOptions { Provider = "openai", Model = "gpt-live-transcribe" };
            o.Models["rt-voice"] = new ModelOptions
            {
                Provider = "openai",
                Model = "gpt-realtime-2.1",
                Pricing = new ModelPricing { AudioInputPerMillion = 32m, AudioOutputPerMillion = 64m },
            };

            o.Tasks["auto"] = new TaskOptions { Model = "sol-auto" };
            o.Tasks["custom"] = new TaskOptions { Model = "sol-custom" };
            o.Tasks["fable"] = new TaskOptions { Model = "fable-retired" };
            o.Tasks["local"] = new TaskOptions { Model = "local-model" };
            o.Tasks["carbon-global"] = new TaskOptions { Model = "carbon-global" };
            o.Tasks["carbon-eu"] = new TaskOptions { Model = "carbon-eu" };

            o.Embeddings["auto-emb"] = new EmbeddingModelOptions { Provider = "openai", Model = "text-embedding-3-large" };
            o.Embeddings["vertex-eu-emb"] = new EmbeddingModelOptions { Provider = "vertex-eu", Model = "gemini-embedding-2" };
            o.Speech.SpeechToText["stt"] = new SpeechToTextTaskOptions { Model = "transcribe" };
            o.Realtime.Tasks["voice"] = new RealtimeTaskOptions
            {
                Model = "rt-voice",
                MaxSessionCost = 1.0m,
                Transcription = new RealtimeTranscriptionOptions { Model = "transcribe" },
            };
        });
        services.AddSingleton<IZiarnoProvider>(new StubChatProvider(
            [OpenAIProvider.OpenAIType, AnthropicProvider.Type, GoogleProvider.VertexType]));

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        // Automatic pricing works in Route, DescribeRoute, SpeechRoute, RealtimeRoute (MaxSessionCost validation passed with catalog prices) and Embeddings.
        Assert.Equal(2.00m, ai.Route("auto").Primary.Pricing!.InputPerMillion);
        Assert.True(ai.DescribeRoute("auto").Primary.HasPricing);
        Assert.Equal(9.99m, ai.Route("custom").Primary.Pricing!.InputPerMillion);
        Assert.Equal(8.00m, ai.Route("fable").Primary.Pricing!.InputPerMillion);
        Assert.Null(ai.Route("local").Primary.Pricing);

        // Vertex Location=global gets the global pricing; Vertex Location=eu (although the model has Residency=null) stays null, fail closed.
        Assert.NotNull(ai.Route("carbon-global").Primary.Pricing);
        Assert.Null(ai.Route("carbon-eu").Primary.Pricing);

        // Speech and realtime transcription use the catalog
        Assert.Equal(0.017m, ai.SpeechToTextRoute("stt").Primary.Pricing!.AudioInputPerMinute);
        Assert.Equal(0.017m, ai.RealtimeRoute("voice").Primary.TranscriptionPricing!.AudioInputPerMinute);

        // End-to-end cost calculation in chat and embeddings
        using var scope = UsageScope.Begin();
        await ai.Chat("auto").GetResponseAsync("test", cancellationToken: Ct);
        await ai.Embeddings("auto-emb").GenerateAsync(["tekst"], cancellationToken: Ct);
        await ai.Embeddings("vertex-eu-emb").GenerateAsync(["tekst"], cancellationToken: Ct);

        Assert.Equal(3, scope.Records.Count);
        Assert.Equal(0.012m, scope.Records[0].Cost);   // 1000*2/1M + 1000*10/1M
        Assert.Equal(0.00013m, scope.Records[1].Cost); // 1000 * 0.13/1M
        Assert.Null(scope.Records[2].Cost);            // vertex-eu: fail closed

        // By default UseKnownPricing = false, so no pricing is assigned.
        var defaultOptions = new ZiarnoOptions
        {
            Providers = { ["openai"] = new ProviderOptions { Type = OpenAIProvider.OpenAIType, ApiKey = "k" } },
            Models = { ["sol"] = new ModelOptions { Provider = "openai", Model = "gpt-6.1-sol" } },
            Tasks = { ["t"] = new TaskOptions { Model = "sol" } },
        };
        var defaultCatalog = ZiarnoCatalog.Build(defaultOptions, [OpenAIProvider.OpenAIType]);
        Assert.Null(defaultCatalog.GetTask("t").Primary.Pricing);
    }

    [Fact]
    public void GetModelCapabilities_reflects_the_rules_of_all_providers_and_does_not_fabricate_profiles_for_non_chat_models()
    {
        var beforeDec = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        var afterDec = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));

        using var spBefore = BuildCapabilitiesHost(beforeDec);
        using var spAfter = BuildCapabilitiesHost(afterDec);
        var aiBefore = spBefore.GetRequiredService<IZiarno>();
        var aiAfter = spAfter.GetRequiredService<IZiarno>();

        // Anthropic: claude-fable-5-1 (retired -> claude-fable-5-2), SupportsCustomSampling = false, MinReasoning = Low
        var fable = aiBefore.GetModelCapabilities("fable");
        Assert.NotNull(fable);
        Assert.Equal(AnthropicProvider.Type, fable.ProviderType);
        Assert.Equal("claude-fable-5-2", fable.ModelId);
        Assert.True(fable.SupportsReasoning);
        Assert.True(fable.SupportsRefusalFallback);
        Assert.True(fable.SupportsMaxEffort);
        Assert.True(fable.SupportsExtraHighEffort);
        Assert.False(fable.SupportsMinimalThinking);
        Assert.Equal(ReasoningEffort.Low, fable.MinReasoning);
        Assert.True(fable.SupportsFastSpeed);
        Assert.False(fable.RequiresFastSpeedBeta);
        Assert.True(fable.SupportsPreservedThinking);
        Assert.True(fable.RejectsForcedToolChoice);
        Assert.True(fable.SupportsDynamicWebSearch);
        Assert.True(fable.SupportsStrictTools);
        Assert.False(fable.SupportsCustomSampling); // the Anthropic API rejects temperature/top_p/top_k
        Assert.True(fable.SupportsBatch);
        Assert.True(fable.SupportsTokenCounting);
        Assert.Contains("dynamicWebSearch=True", fable.Describe(), StringComparison.Ordinal);

        // Anthropic Haiku 5.5 allows thinking to be turned off (ThinkingCanBeDisabled == true)
        var haiku55 = aiBefore.GetModelCapabilities("haiku55")!;
        Assert.True(haiku55.SupportsMinimalThinking);
        Assert.Null(haiku55.MinReasoning);
        Assert.False(haiku55.SupportsCustomSampling);

        // Anthropic with white space around the name and Settings:RefusalFallback = false
        var anthropicNoFallback = new AnthropicProvider().GetChatModelCapabilities(
            new ProviderOptions { Type = AnthropicProvider.Type, Settings = { ["RefusalFallback"] = "false" } },
            "  claude-fable-5-2  ");
        Assert.NotNull(anthropicNoFallback);
        Assert.False(anthropicNoFallback.SupportsRefusalFallback);
        Assert.True(anthropicNoFallback.SupportsFastSpeed);

        // The Opus 4.8 beta expires on 2026-12-01
        var opus48Before = aiBefore.GetModelCapabilities("opus48")!;
        Assert.True(opus48Before.SupportsFastSpeed);
        Assert.True(opus48Before.RequiresFastSpeedBeta);
        var opus48After = aiAfter.GetModelCapabilities("opus48")!;
        Assert.False(opus48After.SupportsFastSpeed);
        Assert.False(opus48After.RequiresFastSpeedBeta);

        // Sonnet 4.5 (NoEffort): no reasoning and no minimal thinking
        var sonnet45 = aiBefore.GetModelCapabilities("sonnet45")!;
        Assert.False(sonnet45.SupportsReasoning);
        Assert.False(sonnet45.SupportsMinimalThinking);
        Assert.Null(sonnet45.MinReasoning);

        // Custom settings (FastModeModels, PreservedThinkingModels, StrictTools=false, PromptCaching=false)
        var customFast = aiBefore.GetModelCapabilities("custom-claude")!;
        Assert.True(customFast.SupportsFastSpeed);
        Assert.True(customFast.SupportsPreservedThinking);
        Assert.False(customFast.SupportsStrictTools);
        Assert.False(customFast.SupportsPromptCaching);

        // OpenAI vs AzureOpenAI vs non-chat models
        var solAzure = aiBefore.GetModelCapabilities("sol-eu")!;
        Assert.Equal(OpenAIProvider.AzureType, solAzure.ProviderType);
        Assert.Equal(ReasoningEffort.Low, solAzure.MinReasoning);
        Assert.False(solAzure.SupportsMinimalThinking);
        Assert.False(solAzure.SupportsTokenCounting);
        Assert.False(solAzure.SupportsBatch);

        var lunaOpenAi = aiBefore.GetModelCapabilities("luna")!;
        Assert.Null(lunaOpenAi.MinReasoning);
        Assert.True(lunaOpenAi.SupportsMinimalThinking);
        Assert.True(lunaOpenAi.SupportsTokenCounting);
        Assert.True(lunaOpenAi.SupportsBatch);

        Assert.Null(aiBefore.GetModelCapabilities("speech-only"));
        Assert.Null(aiBefore.GetModelCapabilities("omni-mod"));
        Assert.Null(aiBefore.GetModelCapabilities("gpt-img"));
        Assert.Null(aiBefore.GetModelCapabilities("gpt-stt"));
        Assert.False(aiBefore.TryGetModelCapabilities("omni-mod", out _));

        // OpenAICompatible: Settings:Reasoning = None -> SupportsMinimalThinking = false
        var compat = aiBefore.GetModelCapabilities("compat")!;
        Assert.False(compat.SupportsStrictTools);
        Assert.True(compat.SupportsReasoning);
        var compatNoReason = aiBefore.GetModelCapabilities("compat-no-reason")!;
        Assert.True(compatNoReason.SupportsStrictTools);
        Assert.False(compatNoReason.SupportsReasoning);
        Assert.False(compatNoReason.SupportsMinimalThinking);
        Assert.False(compatNoReason.SupportsExtraHighEffort);

        // Google Vertex and GeminiApi: gemini-2.5-flash, 3.6-flash, 4-carbon, 4-hydrogen; non-chat veo/tts -> null
        var flash25 = aiBefore.GetModelCapabilities("flash25")!;
        Assert.Equal(GoogleProvider.GeminiApiType, flash25.ProviderType);
        Assert.True(flash25.SupportsMinimalThinking);
        Assert.True(flash25.SupportsExtraHighEffort);
        Assert.Null(flash25.MinReasoning);

        var flash36 = aiBefore.GetModelCapabilities("flash36")!;
        Assert.True(flash36.SupportsMinimalThinking);
        Assert.Null(flash36.MinReasoning);
        Assert.True(flash36.SupportsCustomSampling);

        var carbon = aiBefore.GetModelCapabilities("carbon")!;
        Assert.False(carbon.SupportsMinimalThinking);
        Assert.Equal(ReasoningEffort.Low, carbon.MinReasoning);
        Assert.False(carbon.SupportsCustomSampling);

        var hydrogen = aiBefore.GetModelCapabilities("hydrogen")!;
        Assert.True(hydrogen.SupportsExtraHighEffort);
        Assert.False(hydrogen.SupportsCustomSampling);

        Assert.Null(aiBefore.GetModelCapabilities("veo"));
        Assert.Null(aiBefore.GetModelCapabilities("gemini-tts"));

        // Ollama chat vs Piper (non-chat), and an unknown provider type
        Assert.NotNull(aiBefore.GetModelCapabilities("gemma"));
        Assert.Null(aiBefore.GetModelCapabilities("piper"));
        Assert.Null(new OpenAIProvider().GetChatModelCapabilities(new ProviderOptions { Type = "Unknown" }, "gpt-6.1-sol"));
        Assert.Null(new AnthropicProvider().GetChatModelCapabilities(new ProviderOptions { Type = "Unknown" }, "claude-sonnet-5-5"));
        Assert.Null(new GoogleProvider(new DummyHttpFactory()).GetChatModelCapabilities(new ProviderOptions { Type = "Unknown" }, "gemini-4-carbon"));
        Assert.Null(new OllamaProvider().GetChatModelCapabilities(new ProviderOptions { Type = "Unknown" }, "gemma4:26b"));

        // Unknown alias: GetModelCapabilities throws, TryGetModelCapabilities returns false without try/catch
        Assert.Throws<InvalidOperationException>(() => aiBefore.GetModelCapabilities("nieistniejacy"));
        Assert.Throws<ArgumentNullException>(() => aiBefore.GetModelCapabilities(null!));
        Assert.False(aiBefore.TryGetModelCapabilities("nieistniejacy", out var missing));
        Assert.Null(missing);
        Assert.True(aiBefore.TryGetModelCapabilities("FABLE", out var found));
        Assert.Equal("claude-fable-5-2", found.ModelId);
    }

    [Fact]
    public void Compliance_blocks_Ollama_Cloud_also_for_OpenAICompatible_and_the_ollama_com_endpoint_even_in_Relaxed_mode()
    {
        Assert.True(ComplianceRules.IsOllamaCloudModel("gemma4:cloud"));
        Assert.True(ComplianceRules.IsOllamaCloudModel("qwen3:32b-cloud"));
        Assert.True(ComplianceRules.IsOllamaCloudModel("qwen3:cloud-preview"));
        Assert.True(ComplianceRules.IsOllamaCloudModel("deepseek-v3.2-cloud:latest"));
        Assert.True(ComplianceRules.IsOllamaCloudModel("ollama.com/library/deepseek-v3.2:CLOUD@sha256:123456"));
        Assert.False(ComplianceRules.IsOllamaCloudModel("gemma4:26b"));
        Assert.False(ComplianceRules.IsOllamaCloudModel("wordcloud:latest"));
        Assert.False(ComplianceRules.IsOllamaCloudModel(""));
        Assert.False(ComplianceRules.IsOllamaCloudModel(null));

        // Ollama :cloud, RetiredModels -> :cloud, OpenAICompatible /v1 with :cloud, and direct https://ollama.com (without the :cloud suffix)
        var badOptions = new ZiarnoOptions
        {
            Compliance = new ComplianceOptions { Mode = ComplianceMode.Relaxed, RelaxSensitive = true },
            RetiredModels = { ["alias-old"] = "deepseek-v3.2:cloud" },
            Providers =
            {
                ["mac"] = new ProviderOptions { Type = OllamaProvider.Type, Endpoint = "http://localhost:11434" },
                ["ollama-remote"] = new ProviderOptions { Type = OllamaProvider.Type, Endpoint = "https://ollama.com" },
                ["compat-ollama"] = new ProviderOptions { Type = OpenAICompatibleProvider.Type, Endpoint = "http://localhost:11434/v1" },
                ["compat-remote"] = new ProviderOptions { Type = OpenAICompatibleProvider.Type, Endpoint = "https://api.ollama.com/v1" },
            },
            Models =
            {
                ["m1"] = new ModelOptions { Provider = "mac", Model = "qwen3:32b-cloud", Local = true },
                ["m2"] = new ModelOptions { Provider = "mac", Model = "alias-old", Local = true },
                ["m3"] = new ModelOptions { Provider = "ollama-remote", Model = "gpt-oss:120b", Local = true },
                ["m4"] = new ModelOptions { Provider = "compat-ollama", Model = "qwen3:cloud", Local = true },
                ["m5"] = new ModelOptions { Provider = "compat-remote", Model = "gpt-oss:120b", Local = true },
            },
            Embeddings =
            {
                ["e1"] = new EmbeddingModelOptions { Provider = "mac", Model = "bge:cloud@sha256:abcdef", Local = true },
                ["e2"] = new EmbeddingModelOptions { Provider = "ollama-remote", Model = "bge-m3", Local = true },
            },
            Tasks = { ["t"] = new TaskOptions { Model = "m1" } },
        };
        var relaxed = new ZiarnoCompliance.Resolution(Strict: false, RelaxSensitive: true, "test-relaxed");
        var errors = ZiarnoCatalog.Validate(badOptions, [OllamaProvider.Type, OpenAICompatibleProvider.Type], relaxed);
        Assert.Contains(errors, e => e.Contains("Models:m1", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Models:m2", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Models:m3", StringComparison.Ordinal) && e.Contains("ollama.com", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Models:m4", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Models:m5", StringComparison.Ordinal) && e.Contains("api.ollama.com", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Embeddings:e1", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Embeddings:e2", StringComparison.Ordinal));

        // Allowed: Local = false for Ollama Cloud, and Local = true for local models without :cloud
        var okOptions = new ZiarnoOptions
        {
            Providers =
            {
                ["mac"] = new ProviderOptions { Type = OllamaProvider.Type, Endpoint = "http://localhost:11434" },
                ["ollama-remote"] = new ProviderOptions { Type = OllamaProvider.Type, Endpoint = "https://ollama.com" },
            },
            Models =
            {
                ["cloud-ok"] = new ModelOptions { Provider = "mac", Model = "qwen3:32b-cloud", Local = false },
                ["remote-ok"] = new ModelOptions { Provider = "ollama-remote", Model = "gpt-oss:120b", Local = false },
                ["local-ok"] = new ModelOptions { Provider = "mac", Model = "wordcloud:latest", Local = true },
            },
            Tasks =
            {
                ["pub"] = new TaskOptions { Model = "cloud-ok", Fallback = ["remote-ok"] },
                ["priv"] = new TaskOptions { Model = "local-ok", Sensitive = true },
            },
        };
        Assert.Empty(ZiarnoCatalog.Validate(okOptions, [OllamaProvider.Type]));
    }

    private static ServiceProvider BuildCapabilitiesHost(TimeProvider timeProvider)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(timeProvider);
        services.AddZiarno(o =>
        {
            o.FailOnMissingCredentials = false;
            o.RetiredModels["claude-fable-5-1"] = "claude-fable-5-2";
            o.Providers["anthropic"] = new ProviderOptions { Type = AnthropicProvider.Type, ApiKey = "k" };
            o.Providers["anthropic-custom"] = new ProviderOptions
            {
                Type = AnthropicProvider.Type,
                ApiKey = "k",
                Settings =
                {
                    ["FastModeModels"] = "claude-custom-x",
                    ["PreservedThinkingModels"] = "claude-custom-x",
                    ["StrictTools"] = "false",
                    ["PromptCaching"] = "false",
                },
            };
            o.Providers["openai"] = new ProviderOptions { Type = OpenAIProvider.OpenAIType, ApiKey = "k" };
            o.Providers["azure"] = new ProviderOptions { Type = OpenAIProvider.AzureType, Endpoint = "https://example.openai.azure.com", ApiKey = "k" };
            o.Providers["speech"] = new ProviderOptions { Type = OpenAIProvider.AzureSpeechType, Settings = { ["Region"] = "swedencentral" }, ApiKey = "k" };
            o.Providers["compat"] = new ProviderOptions { Type = OpenAICompatibleProvider.Type, Endpoint = "https://compat.example/v1", ApiKey = "k" };
            o.Providers["compat-no-reason"] = new ProviderOptions
            {
                Type = OpenAICompatibleProvider.Type,
                Endpoint = "https://compat.example/v1",
                ApiKey = "k",
                Settings = { ["StrictTools"] = "true", ["Reasoning"] = "None" },
            };
            o.Providers["vertex"] = new ProviderOptions { Type = GoogleProvider.VertexType, Settings = { ["ProjectId"] = "p" } };
            o.Providers["gemini"] = new ProviderOptions { Type = GoogleProvider.GeminiApiType, ApiKey = "k" };
            o.Providers["ollama"] = new ProviderOptions { Type = OllamaProvider.Type, Endpoint = "http://localhost:11434" };
            o.Providers["piper"] = new ProviderOptions { Type = OllamaProvider.PiperType, Endpoint = "http://localhost:11436" };

            o.Models["fable"] = new ModelOptions { Provider = "anthropic", Model = "claude-fable-5-1" };
            o.Models["haiku55"] = new ModelOptions { Provider = "anthropic", Model = "claude-haiku-5-5" };
            o.Models["opus48"] = new ModelOptions { Provider = "anthropic", Model = "claude-opus-4-8" };
            o.Models["sonnet45"] = new ModelOptions { Provider = "anthropic", Model = "claude-sonnet-4-5" };
            o.Models["custom-claude"] = new ModelOptions { Provider = "anthropic-custom", Model = "claude-custom-x" };
            o.Models["sol-eu"] = new ModelOptions { Provider = "azure", Model = "gpt-6.1-sol-eu" };
            o.Models["luna"] = new ModelOptions { Provider = "openai", Model = "gpt-6-luna" };
            o.Models["speech-only"] = new ModelOptions { Provider = "speech", Model = "pl-PL-ZofiaNeural" };
            o.Models["omni-mod"] = new ModelOptions { Provider = "openai", Model = "omni-moderation-latest" };
            o.Models["gpt-img"] = new ModelOptions { Provider = "openai", Model = "gpt-image-2.6-flare" };
            o.Models["gpt-stt"] = new ModelOptions { Provider = "openai", Model = "gpt-live-transcribe" };
            o.Models["compat"] = new ModelOptions { Provider = "compat", Model = "qwen/qwen3" };
            o.Models["compat-no-reason"] = new ModelOptions { Provider = "compat-no-reason", Model = "qwen/qwen3" };
            o.Models["flash25"] = new ModelOptions { Provider = "gemini", Model = "gemini-2.5-flash" };
            o.Models["flash36"] = new ModelOptions { Provider = "vertex", Model = "gemini-3.6-flash" };
            o.Models["carbon"] = new ModelOptions { Provider = "vertex", Model = "gemini-4-carbon" };
            o.Models["hydrogen"] = new ModelOptions { Provider = "vertex", Model = "gemini-4-hydrogen" };
            o.Models["veo"] = new ModelOptions { Provider = "vertex", Model = "veo-3.1-lite-generate-001" };
            o.Models["gemini-tts"] = new ModelOptions { Provider = "vertex", Model = "gemini-3.8-flash-lite-tts" };
            o.Models["gemma"] = new ModelOptions { Provider = "ollama", Model = "gemma4:26b", Local = true };
            o.Models["piper"] = new ModelOptions { Provider = "piper", Model = "pl_PL-gosia", Local = true };
        }).AddAnthropic().AddOpenAI().AddGoogle().AddOllama();
        return services.BuildServiceProvider();
    }

    private sealed class DummyHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubChatProvider(string[] types) : IZiarnoProvider
    {
        public IReadOnlyCollection<string> Types => types;
        public bool SupportsSpeechToText(ProviderOptions options) => true;
        public bool SupportsRealtime(ProviderOptions options) => true;
        public IChatClient CreateChatClient(ProviderContext context) => new FakeChat();
        public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ProviderContext context, EmbeddingRoute route) => new FakeEmbeddings();

        private sealed class FakeChat : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
                {
                    Usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 1000 },
                });

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }

        private sealed class FakeEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
        {
            public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
                IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
                Task.FromResult(new GeneratedEmbeddings<Embedding<float>>([new Embedding<float>(new[] { 1f, 0f })])
                {
                    Usage = new UsageDetails { InputTokenCount = 1000 },
                });

            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }
    }
}

using System.Net;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// <see cref="UsageTokenSource.UnitBilled"/>, <see cref="UsageScope.GetBreakdown"/> with <see cref="UsageCostBreakdown"/>, and
/// metadata-only diagnostics of the effective route: <see cref="IZiarno.DescribeRoute"/> /
/// <see cref="ZiarnoExtensions.TryDescribeRoute"/>.
/// </summary>
public sealed class UsageBreakdownAndRouteDiagnosticsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Speech_STT_Image_Video_and_Moderation_distinguish_UnitBilled_Provider_and_fail_closed_Unknown()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZiarno(o =>
        {
            o.Providers["stub"] = new ProviderOptions { Type = "MediaStub" };
            o.Models["tts-chars"] = new ModelOptions
            {
                Provider = "stub",
                Model = "tts-chars",
                Pricing = new ModelPricing { CharactersPerMillion = 15m },
            };
            o.Models["tts-tokens"] = new ModelOptions
            {
                Provider = "stub",
                Model = "tts-tokens",
                Pricing = new ModelPricing { InputPerMillion = 1m, AudioOutputPerMillion = 10m },
            };
            o.Models["tts-tokens-missing"] = new ModelOptions
            {
                Provider = "stub",
                Model = "tts-tokens-missing",
                Pricing = new ModelPricing { InputPerMillion = 1m, AudioOutputPerMillion = 10m },
            };
            o.Models["stt-duration"] = new ModelOptions
            {
                Provider = "stub",
                Model = "stt-duration",
                Pricing = new ModelPricing { AudioInputPerMinute = 0.006m },
            };
            o.Models["stt-tokens-missing"] = new ModelOptions
            {
                Provider = "stub",
                Model = "stt-tokens-missing",
                Pricing = new ModelPricing { AudioInputPerMillion = 6m, OutputPerMillion = 10m },
            };
            o.Models["img-unit"] = new ModelOptions
            {
                Provider = "stub",
                Model = "img-unit",
                Pricing = new ModelPricing { PerImage = 0.04m },
            };
            o.Models["img-tokens"] = new ModelOptions
            {
                Provider = "stub",
                Model = "img-tokens",
                Pricing = new ModelPricing { InputPerMillion = 5m, ImageOutputPerMillion = 30m },
            };
            o.Models["img-tokens-missing"] = new ModelOptions
            {
                Provider = "stub",
                Model = "img-tokens-missing",
                Pricing = new ModelPricing { InputPerMillion = 5m, ImageOutputPerMillion = 30m },
            };
            o.Models["vid-unit"] = new ModelOptions
            {
                Provider = "stub",
                Model = "vid-unit",
                Pricing = new ModelPricing { VideoPerSecond = 0.05m },
            };
            o.Models["vid-tokens-missing"] = new ModelOptions
            {
                Provider = "stub",
                Model = "vid-tokens-missing",
                Pricing = new ModelPricing { InputPerMillion = 1m, VideoOutputPerMillion = 20m },
            };
            o.Models["mod"] = new ModelOptions
            {
                Provider = "stub",
                Model = "omni-moderation-latest",
                Pricing = new ModelPricing { InputPerMillion = 0m, OutputPerMillion = 0m },
            };
            o.Speech.TextToSpeech["chars"] = new TextToSpeechTaskOptions { Model = "tts-chars" };
            o.Speech.TextToSpeech["tokens"] = new TextToSpeechTaskOptions { Model = "tts-tokens" };
            o.Speech.TextToSpeech["tokens-missing"] = new TextToSpeechTaskOptions { Model = "tts-tokens-missing" };
            o.Speech.SpeechToText["duration"] = new SpeechToTextTaskOptions { Model = "stt-duration" };
            o.Speech.SpeechToText["tokens-missing"] = new SpeechToTextTaskOptions { Model = "stt-tokens-missing" };
            o.Images.Tasks["unit"] = new ImageTaskOptions { Model = "img-unit" };
            o.Images.Tasks["tokens"] = new ImageTaskOptions { Model = "img-tokens" };
            o.Images.Tasks["tokens-missing"] = new ImageTaskOptions { Model = "img-tokens-missing" };
            o.Video.Tasks["unit"] = new VideoTaskOptions { Model = "vid-unit" };
            o.Video.Tasks["tokens-missing"] = new VideoTaskOptions { Model = "vid-tokens-missing" };
        });
        services.AddSingleton<IZiarnoProvider>(new MediaStubProvider());

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        using var scope = UsageScope.Begin();
#pragma warning disable MEAI001, ZIARNO021
        await ai.TextToSpeech("chars").GetAudioAsync("Cześć świecie", cancellationToken: Ct);
        await ai.TextToSpeech("tokens").GetAudioAsync("Cześć świecie", cancellationToken: Ct);
        await ai.TextToSpeech("tokens-missing").GetAudioAsync("Cześć świecie", cancellationToken: Ct);
        await using (var wav1 = new MemoryStream(FakeWavBytes()))
            await ai.SpeechToText("duration").GetTextAsync(wav1, cancellationToken: Ct);
        await using (var wav2 = new MemoryStream(FakeWavBytes()))
            await ai.SpeechToText("tokens-missing").GetTextAsync(wav2, cancellationToken: Ct);
        await ai.Images("unit").GenerateImagesAsync("kot", cancellationToken: Ct);
        await ai.Images("tokens").GenerateImagesAsync("pies", cancellationToken: Ct);
        await ai.Images("tokens-missing").GenerateImagesAsync("ryba", cancellationToken: Ct);
        await ai.Video("unit").GenerateVideoAsync(new VideoGenerationRequest("scena"), cancellationToken: Ct);
        await ai.Video("tokens-missing").GenerateVideoAsync(new VideoGenerationRequest("scena"), cancellationToken: Ct);
        await ai.ModerationModel("mod").ModerateAsync(["cześć"], Ct);
#pragma warning restore MEAI001, ZIARNO021

        Assert.Equal(11, scope.Records.Count);
        Assert.Equal(UsageTokenSource.UnitBilled, scope.Records[0].TokenSource); // tts-chars
        Assert.Equal(UsageTokenSource.Provider, scope.Records[1].TokenSource);   // tts-tokens
        Assert.Equal(UsageTokenSource.Unknown, scope.Records[2].TokenSource);    // tts-tokens-missing (fail-closed)
        Assert.Equal(UsageTokenSource.UnitBilled, scope.Records[3].TokenSource); // stt-duration
        Assert.Equal(UsageTokenSource.Unknown, scope.Records[4].TokenSource);    // stt-tokens-missing (fail-closed)
        Assert.Equal(UsageTokenSource.UnitBilled, scope.Records[5].TokenSource); // img-unit
        Assert.Equal(UsageTokenSource.Provider, scope.Records[6].TokenSource);   // img-tokens
        Assert.Equal(UsageTokenSource.Unknown, scope.Records[7].TokenSource);    // img-tokens-missing (fail-closed)
        Assert.Equal(UsageTokenSource.UnitBilled, scope.Records[8].TokenSource); // vid-unit
        Assert.Equal(UsageTokenSource.Unknown, scope.Records[9].TokenSource);    // vid-tokens-missing (fail-closed)
        Assert.Equal(UsageTokenSource.UnitBilled, scope.Records[10].TokenSource); // moderation

        var breakdown = scope.GetBreakdown();
        Assert.Equal(4, breakdown.UnknownSourceRecords);
        Assert.False(breakdown.AllTelemetryConfirmed);
        Assert.Equal(1, breakdown.AuxiliaryRecords); // moderation
        Assert.Equal(10, breakdown.AnswerRecords);
    }

    [Fact]
    public async Task UsageScope_GetBreakdown_and_FromRecords_agree_for_nested_chat_realtime_and_errors()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZiarno(o =>
        {
            o.Providers["fake"] = new ProviderOptions { Type = "FakeNested" };
            o.Models["main"] = new ModelOptions
            {
                Provider = "fake",
                Model = "main",
                Pricing = new ModelPricing { InputPerMillion = 1000m, OutputPerMillion = 2000m },
            };
            o.Models["helper"] = new ModelOptions
            {
                Provider = "fake",
                Model = "helper",
                Pricing = new ModelPricing { InputPerMillion = 100m, OutputPerMillion = 200m },
            };
            o.Tasks["chat"] = new TaskOptions { Model = "main" };
            o.Tasks["helper"] = new TaskOptions { Model = "helper" };
        });

        FakeNestedProvider? fake = null;
        fake = new FakeNestedProvider(async (modelId, ct) =>
        {
            if (modelId == "main")
            {
                using var innerScope = UsageScope.Begin();
                await fake!.Host!.Chat("helper").GetResponseAsync("klasyfikuj", cancellationToken: ct);
                var innerBreakdown = innerScope.GetBreakdown();
                Assert.Equal(1, innerBreakdown.AnswerRecords);
                Assert.Equal(0, innerBreakdown.AuxiliaryRecords);
                Assert.Equal(0.0003m, innerBreakdown.AnswerCost);
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok-" + modelId))
            {
                Usage = new UsageDetails { InputTokenCount = 1, OutputTokenCount = 1 },
            };
        });
        services.AddSingleton<IZiarnoProvider>(fake);

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();
        fake.Host = ai;

        using var scope = UsageScope.Begin();
        await ai.Chat("chat").GetResponseAsync("pytanie", cancellationToken: Ct);

        UsageScope.Record(new LlmUsageRecord
        {
            Task = "voice",
            Model = "gpt-transcribe",
            Provider = "openai",
            Operation = "realtime-transcription",
            TokenSource = UsageTokenSource.UnitBilled,
            Cost = 0.0000004m, // micro-dollars (< 1e-6) do not disappear in Describe()
            Currency = "USD",
            Timestamp = DateTimeOffset.UtcNow,
        });
        UsageScope.Record(new LlmUsageRecord
        {
            Task = "chat",
            Model = "backup",
            Provider = "fake",
            Operation = "abandoned",
            Success = false,
            Error = LlmErrorKind.Timeout,
            TokenSource = UsageTokenSource.Estimate,
            Cost = 0.0005m,
            Currency = "USD",
            Timestamp = DateTimeOffset.UtcNow,
        });
        // A failed attempt with Cost = null and a local failed attempt with Cost = 0m both go to FailedRecords.
        UsageScope.Record(Make("chat", false, null, null, UsageTokenSource.Estimate));
        UsageScope.Record(Make("rerank", false, 0m, null, UsageTokenSource.Unknown));

        var b = scope.GetBreakdown();
        var fromRecords = UsageCostBreakdown.FromRecords(scope.Records);

        // GetBreakdown() and FromRecords(scope.Records) agree, with value equality.
        Assert.Equal(b, fromRecords);
        Assert.Equal(b.GetHashCode(), fromRecords.GetHashCode());

        Assert.Equal(6, b.TotalRecords);
        Assert.Equal(4, b.BillableRecords);
        Assert.Equal(1, b.AnswerRecords);
        Assert.Equal(1, b.AbandonedRecords);
        Assert.Equal(2, b.AuxiliaryRecords); // nested chat + realtime-transcription
        Assert.Equal(2, b.FailedRecords);
        Assert.Equal(0.0030m, b.AnswerCost);
        Assert.Equal(0.0005m, b.AbandonedCost);
        Assert.Equal(0.0003004m, b.AuxiliaryCost);
        Assert.Equal(0.0038004m, b.TotalCost);
        Assert.Equal("USD", b.Currency);
        Assert.True(b.AllCostsKnown);
        Assert.False(b.AllTelemetryConfirmed);
        Assert.Contains("0.0003004", b.Describe(), StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, UsageCurrencyBreakdown>)b.ByCurrency).Clear());
    }

    [Fact]
    public void UsageCostBreakdown_FromRecords_fails_closed_for_an_empty_list_negative_costs_missing_price_and_multiple_currencies()
    {
        // Empty list: fail-closed, AllTelemetryConfirmed = false.
        var empty = UsageCostBreakdown.FromRecords([]);
        Assert.Equal(0, empty.TotalRecords);
        Assert.Equal(0, empty.BillableRecords);
        Assert.Equal(0m, empty.TotalCost);
        Assert.Null(empty.Currency);
        Assert.True(empty.AllCostsKnown);
        Assert.False(empty.AllTelemetryConfirmed);
        Assert.Empty(empty.ByCurrency);

        // Negative cost: fail-closed, UnknownCostRecords = 1, not subtracted from the sum.
        var negative = UsageCostBreakdown.FromRecords([
            Make("chat", true, 0.05m, "USD", UsageTokenSource.Provider),
            Make("chat", true, -0.05m, "USD", UsageTokenSource.Provider),
        ]);
        Assert.False(negative.AllCostsKnown);
        Assert.Equal(1, negative.UnknownCostRecords);
        Assert.Null(negative.AnswerCost);
        Assert.Null(negative.TotalCost);
        Assert.Equal(0.05m, negative.ByCurrency["USD"].KnownAnswerCost);

        // Missing price in an auxiliary call combined with another currency: HasMultipleCurrencies is detected and Describe() does not hide unknownCost.
        var multiWithUnknown = UsageCostBreakdown.FromRecords([
            Make("chat", true, 0.02m, "USD", UsageTokenSource.Provider),
            Make("abandoned", false, 0.05m, "eur", UsageTokenSource.Mixed),
            Make("rerank", true, null, "PLN", UsageTokenSource.UnitBilled),
            Make("chat", false, 0.002m, "USD", UsageTokenSource.Provider),
        ]);
        Assert.True(multiWithUnknown.HasMultipleCurrencies);
        Assert.Null(multiWithUnknown.Currency);
        Assert.Null(multiWithUnknown.TotalCost);
        Assert.Null(multiWithUnknown.AnswerCost);
        Assert.Null(multiWithUnknown.AbandonedCost);
        Assert.Null(multiWithUnknown.AuxiliaryCost);
        Assert.False(multiWithUnknown.AllCostsKnown);
        Assert.False(multiWithUnknown.AllTelemetryConfirmed);
        Assert.Equal(1, multiWithUnknown.UnknownCostRecords);
        Assert.Equal(0.02m, multiWithUnknown.ByCurrency["USD"].KnownAnswerCost);
        Assert.Equal(0.002m, multiWithUnknown.ByCurrency["USD"].KnownAbandonedCost);
        Assert.Equal(0.05m, multiWithUnknown.ByCurrency["EUR"].KnownAbandonedCost);
        var desc = multiWithUnknown.Describe();
        Assert.Contains("multi-currency", desc, StringComparison.Ordinal);
        Assert.Contains("unknownCost=1", desc, StringComparison.Ordinal);

        // Missing currency with a known amount: fail-closed.
        var noCurrency = UsageCostBreakdown.FromRecords([
            Make("chat", true, 0.10m, "   ", UsageTokenSource.Provider),
        ]);
        Assert.False(noCurrency.AllCostsKnown);
        Assert.Equal(1, noCurrency.UnattributedCurrencyRecords);
        Assert.Null(noCurrency.TotalCost);
        Assert.Null(noCurrency.AnswerCost);
        Assert.Null(noCurrency.Currency);

        Assert.Throws<ArgumentNullException>(() => UsageCostBreakdown.FromRecords(null!));
        Assert.Throws<ArgumentException>(() => UsageCostBreakdown.FromRecords([null!]));
    }

    [Fact]
    public void DescribeRoute_and_TryDescribeRoute_merge_settings_MinReasoning_clamping_and_the_DI_selector_without_secrets()
    {
        const string SecretApiKey = "sk-SUPER-SECRET-KEY-999999";
        const string SecretEndpoint = "https://internal-secret-host.local/v1?api_key=leak-me-not";
        const string SecretInstructions = "TAJNA-INSTRUKCJA-SYSTEMOWA";
        const string SecretNudge = "TAJNE-PONAGLENIE";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IToolSelector>(new StubToolSelector());
        services.AddZiarno(o =>
        {
            o.FailOnMissingCredentials = false;
            o.Compliance.Mode = ComplianceMode.Strict;
            o.Compliance.Residency = "eu";
            o.Retry.MaxRetries = 4;
            o.Retry.TimeoutRetriesWithFallback = 1;
            o.Retry.BaseDelayMs = 500;
            o.Retry.MaxDelayMs = 15_000;
            o.Retry.MaxRetryAfterSeconds = 45;
            o.Failover.BreakAfterFailures = 2;
            o.Failover.BreakSeconds = 120;
            o.Failover.MaxBreakSeconds = 60; // MaxBreakSeconds is raised to BreakSeconds
            o.Failover.OnContentFilter = true;
            o.Failover.HedgeMaxInputTokens = 12_000;
            o.Transport.KeepAliveSeconds = 20;
            o.Tools.MaxRounds = 8;
            o.Tools.Concurrent = true;
            o.Tools.DetailedErrors = true;
            o.Tools.PreselectAbove = 15;
            o.Tools.EmptyTurnNudge = SecretNudge;
            o.RetiredModels["gpt-old"] = "gpt-6.1-sol-eu";

            o.Providers["openai-eu"] = new ProviderOptions
            {
                Type = "OpenAI",
                ApiKey = SecretApiKey,
                Endpoint = SecretEndpoint,
                TimeoutSeconds = 90,
                Settings = { ["HeadersTimeoutSeconds"] = "45", ["StreamIdleTimeoutSeconds"] = "180", ["StrictTools"] = "false" },
            };
            o.Providers["anthropic-eu"] = new ProviderOptions
            {
                Type = "Anthropic",
                ApiKey = SecretApiKey,
            };
            o.Providers["local-ollama"] = new ProviderOptions
            {
                Type = "Ollama",
                Endpoint = "http://localhost:11434",
            };
            o.Providers["compat-missing"] = new ProviderOptions
            {
                Type = "OpenAICompatible",
                Endpoint = "https://compat.example/v1",
            };

            o.Models["primary"] = new ModelOptions
            {
                Provider = "openai-eu",
                Model = "gpt-old",
                Residency = " eu ",
                Reasoning = "none",
                MinReasoning = "low", // the effective reasoning is raised to Low
                Pricing = new ModelPricing { InputPerMillion = 0.5m, OutputPerMillion = 2m, Currency = "USD" },
            };
            o.Models["claude"] = new ModelOptions
            {
                Provider = "anthropic-eu",
                Model = "claude-sonnet-5-5",
                Residency = "eu",
            };
            o.Models["fallback-local"] = new ModelOptions
            {
                Provider = "local-ollama",
                Model = "gemma4:26b",
                Local = true,
            };
            o.Models["unconfigured-compat"] = new ModelOptions
            {
                Provider = "compat-missing",
                Model = "custom-v1",
                Residency = "eu",
            };

            o.Tasks["summary"] = new TaskOptions
            {
                Model = "fallback-local",
                MaxRetries = 1,
            };
            o.Tasks["main"] = new TaskOptions
            {
                Model = "primary",
                Fallback = ["claude", "fallback-local", "unconfigured-compat"],
                Instructions = SecretInstructions,
                Reasoning = "none", // below MinReasoning="low" of the primary model
                Verbosity = "low",
                ReasoningContext = "current_turn",
                Temperature = 0.2f,
                TimeoutSeconds = 120,
                RoundTimeoutSeconds = 40,
                MaxRetries = 3,
                MaxToolRounds = 6,
                MaxToolCalls = 24,
                MaxWriteCalls = 3,
                ToolErrors = ToolErrorMode.Fail,
                FailOnParallelToolCalls = true,
                HedgeAfterSeconds = 2.5,
                CheckTimeoutSeconds = 55,
                Compaction = new CompactionOptions
                {
                    SummaryTask = "summary",
                    ThresholdTokens = 20_000,
                },
            };
            o.Tasks["single"] = new TaskOptions
            {
                Model = "primary",
                Fallback = ["unconfigured-compat"],
                HeadersTimeoutSeconds = 33,
                HedgeAfterSeconds = 3.0,
                StrictTools = true,
                EmptyTurnNudge = "",
                ToolPreselection = false,
                StopOnBillingFailure = true,
            };
            o.Tasks["all-missing"] = new TaskOptions
            {
                Model = "unconfigured-compat",
                Residency = "eu",
            };
        });
        services.AddSingleton<IZiarnoProvider>(new StubMetadataProvider(["OpenAI", "Anthropic", "OpenAICompatible"], requireApiKey: true));
        services.AddSingleton<IZiarnoProvider>(new StubMetadataProvider(["Ollama"], requireApiKey: false));

        using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        Assert.False(ai.TryDescribeRoute("nieistniejace", out var missing));
        Assert.Null(missing);

        Assert.True(ai.TryDescribeRoute("MAIN", out var main));
        Assert.NotNull(main);
        Assert.Equal(main, ai.DescribeRoute("main")); // value equality
        Assert.Equal(main.GetHashCode(), ai.DescribeRoute("main").GetHashCode());
        Assert.Throws<NotSupportedException>(() => ((IList<EffectiveModelRoute>)main.Candidates).Clear()); // immutable

        Assert.Equal("main", main.Task);
        Assert.Equal(ComplianceMode.Strict, main.ComplianceMode);
        Assert.Equal("eu", main.Residency);
        Assert.Equal(3, main.ConfiguredCandidateCount);
        Assert.Equal(4, main.Candidates.Count);
        Assert.Equal(3, main.MaxRetries);
        Assert.Equal(1, main.TimeoutRetriesWithFallback);
        Assert.Equal(3, main.RetriesWithFallback); // the task sets MaxRetries itself
        Assert.Equal(main.MaxRetryAfterSeconds, main.MaxRetryAfterSecondsWithFallback);
        Assert.Equal(1, main.EffectivePrimaryTimeoutRetries);
        Assert.Equal(120, main.MaxBreakSeconds); // raised from 60 to BreakSeconds=120
        Assert.True(main.HedgingActive);
        Assert.True(main.ToolSelectorRegistered);
        Assert.True(main.ToolPreselectionBlockedByCompliance);
        Assert.False(main.ToolPreselectionActive);

        // Candidate #1 (OpenAI): Reasoning clamped None -> Low, Residency trimmed to "eu"
        var c0 = main.Candidates[0];
        Assert.Equal("gpt-6.1-sol-eu", c0.ModelId);
        Assert.Equal("eu", c0.Residency);
        Assert.Equal(ReasoningEffort.Low, c0.Reasoning);
        Assert.Equal(ReasoningEffort.Low, c0.MinReasoning);
        Assert.Equal("low", c0.Verbosity);
        Assert.Equal("current_turn", c0.ReasoningContext);
        Assert.Equal(0.2f, c0.Temperature);
        Assert.Equal(120, c0.RequestTimeoutSeconds);
        Assert.Equal(45, c0.HeadersTimeoutSeconds);
        Assert.Equal(180, c0.StreamIdleTimeoutSeconds);
        Assert.False(c0.StrictTools);

        // Candidate #2 (Anthropic): StrictTools=true and HeadersTimeout=120 s by default
        var c1 = main.Candidates[1];
        Assert.True(c1.StrictTools);
        Assert.Equal(120, c1.HeadersTimeoutSeconds);

        // Candidate #3 (Ollama): Headers=180 s, StrictTools=null
        var c2 = main.Candidates[2];
        Assert.Equal(180, c2.HeadersTimeoutSeconds);
        Assert.Null(c2.StrictTools);

        // Candidate #4 (OpenAICompatible without a key): NotConfigured, StrictTools=false by default
        var c3 = main.Candidates[3];
        Assert.Equal(ModelState.NotConfigured, c3.State);
        Assert.False(c3.StrictTools);

        // No secrets or prompts in Describe(); the diagnostic fields are present
        var text = main.Describe();
        Assert.DoesNotContain(SecretApiKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretEndpoint, text, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretInstructions, text, StringComparison.Ordinal);
        Assert.DoesNotContain(SecretNudge, text, StringComparison.Ordinal);
        Assert.Contains("verbosity=low", text, StringComparison.Ordinal);
        Assert.Contains("reasoningContext=current_turn", text, StringComparison.Ordinal);
        Assert.Contains("temperature=0.2", text, StringComparison.Ordinal);
        Assert.Contains("blocked-by-compliance", text, StringComparison.Ordinal);

        // Task "single": with ToolPreselection=false BlockedByCompliance must be false; HeadersTimeoutSeconds=33 comes from the task.
        var single = ai.DescribeRoute("single");
        Assert.Equal(1, single.ConfiguredCandidateCount);
        Assert.True(single.StopOnBillingFailure);
        Assert.Null(single.HedgeAfterSeconds);
        Assert.False(single.HedgingActive);
        Assert.Equal(4, single.EffectivePrimaryTimeoutRetries);
        Assert.Equal(33, single.Primary.HeadersTimeoutSeconds);
        Assert.True(single.Primary.StrictTools);
        Assert.False(single.ToolPreselectionRequested);
        Assert.False(single.ToolPreselectionBlockedByCompliance);
        Assert.False(single.ToolPreselectionActive);

        // Task "all-missing": 0 configured candidates -> EffectivePrimaryTimeoutRetries = 0
        var allMissing = ai.DescribeRoute("all-missing");
        Assert.Equal(0, allMissing.ConfiguredCandidateCount);
        Assert.Equal(0, allMissing.EffectivePrimaryTimeoutRetries);
        Assert.False(allMissing.HedgingActive);

        // Without an IToolSelector in DI (the default in most applications) and with Relaxed compliance:
        var noSelectorServices = new ServiceCollection();
        noSelectorServices.AddLogging();
        noSelectorServices.AddZiarno(o =>
        {
            o.Compliance.Mode = ComplianceMode.Relaxed;
            o.Compliance.Residency = "eu";
            o.Providers["openai"] = new ProviderOptions { Type = "OpenAI", ApiKey = "k" };
            o.Models["m"] = new ModelOptions { Provider = "openai", Model = "gpt-6.1-sol" };
            o.Tasks["chat"] = new TaskOptions { Model = "m" };
        });
        noSelectorServices.AddSingleton<IZiarnoProvider>(new StubMetadataProvider(["OpenAI"], requireApiKey: true));
        using var noSelectorSp = noSelectorServices.BuildServiceProvider();
        var noSelectorRoute = noSelectorSp.GetRequiredService<IZiarno>().DescribeRoute("chat");
        Assert.Equal(ComplianceMode.Relaxed, noSelectorRoute.ComplianceMode);
        Assert.False(noSelectorRoute.ToolSelectorRegistered);
        Assert.False(noSelectorRoute.ToolPreselectionBlockedByCompliance);
        Assert.False(noSelectorRoute.ToolPreselectionActive);
        Assert.Contains("off (no-selector)", noSelectorRoute.Describe(), StringComparison.Ordinal);

        // The default implementation of IZiarno.DescribeRoute keeps ComplianceReport.Mode
        IZiarno customRelaxed = new MinimalCustomZiarno(
            ai.Route("main"),
            ai.ModelStatuses(),
            new ComplianceReport(ComplianceMode.Relaxed, "test", []));
        var fallbackDesc = customRelaxed.DescribeRoute("main");
        Assert.Equal(ComplianceMode.Relaxed, fallbackDesc.ComplianceMode);
        Assert.False(fallbackDesc.ToolPreselectionBlockedByCompliance);
    }

    private static LlmUsageRecord Make(string operation, bool success, decimal? cost, string? currency, UsageTokenSource source) => new()
    {
        Task = "t",
        Model = "m",
        Provider = "p",
        Operation = operation,
        Success = success,
        Cost = cost,
        Currency = currency,
        TokenSource = source,
        Timestamp = DateTimeOffset.UtcNow,
    };

    private static byte[] FakeWavBytes()
    {
        // A minimal valid RIFF/WAVE header, PCM 16 kHz mono 16-bit (100 ms of silence).
        var dataSize = 3200;
        var bytes = new byte[44 + dataSize];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
        BitConverter.GetBytes(36 + dataSize).CopyTo(bytes, 4);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(bytes, 8);
        BitConverter.GetBytes(16).CopyTo(bytes, 16);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 20);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 22);
        BitConverter.GetBytes(16000).CopyTo(bytes, 24);
        BitConverter.GetBytes(32000).CopyTo(bytes, 28);
        BitConverter.GetBytes((short)2).CopyTo(bytes, 32);
        BitConverter.GetBytes((short)16).CopyTo(bytes, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(bytes, 36);
        BitConverter.GetBytes(dataSize).CopyTo(bytes, 40);
        return bytes;
    }

    private sealed class StubToolSelector : IToolSelector
    {
        public Task<IReadOnlyCollection<string>> SelectAsync(
            IReadOnlyList<ChatMessage> messages, IReadOnlyList<AITool> tools, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyCollection<string>>([.. tools.Select(t => t.Name)]);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class MediaStubProvider : IZiarnoProvider
    {
        public IReadOnlyCollection<string> Types => ["MediaStub"];

        public IChatClient CreateChatClient(ProviderContext context) => throw new NotSupportedException();

        public SpeechCapabilities TextToSpeechCapabilities(ProviderOptions options) => new(["wav", "mp3"]);

        public bool SupportsSpeechToText(ProviderOptions options) => true;

        public bool SupportsModeration(ProviderOptions options) => true;

        public IModerationProvider CreateModerationProvider(ProviderContext context) => new FakeModeration();

#pragma warning disable MEAI001, ZIARNO021
        public ITextToSpeechClient CreateTextToSpeechClient(ProviderContext context) => new FakeTts();

        public ISpeechToTextClient CreateSpeechToTextClient(ProviderContext context) => new FakeStt();

        public ImageCapabilities ImageCapabilities(ProviderOptions options) => new(["png"]);

        public IImageGenerator CreateImageGenerator(ProviderContext context) => new FakeImg();

        public VideoCapabilities VideoCapabilities(ProviderOptions options, string? modelId = null) =>
            new(["720p"], ["16:9"], MinDurationSeconds: 1, MaxDurationSeconds: 10, Audio: true,
                BilledByTokens: string.Equals(modelId, "vid-tokens-missing", StringComparison.OrdinalIgnoreCase));

        public IVideoProvider CreateVideoProvider(ProviderContext context) => new FakeVideo();

        private sealed class FakeTts : ITextToSpeechClient
        {
            public Task<TextToSpeechResponse> GetAudioAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
            {
                UsageDetails? usage = options?.ModelId switch
                {
                    "tts-tokens" => new UsageDetails { InputTokenCount = 10, OutputTokenCount = 20, OutputAudioTokenCount = 20 },
                    "tts-tokens-missing" => null, // no usage from the provider for a token-billed model
                    _ => new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.Characters] = text.Length } },
                };
                return Task.FromResult(new TextToSpeechResponse([new DataContent(FakeWavBytes(), "audio/wav")])
                {
                    ModelId = options?.ModelId,
                    Usage = usage,
                });
            }

            public IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(
                string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }

        private sealed class FakeStt : ISpeechToTextClient
        {
            public Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
            {
                UsageDetails? usage = options?.ModelId == "stt-tokens-missing"
                    ? new UsageDetails() // empty usage without tokens and without AudioDurationMs
                    : new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.AudioDurationMs] = 6000 } };
                return Task.FromResult(new SpeechToTextResponse("tekst")
                {
                    ModelId = options?.ModelId,
                    Usage = usage,
                });
            }

            public IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(
                Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }

        private sealed class FakeImg : IImageGenerator
        {
            public Task<ImageGenerationResponse> GenerateAsync(
                ImageGenerationRequest request, ImageGenerationOptions? options = null, CancellationToken cancellationToken = default)
            {
                UsageDetails? usage = options?.ModelId switch
                {
                    "img-tokens" => new UsageDetails
                    {
                        InputTokenCount = 10,
                        OutputTokenCount = 100,
                        AdditionalCounts = new() { [ZiarnoKeys.Images] = 1, [ZiarnoKeys.ImageOutputTokens] = 100 },
                    },
                    "img-tokens-missing" => null, // no usage from the provider for a token-billed model
                    _ => new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.Images] = 1 } },
                };
                return Task.FromResult(new ImageGenerationResponse([new DataContent(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, "image/png")])
                {
                    Usage = usage,
                });
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }

        private sealed class FakeVideo : IVideoProvider
        {
            public Task<ProviderVideoState> StartAsync(ProviderVideoStartRequest request, CancellationToken cancellationToken) =>
                Task.FromResult(new ProviderVideoState(
                    "op-" + Guid.NewGuid().ToString("N"),
                    VideoOperationStatus.Completed,
                    Clips: [new ProviderVideoClip(new byte[] { 0, 0, 0, 0x18 }, "video/mp4")],
                    Usage: null));

            public Task<ProviderVideoState> GetAsync(string providerOperationId, string modelId, CancellationToken cancellationToken) =>
                Task.FromResult(new ProviderVideoState(
                    providerOperationId,
                    VideoOperationStatus.Completed,
                    Clips: [new ProviderVideoClip(new byte[] { 0, 0, 0, 0x18 }, "video/mp4")],
                    Usage: null));

            public Task ProbeAsync(string modelId, CancellationToken cancellationToken) => Task.CompletedTask;
        }

        private sealed class FakeModeration : IModerationProvider
        {
            public Task<ModerationModelResponse> ModerateAsync(string modelId, IReadOnlyList<string> inputs, CancellationToken cancellationToken) =>
                Task.FromResult(new ModerationModelResponse(modelId, [.. inputs.Select(_ => new ModerationModelResult(false, new Dictionary<string, double>(), []))]));
        }
#pragma warning restore MEAI001, ZIARNO021
    }

    /// <summary>The gateway's reliability policy turns hedging off for the task, and the description says the same as the pipeline does.</summary>
    [Fact]
    public void Route_description_shows_no_hedging_under_the_gateway_reliability_policy()
    {
        foreach (var policy in new[] { false, true })
        {
            var services = new ServiceCollection();
            services.AddZiarno(o =>
            {
                o.Providers["gateway"] = new() { Type = "OpenAI", ApiKey = "offline-fixture", Endpoint = "http://127.0.0.1:1/" };
                o.Models["a"] = new() { Provider = "gateway", Model = "gpt-6-luna" };
                o.Models["b"] = new() { Provider = "gateway", Model = "gpt-6.1-sol" };
                o.Tasks["default"] = new() { Model = "a", Fallback = ["b"], HedgeAfterSeconds = 2 };
                if (policy)
                {
                    o.Transport.LiteLlmReliability = new() { Providers = ["gateway"], AllowLoopbackHttp = true };
                }
            }).AddOpenAI();
            using var host = services.BuildServiceProvider();

            var route = host.GetRequiredService<IZiarno>().DescribeRoute("default");

            Assert.Equal((!policy, policy ? null : 2d), (route.HedgingActive, route.HedgeAfterSeconds));
        }
    }

    private sealed class FakeNestedProvider(Func<string, CancellationToken, Task<ChatResponse>> respond) : IZiarnoProvider
    {
        public IZiarno? Host { get; set; }
        public IReadOnlyCollection<string> Types => ["FakeNested"];
        public IChatClient CreateChatClient(ProviderContext context) => new FakeChat(respond);

        private sealed class FakeChat(Func<string, CancellationToken, Task<ChatResponse>> respond) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                respond(options?.ModelId ?? "", cancellationToken);

            public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose() { }
        }
    }

    private sealed class StubMetadataProvider(string[] types, bool requireApiKey) : IZiarnoProvider
    {
        public IReadOnlyCollection<string> Types => types;

        public IEnumerable<string> ValidateCredentials(string name, ProviderOptions options)
        {
            if (requireApiKey && string.IsNullOrWhiteSpace(options.ApiKey))
            {
                yield return "missing ApiKey";
            }
        }

        public IChatClient CreateChatClient(ProviderContext context) => throw new NotSupportedException();
    }

    private sealed class MinimalCustomZiarno(TaskRoute route, IReadOnlyList<ModelStatus> statuses, ComplianceReport compliance) : IZiarno
    {
        public IChatClient Chat(string task = ZiarnoKeys.DefaultTask) => throw new NotSupportedException();
        public IChatClient ChatModel(string modelAlias) => throw new NotSupportedException();
        public IEmbeddingGenerator<string, Embedding<float>> Embeddings(string name = ZiarnoKeys.DefaultEmbeddings) => throw new NotSupportedException();
        public TaskRoute Route(string task) => route;
        public IReadOnlyList<ModelStatus> ModelStatuses() => statuses;
        public IReadOnlyCollection<string> Tasks => [route.Task];
        public ComplianceReport Compliance => compliance;
#pragma warning disable MEAI001
        public IRealtimeClient Realtime(string task) => throw new NotSupportedException();
        public RealtimeTaskRoute RealtimeRoute(string task) => throw new NotSupportedException();
        public IZiarnoRealtimeBrowser RealtimeBrowser(string task) => throw new NotSupportedException();
        public Ziarno.Batch.IZiarnoBatch Batch(string task = ZiarnoKeys.DefaultTask) => throw new NotSupportedException();
        public ITextToSpeechClient TextToSpeech(string task) => throw new NotSupportedException();
        public ISpeechToTextClient SpeechToText(string task) => throw new NotSupportedException();
        public TextToSpeechTaskRoute TextToSpeechRoute(string task) => throw new NotSupportedException();
        public SpeechToTextTaskRoute SpeechToTextRoute(string task) => throw new NotSupportedException();
        public IImageGenerator Images(string task) => throw new NotSupportedException();
        public ImageTaskRoute ImagesRoute(string task) => throw new NotSupportedException();
#pragma warning restore MEAI001
    }
}

using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Anthropic;
using Ziarno.Batch;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// The 1-hour prompt cache TTL and the rolling history cache breakpoint in Anthropic (<see cref="ZiarnoKeys.PromptCacheTtl"/>,
/// <see cref="ZiarnoKeys.CacheConversationPrefix"/>, <see cref="ZiarnoKeys.CacheWrite1hTokens"/>), charging of 1h writes in
/// <see cref="ModelPricing"/>, cache efficiency telemetry in <see cref="UsageCostBreakdown"/>, and a PII-free audit of prefix stability
/// (<see cref="PromptPrefixTracker"/> and <see cref="PromptPrefixAuditChatClient"/>).
/// </summary>
public sealed class PromptCachingAndPrefixTrackerTests
{
    private const string Model = "claude-sonnet-5-5";

    private static readonly AnthropicSettings BaseSettings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static int CountBreakpoints(JsonObject body) =>
        (body["system"] as JsonArray ?? []).Concat((body["messages"] as JsonArray ?? []).SelectMany(m => m!["content"] as JsonArray ?? []))
            .Count(b => b is JsonObject o && o.ContainsKey("cache_control"))
        + (body.ContainsKey("cache_control") ? 1 : 0);

    private static IEnumerable<JsonObject> AllCacheControls(JsonObject body)
    {
        foreach (var b in body["system"] as JsonArray ?? [])
        {
            if (b is JsonObject o && o["cache_control"] is JsonObject cc) yield return cc;
        }

        foreach (var m in body["messages"] as JsonArray ?? [])
        {
            foreach (var b in m?["content"] as JsonArray ?? [])
            {
                if (b is JsonObject o && o["cache_control"] is JsonObject cc) yield return cc;
            }
        }

        if (body["cache_control"] is JsonObject rootCc) yield return rootCc;
    }

    [Fact]
    public void Anthropic_PromptCacheTtl_1h_and_5m_apply_consistently_to_all_breakpoints_and_validate_the_configuration()
    {
        var messages = new ChatMessage[]
        {
            new(ChatRole.User, "Pierwsze pytanie o procedurę."),
            new(ChatRole.Assistant, "Odpowiedź z turą pierwszą."),
            new(ChatRole.User, "Dopytanie po 12 minutach przerwy."),
        };

        // 1. Set on the provider: 1h → every cache_control marker has ttl="1h".
        var settings1h = BaseSettings with { PromptCacheTtl = "1h" };
        var body1h = AnthropicRequest.Build(
            messages,
            new ChatOptions { ModelId = Model, Instructions = "Stały prompt." }.WithConversationPrefixCaching(),
            settings1h,
            stream: false,
            useFallback: false);

        Assert.Equal(3, CountBreakpoints(body1h));
        Assert.All(AllCacheControls(body1h), cc =>
        {
            Assert.Equal("ephemeral", cc["type"]!.GetValue<string>());
            Assert.Equal("1h", cc["ttl"]!.GetValue<string>());
        });

        // 2. The call overrides the provider's 1h with 5m → the ttl field disappears (5m is the default).
        var body5m = AnthropicRequest.Build(
            messages,
            new ChatOptions { ModelId = Model, Instructions = "Stały prompt." }
                .WithPromptCacheTtl("5m")
                .WithConversationPrefixCaching(),
            settings1h,
            stream: false,
            useFallback: false);

        Assert.Equal(3, CountBreakpoints(body5m));
        Assert.All(AllCacheControls(body5m), cc =>
        {
            Assert.Equal("ephemeral", cc["type"]!.GetValue<string>());
            Assert.False(cc.ContainsKey("ttl"));
        });

        // 3. Configuration validation in ZiarnoCatalog, AnthropicProvider and ZiarnoExtensions.
        var badOptions = new ZiarnoOptions
        {
            Providers = { ["a"] = new ProviderOptions { Type = "Anthropic", ApiKey = "k" } },
            Models = { ["sonnet"] = new ModelOptions { Provider = "a", Model = Model } },
            Tasks = { ["chat"] = new TaskOptions { Model = "sonnet", PromptCacheTtl = "2h" } },
        };
        var catalogErrors = ZiarnoCatalog.Validate(badOptions, ["Anthropic"]);
        Assert.Contains(catalogErrors, e => e.Contains("PromptCacheTtl", StringComparison.Ordinal));

        var provider = new AnthropicProvider();
        var providerErrors = provider.Validate("a", new ProviderOptions
        {
            Type = "Anthropic",
            ApiKey = "k",
            Settings = { ["PromptCacheTtl"] = "24h" },
        }).ToList();
        Assert.Single(providerErrors);
        Assert.Contains("PromptCacheTtl", providerErrors[0], StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => new ChatOptions().WithPromptCacheTtl("2h"));
    }

    [Fact]
    public void Anthropic_CacheConversationPrefix_places_the_breakpoint_before_the_current_turn_leaves_out_unfinished_thinking_and_keeps_the_limit_of_4()
    {
        // 1. A recorded assistant response cut off while thinking: the API refuses a turn that ends with a thinking block, so the block is left out
        // and the breakpoint is on the text before it.
        var recordedBlocks = """
            [
              {"type":"text","text":"Ustaliliśmy termin 14 dni."},
              {"type":"thinking","thinking":"Analiza wewnętrzna","signature":"sig-1"}
            ]
            """;
        var assistantWithThinking = new ChatMessage(ChatRole.Assistant, "Ustaliliśmy termin 14 dni.")
        {
            AdditionalProperties = new()
            {
                [AnthropicRequest.ContentKey] = recordedBlocks,
                [AnthropicRequest.ContentProviderKey] = "anthropic",
            },
        };
        var messages = new ChatMessage[]
        {
            new(ChatRole.User, "Jaki był termin?"),
            assistantWithThinking,
            new(ChatRole.User, "Teraz przygotuj pismo."),
        };

        var body = AnthropicRequest.Build(
            messages,
            new ChatOptions { ModelId = Model, Instructions = "Asystent." }.WithConversationPrefixCaching(),
            BaseSettings,
            stream: false,
            useFallback: false);

        var assistantTurnContent = body["messages"]![1]!["content"]!.AsArray();
        var assistantText = Assert.Single(assistantTurnContent)!.AsObject();
        Assert.Equal("text", (string?)assistantText["type"]);
        Assert.True(assistantText.ContainsKey("cache_control"));
        Assert.False(body["messages"]![2]!["content"]![0]!.AsObject().ContainsKey("cache_control")); // the current turn has no explicit breakpoint
        Assert.Equal(3, CountBreakpoints(body));

        // 2. A turn with ONLY thinking is left out, so both questions make one user turn, which is the current one and gets no explicit breakpoint.
        var thinkingOnly = new ChatMessage(ChatRole.Assistant, "")
        {
            AdditionalProperties = new()
            {
                [AnthropicRequest.ContentKey] = """[{"type":"thinking","thinking":"Sama myśl","signature":"sig-2"}]""",
                [AnthropicRequest.ContentProviderKey] = "anthropic",
            },
        };
        var fallbackBody = AnthropicRequest.Build(
            [new(ChatRole.User, "Pierwsze pytanie."), thinkingOnly, new(ChatRole.User, "Drugie pytanie.")],
            new ChatOptions { ModelId = Model, Instructions = "Asystent." }.WithConversationPrefixCaching(),
            BaseSettings,
            stream: false,
            useFallback: false);
        var questions = Assert.Single(fallbackBody["messages"]!.AsArray())!["content"]!.AsArray();
        Assert.Equal(["Pierwsze pytanie.", "Drugie pytanie."], questions.Select(q => (string?)q!["text"]));
        Assert.DoesNotContain(questions, q => q!.AsObject().ContainsKey("cache_control"));

        // 3. The first turn (1 message) does not get an unnecessary breakpoint on its only message.
        var singleTurn = AnthropicRequest.Build(
            [new(ChatRole.User, "Cześć.")],
            new ChatOptions { ModelId = Model, Instructions = "Asystent." }.WithConversationPrefixCaching(),
            BaseSettings,
            stream: false,
            useFallback: false);
        Assert.False(singleTurn["messages"]![0]!["content"]![0]!.AsObject().ContainsKey("cache_control"));
        Assert.Equal(2, CountBreakpoints(singleTurn));

        // 4. More than 4 breakpoints (system + 2 explicit in memory + 1 in message 0 + rolling on message 1 + auto) → always <= 4,
        // and the most recent rolling breakpoint takes precedence over the older breakpoint in message 0.
        var bp = new AdditionalPropertiesDictionary { [ZiarnoKeys.CacheBreakpoint] = true };
        var crowded = AnthropicRequest.Build(
            [
                new ChatMessage(ChatRole.System, [new TextContent("Pamięć 1.") { AdditionalProperties = bp }]),
                new ChatMessage(ChatRole.User, [new TextContent("Dokument 1.") { AdditionalProperties = bp }]),
                new ChatMessage(ChatRole.Assistant, "Podsumowanie dokumentu."),
                new ChatMessage(ChatRole.User, "Kolejne pytanie."),
            ],
            new ChatOptions { ModelId = Model, Instructions = "Stały prompt." }.WithConversationPrefixCaching(),
            BaseSettings,
            stream: false,
            useFallback: false);
        Assert.Equal(4, CountBreakpoints(crowded));
        Assert.False(crowded["messages"]![0]!["content"]![0]!.AsObject().ContainsKey("cache_control"));
        Assert.True(crowded["messages"]![1]!["content"]![0]!.AsObject().ContainsKey("cache_control"));
    }

    [Fact]
    public async Task Cache_1h_charging_works_end_to_end_in_the_Anthropic_pipeline_KnownModelPricing_and_UsageCostBreakdown()
    {
        var ct = TestContext.Current.CancellationToken;
        var capturedRequests = new List<string>();

        // Real Anthropic responses recorded through ZIARNO_CAPTURE_DIR from a live test of the 1h prompt cache with a rolling prefix (2026-12-06):
        // 1) 1h write: input=4, cache_creation_input_tokens=22109 (ephemeral_1h_input_tokens=22109), output=46;
        // 2) 1h read plus an appended rolling conversation prefix: input=4, cache_read=22109, cache_creation=88 (ephemeral_1h=88), output=31.
        var fixturesDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var recordedResponses = new Queue<string>(
        [
            File.ReadAllText(Path.Combine(fixturesDir, "anthropic-cache-1h-write.json")),
            File.ReadAllText(Path.Combine(fixturesDir, "anthropic-cache-1h-read.json")),
        ]);

        var handler = new StubHttpHandler(req =>
        {
            capturedRequests.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(recordedResponses.Dequeue(), Encoding.UTF8, "application/json"),
            };
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient("ziarno-anthropic").ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddZiarno(o =>
        {
            o.UseKnownPricing = true;
            o.Providers["anthropic"] = new ProviderOptions
            {
                Type = "Anthropic",
                ApiKey = "test-key",
                Endpoint = "https://api.anthropic.example",
            };
            o.Models["haiku"] = new ModelOptions { Provider = "anthropic", Model = "claude-haiku-5-5" };
            o.Tasks["trening"] = new TaskOptions
            {
                Model = "haiku",
                Instructions = "Prowadź trening.",
                PromptCacheTtl = "1h",
                CacheConversationPrefix = true,
            };
        }).AddAnthropic();

        await using var sp = services.BuildServiceProvider();
        var ai = sp.GetRequiredService<IZiarno>();

        // 1. First turn: 1h cache write.
        using (var firstScope = UsageScope.Begin())
        {
            var firstReply = await ai.Chat("trening").GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Ile lat przechowuje się dokumenty?")],
                cancellationToken: ct);

            Assert.Contains("pięć lat", firstReply.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(22_109, ModelPricing.CacheWrite1hTokens(firstReply.Usage));
            Assert.Equal(22_109, ModelPricing.CacheWriteTokens(firstReply.Usage));

            // claude-haiku-5-5 (KnownModelPricing: in=0.10, cached=0.01, write5m=0.125, write1h=0.20, out=0.50):
            // (4*0.10 + 22109*0.20 + 46*0.50) / 1_000_000 = 0.0044452 USD.
            const decimal expectedFirstCost = 0.0044452m;
            Assert.Equal(expectedFirstCost, firstReply.GetCost());
            Assert.Equal(expectedFirstCost, firstScope.GetBreakdown().TotalCost);
        }

        // 2. Second turn: 1h cache read plus an appended rolling prefix on the assistant turn.
        using var scope = UsageScope.Begin();
        var reply = await ai.Chat("trening").GetResponseAsync(
        [
            new ChatMessage(ChatRole.User, "Ile lat przechowuje się dokumenty?"),
            new ChatMessage(ChatRole.Assistant, "Dokumenty księgowe przechowuje się przez pięć lat."),
            new ChatMessage(ChatRole.User, "Od kiedy liczy się okres przechowywania?"),
        ], cancellationToken: ct);

        Assert.Contains("roku obrotowym", reply.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, capturedRequests.Count);

        // The request of the second turn was sent with ttl="1h" and a rolling cache breakpoint on the assistant message.
        using (var sentDoc = JsonDocument.Parse(capturedRequests[1]))
        {
            var root = sentDoc.RootElement;
            Assert.Equal("1h", root.GetProperty("cache_control").GetProperty("ttl").GetString());
            Assert.Equal("1h", root.GetProperty("system")[0].GetProperty("cache_control").GetProperty("ttl").GetString());
            Assert.Equal("1h", root.GetProperty("messages")[1].GetProperty("content")[0].GetProperty("cache_control").GetProperty("ttl").GetString());
        }

        // claude-haiku-5-5: (4*0.10 + 22109*0.01 + 88*0.20 + 31*0.50) / 1_000_000 = 0.00025459 USD.
        const decimal expectedSecondCost = 0.00025459m;
        Assert.Equal(expectedSecondCost, reply.GetCost());
        Assert.Equal(88, ModelPricing.CacheWrite1hTokens(reply.Usage));

        // UsageCostBreakdown reports the tokens and CacheHitRate = 22109 / 22201.
        var breakdown = scope.GetBreakdown();
        Assert.Equal(expectedSecondCost, breakdown.TotalCost);
        Assert.Equal(22_201, breakdown.TotalInputTokens);
        Assert.Equal(22_109, breakdown.CachedInputTokens);
        Assert.Equal(88, breakdown.CacheWriteInputTokens);
        Assert.Equal(31, breakdown.TotalOutputTokens);
        Assert.Equal(0, breakdown.ReasoningTokens);
        Assert.NotNull(breakdown.CacheHitRate);
        Assert.Equal(22_109.0 / 22_201.0, breakdown.CacheHitRate!.Value, 6);
        Assert.Contains("tokens=in:22201 (cached:22109, cacheWrite:88, hitRate:99.6%), out:31", breakdown.Describe(), StringComparison.Ordinal);

        // Haiku 5.5 long context (> 100k): CacheWrite1hInputPerMillion = 1.00 USD/M (5x 0.20).
        Assert.True(KnownModelPricing.TryGet("Anthropic", "claude-haiku-5-5", out var haikuEntry));
        var longCost = haikuEntry.Pricing.Calculate(input: 120_000, cachedInput: 0, output: 0, cacheWriteInput: 20_000, cacheWrite1hInput: 20_000);
        // 100_000 * 0.50 + 20_000 * 1.00 = 70_000 / 1_000_000 = 0.07 USD.
        Assert.Equal(0.07m, longCost);
    }

    [Fact]
    public void UsageCostBreakdown_fails_closed_for_zero_tokens_skips_failed_records_and_distinguishes_tokens_in_Equals()
    {
        var empty = UsageCostBreakdown.FromRecords([]);
        Assert.Null(empty.CacheHitRate);
        Assert.Equal(0, empty.TotalInputTokens);
        Assert.DoesNotContain("tokens=", empty.Describe(), StringComparison.Ordinal);

        var ok = new LlmUsageRecord
        {
            Task = "chat",
            Model = "sonnet",
            Provider = "anthropic",
            InputTokens = 1000,
            CachedInputTokens = 750,
            CacheWriteInputTokens = 200,
            OutputTokens = 300,
            ReasoningTokens = 100,
            Cost = 0.005m,
            Currency = "USD",
            TokenSource = UsageTokenSource.Provider,
        };
        var failedFree = new LlmUsageRecord
        {
            Task = "chat",
            Model = "sonnet",
            Provider = "anthropic",
            InputTokens = 5000,
            CachedInputTokens = 0,
            OutputTokens = 0,
            Cost = 0m,
            Currency = "USD",
            Success = false,
            TokenSource = UsageTokenSource.Estimate,
        };

        var b1 = UsageCostBreakdown.FromRecords([ok, failedFree]);
        Assert.Equal(1000, b1.TotalInputTokens); // a failed record without cost does not lower CacheHitRate
        Assert.Equal(750, b1.CachedInputTokens);
        Assert.Equal(200, b1.CacheWriteInputTokens);
        Assert.Equal(300, b1.TotalOutputTokens);
        Assert.Equal(100, b1.ReasoningTokens);
        Assert.Equal(0.75, b1.CacheHitRate!.Value, 6);

        var b2 = UsageCostBreakdown.FromRecords([ok with { CachedInputTokens = 500 }]);
        Assert.NotEqual(b1, b2);
        Assert.NotEqual(b1.GetHashCode(), b2.GetHashCode());
    }

    [Fact]
    public async Task PromptPrefixTracker_and_PromptPrefixAuditChatClient_detect_drift_of_system_tools_and_history_without_PII()
    {
        var ct = TestContext.Current.CancellationToken;
        var tracker = new PromptPrefixTracker(maxConversations: 2);
        var drifts = new List<PromptPrefixObservation>();
        var logger = new CollectingLogger();

        var toolA = AIFunctionFactory.Create((string x) => x, "tool_a", "Opis A.");
        var toolB = AIFunctionFactory.Create((string x) => x, "tool_b", "Opis B.");
        var inner = new EchoChatClient();
        var audited = inner.WithPromptPrefixAudit(
            tracker,
            (_, opts) => opts?.ConversationId,
            onDrift: drifts.Add,
            logger: logger);

        var opts = new ChatOptions { ConversationId = "conv-secret-user-jan@example.com", Instructions = "Stała instrukcja.", Tools = [toolA, toolB] };
        var m1 = new ChatMessage(ChatRole.User, "Tajne dane klienta PESEL 90010112345.");
        var a1 = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "tool_a", new Dictionary<string, object?> { ["b"] = 2, ["a"] = 1 })]);
        var t1 = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "wynik")]);

        // Turn 1: first observation (no comparison).
        await audited.GetResponseAsync([m1], opts, ct);
        Assert.Empty(drifts);
        Assert.Equal(1, tracker.TrackedConversations);

        // Turn 2: pure append (with a different key order in the tool_call arguments) → 100% stable.
        var a1Reordered = new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "tool_a", new Dictionary<string, object?> { ["a"] = 1, ["b"] = 2 })]);
        var m2 = new ChatMessage(ChatRole.User, "Dopytanie.");
        await audited.GetResponseAsync([m1, a1, t1, m2], opts, ct);
        Assert.Empty(drifts);

        // Turn 3 (stream): the changed key order in a1Reordered does NOT cause a false alarm.
        var m3 = new ChatMessage(ChatRole.User, "Kolejne pytanie.");
        await foreach (var _ in audited.GetStreamingResponseAsync([m1, a1Reordered, t1, m2, m3], opts, ct))
        {
        }

        Assert.Empty(drifts);

        // Turn 4: a dynamic timestamp in Instructions → SystemChanged.
        var badSysOpts = opts.Clone();
        badSysOpts.Instructions = "Stała instrukcja. Czas: 2026-11-29T07:10:00Z";
        await audited.GetResponseAsync([m1, a1, t1, m2, m3], badSysOpts, ct);
        Assert.Single(drifts);
        Assert.Equal(PromptPrefixDriftKind.SystemChanged, drifts[0].Comparison!.Drift);
        Assert.False(drifts[0].Comparison!.IsAppendOnly);

        // No PII and no conversationKey in the logs or in Describe().
        Assert.Single(logger.Messages);
        Assert.DoesNotContain("jan@example.com", logger.Messages[0], StringComparison.Ordinal);
        Assert.DoesNotContain("90010112345", logger.Messages[0], StringComparison.Ordinal);
        Assert.DoesNotContain("90010112345", drifts[0].Comparison!.Describe(), StringComparison.Ordinal);

        // Turn 5: swapped tool order (toolB before toolA) → ToolsChanged.
        var reorderedToolsOpts = badSysOpts.Clone();
        reorderedToolsOpts.Tools = [toolB, toolA];
        await audited.GetResponseAsync([m1, a1, t1, m2, m3], reorderedToolsOpts, ct);
        Assert.Equal(2, drifts.Count);
        Assert.Equal(PromptPrefixDriftKind.ToolsChanged, drifts[1].Comparison!.Drift);

        // Turn 6: message 1 modified in the middle and the history shortened → HistoryModified | HistoryTruncated, FirstDivergentMessageIndex = 1.
        await audited.GetResponseAsync([m1, new ChatMessage(ChatRole.Assistant, "Zmieniona odpowiedź.")], reorderedToolsOpts, ct);
        Assert.Equal(3, drifts.Count);
        Assert.Equal(PromptPrefixDriftKind.HistoryModified | PromptPrefixDriftKind.HistoryTruncated, drifts[2].Comparison!.Drift);
        Assert.Equal(1, drifts[2].Comparison!.FirstDivergentMessageIndex);
        Assert.Equal(1, drifts[2].Comparison!.SharedPrefixMessages);

        // LRU limit (maxConversations = 2) and Remove() for personal data erasure (GDPR).
        tracker.Observe("conv-2", [m1]);
        tracker.Observe("conv-3", [m1]); // evicts the oldest, conv-secret-user-jan@example.com
        Assert.Equal(2, tracker.TrackedConversations);
        Assert.False(tracker.TryGetLast("conv-secret-user-jan@example.com", out _));
        Assert.True(tracker.Remove("conv-2"));
        Assert.Equal(1, tracker.TrackedConversations);

        // No collision of length prefixes: ["ab","c"] vs ["a","bc"].
        var fp1 = PromptPrefixTracker.Fingerprint([new(ChatRole.User, [new TextContent("ab"), new TextContent("c")])]);
        var fp2 = PromptPrefixTracker.Fingerprint([new(ChatRole.User, [new TextContent("a"), new TextContent("bc")])]);
        Assert.NotEqual(fp1.MessageHashes[0], fp2.MessageHashes[0]);
    }

    [Fact]
    public void Anthropic_and_1h_cache_edge_cases_reject_empty_blocks_partial_segments_and_stamp_tampering()
    {
        // 1. ApplyConversationPrefixCacheBreakpoint skips an empty tool_result and empty text/plain documents
        // and moves back safely to an earlier cacheable block.
        var emptyToolResultTurn = new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "   ")]);
        var emptyTextDocTurn = new ChatMessage(ChatRole.User, [new DataContent(Encoding.UTF8.GetBytes("   "), "text/plain")]);
        var body = AnthropicRequest.Build(
            [
                new(ChatRole.User, "Pierwsze poprawne pytanie."),
                new(ChatRole.Assistant, [new FunctionCallContent("c1", "noop", new Dictionary<string, object?>())]),
                emptyToolResultTurn,
                new(ChatRole.Assistant, "   "),
                emptyTextDocTurn,
                new(ChatRole.User, "Bieżąca tura."),
            ],
            new ChatOptions { ModelId = Model, Instructions = "Asystent." }.WithConversationPrefixCaching(),
            BaseSettings,
            stream: false,
            useFallback: false);

        // An empty tool_result and an empty text/plain document must not have cache_control; the breakpoint lands on the assistant's tool_use.
        Assert.True(body["messages"]![1]!["content"]![0]!.AsObject().ContainsKey("cache_control"));
        Assert.False(body["messages"]![2]!["content"]![0]!.AsObject().ContainsKey("cache_control"));
        Assert.False(body["messages"]![2]!["content"]![1]!.AsObject().ContainsKey("cache_control"));   // an empty assistant turn is not sent

        // 2. A malformed cache_creation field does not break the parser and gives null for CacheWrite1h.
        using (var malformed = JsonDocument.Parse("""
            {
              "id": "msg_bad_cc",
              "content": [{"type": "text", "text": "ok"}],
              "usage": {
                "input_tokens": 100,
                "cache_creation_input_tokens": 500,
                "output_tokens": 10,
                "cache_creation": "nie-obiekt"
              }
            }
            """))
        {
            var seg = AnthropicSegment.FromJson(malformed.RootElement);
            Assert.Equal(500, seg.CacheWrite);
            Assert.Null(seg.CacheWrite1h);
        }

        // 3. Multi-segment pause_turn: when one segment did not report cache_creation_input_tokens, the public CacheWrite1hTokens
        // must not be exposed without the total CacheWriteTokens, and the internal lower bound goes to settlement.
        var mergedUsage = AnthropicParser.Usage(
            input: 200,
            cacheRead: 0,
            cacheWrite: null,
            output: 50,
            knownInput: 1200,
            knownOutput: 50,
            knownWrite: 1000,
            knownRead: 0,
            thinking: null,
            fastSpeed: false,
            cacheWrite1h: 1000,
            knownWrite1h: 1000);
        Assert.Equal(0, ModelPricing.CacheWriteTokens(mergedUsage));
        Assert.Equal(0, ModelPricing.CacheWrite1hTokens(mergedUsage));
        Assert.True(mergedUsage.AdditionalCounts!.TryGetValue("ziarno.internal.chat_known_cache_write_1h_tokens", out var floor1h));
        Assert.Equal(1000, floor1h);

        // 4. BatchUsageAccounting rejects a settlement when the public CacheWrite1hTokens is smaller than the internal lower bound.
        Assert.True(KnownModelPricing.TryGet("Anthropic", Model, out var sonnet));
        var partialBatchUsage = new UsageDetails
        {
            InputTokenCount = 1500,
            OutputTokenCount = 50,
            TotalTokenCount = 1550,
            AdditionalCounts = new()
            {
                [ZiarnoKeys.CacheWriteTokens] = 1000,
                [ZiarnoKeys.CacheWrite1hTokens] = 200,
                ["ziarno.internal.chat_known_cache_write_1h_tokens"] = 1000,
            },
        };
        var batchResult = BatchUsageAccounting.Resolve(sonnet.Pricing, partialBatchUsage);
        Assert.Equal(UsageTokenSource.Unknown, batchResult.TokenSource);
        Assert.Null(batchResult.Cost);

        // 5. ChatUsageAccounting.TryRead rejects a tampered stamp with CacheWrite1hTokens > written.
        using (var tamperedDoc = JsonDocument.Parse($$"""
            {
              "model": "sonnet",
              "provider": "anthropic",
              "input": 1000,
              "cached": 0,
              "written": 100,
              "output": 10,
              "reasoning": 0,
              "source": 1,
              "cost": 0.01,
              "currency": "USD",
              "total": 1010,
              "input_audio": null,
              "output_audio": null,
              "input_text": null,
              "output_text": null,
              "additional": {
                "{{ZiarnoKeys.CacheWriteTokens}}": 100,
                "{{ZiarnoKeys.CacheWrite1hTokens}}": 500
              }
            }
            """))
        {
            var tamperedProps = new AdditionalPropertiesDictionary
            {
                [ChatUsageAccounting.MetadataKey] = tamperedDoc.RootElement.Clone(),
            };
            Assert.False(ChatUsageAccounting.TryRead(tamperedProps, "sonnet", "anthropic", out _));
        }

        // 6. ProviderUsageProgress keeps the exact CacheWrite1h counter without intermediate allocations.
        var leftUsage = new UsageDetails
        {
            InputTokenCount = 1000,
            OutputTokenCount = 100,
            AdditionalCounts = new() { [ZiarnoKeys.CacheWriteTokens] = 500, [ZiarnoKeys.CacheWrite1hTokens] = 300 },
        };
        var rightUsage = new UsageDetails
        {
            InputTokenCount = 2000,
            CachedInputTokenCount = 1000,
            OutputTokenCount = 200,
            AdditionalCounts = new() { [ZiarnoKeys.CacheWriteTokens] = 400, [ZiarnoKeys.CacheWrite1hTokens] = 400 },
        };
        var combined = ProviderUsageProgress.Combine(
            new ChatAccounting("sonnet", "anthropic", 1000, 0, 500, 100, 0, UsageTokenSource.Provider, 0.01m, "USD", true, leftUsage),
            new ChatAccounting("sonnet", "anthropic", 2000, 1000, 400, 200, 0, UsageTokenSource.Provider, 0.02m, "USD", true, rightUsage));
        Assert.Equal(900, combined.Written);
        Assert.Equal(700, combined.CacheWrite1h);
    }

    [Fact]
    public async Task PromptPrefixTracker_canonical_JSON_multimodal_tool_result_options_and_cancellation_without_false_alarms()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Canonical JSON sorts keys recursively, also inside nested objects with a single key.
        var nested1 = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("c1", "filter", new Dictionary<string, object?>
            {
                ["wrapper"] = JsonNode.Parse("""{"b":2,"a":1}"""),
            }),
        ]);
        var nested2 = new ChatMessage(ChatRole.Assistant,
        [
            new FunctionCallContent("c1", "filter", new Dictionary<string, object?>
            {
                ["wrapper"] = JsonNode.Parse("""{"a":1,"b":2}"""),
            }),
        ]);
        Assert.Equal(
            PromptPrefixTracker.Fingerprint([nested1]),
            PromptPrefixTracker.Fingerprint([nested2]));

        // 2. A multimodal FunctionResultContent (DataContent and IEnumerable<AIContent>) hashes bytes without reflection and detects changes.
        var img1 = new DataContent(new byte[] { 1, 2, 3, 4 }, "image/png");
        var img2 = new DataContent(new byte[] { 1, 2, 3, 5 }, "image/png");
        var multiA = new ChatMessage(ChatRole.Tool,
        [
            new FunctionResultContent("c1", new AIContent[] { new TextContent("podpis"), img1, new UriContent(new Uri("/rel/path.png", UriKind.Relative), "image/png") }),
        ]);
        var multiB = new ChatMessage(ChatRole.Tool,
        [
            new FunctionResultContent("c1", new AIContent[] { new TextContent("podpis"), img2, new UriContent(new Uri("/rel/path.png", UriKind.Relative), "image/png") }),
        ]);
        var fpMultiA = PromptPrefixTracker.Fingerprint([multiA]);
        var fpMultiB = PromptPrefixTracker.Fingerprint([multiB]);
        Assert.NotEqual(fpMultiA.MessageHashes[0], fpMultiB.MessageHashes[0]);

        // 3. options == null gives the same fingerprint as new ChatOptions(); TTL 5m == no TTL; TTL 1h != no TTL.
        var baseMsg = new ChatMessage(ChatRole.User, "Pytanie.");
        var fpNullOpts = PromptPrefixTracker.Fingerprint([baseMsg], options: null);
        var fpEmptyOpts = PromptPrefixTracker.Fingerprint([baseMsg], new ChatOptions());
        var fp5m = PromptPrefixTracker.Fingerprint([baseMsg], new ChatOptions().WithPromptCacheTtl("5m"));
        var fp1h = PromptPrefixTracker.Fingerprint([baseMsg], new ChatOptions().WithPromptCacheTtl("1h"));
        Assert.Equal(fpNullOpts, fpEmptyOpts);
        Assert.Equal(fpNullOpts, fp5m);
        Assert.NotEqual(fpNullOpts.ToolsHash, fp1h.ToolsHash);

        // 4. Normalization of StrictTools (bool / "true" / JsonElement), MaxStrictTools and StrictToolPriority.
        var strictBool = new ChatOptions { AdditionalProperties = new() { [ZiarnoKeys.StrictTools] = true } };
        var strictStr = new ChatOptions { AdditionalProperties = new() { [ZiarnoKeys.StrictTools] = "true" } };
        var strictMax10 = new ChatOptions { AdditionalProperties = new() { [ZiarnoKeys.MaxStrictTools] = 10, [ZiarnoKeys.StrictToolPriority] = "a,b" } };
        var strictMax20 = new ChatOptions { AdditionalProperties = new() { [ZiarnoKeys.MaxStrictTools] = 20, [ZiarnoKeys.StrictToolPriority] = "a,b" } };
        var strictPrioDiff = new ChatOptions { AdditionalProperties = new() { [ZiarnoKeys.MaxStrictTools] = 10, [ZiarnoKeys.StrictToolPriority] = "b,a" } };
        Assert.Equal(PromptPrefixTracker.Fingerprint([baseMsg], strictBool).ToolsHash, PromptPrefixTracker.Fingerprint([baseMsg], strictStr).ToolsHash);
        Assert.NotEqual(PromptPrefixTracker.Fingerprint([baseMsg], strictMax10).ToolsHash, PromptPrefixTracker.Fingerprint([baseMsg], strictMax20).ToolsHash);
        Assert.NotEqual(PromptPrefixTracker.Fingerprint([baseMsg], strictMax10).ToolsHash, PromptPrefixTracker.Fingerprint([baseMsg], strictPrioDiff).ToolsHash);

        // 5. Content that is not transmitted (UsageContent, ErrorContent, approvals), null elements and the letter case of the role cause no drift.
        var cleanUser = new ChatMessage(ChatRole.User, [new TextContent("Hej")]);
        var noisyUser = new ChatMessage(new ChatRole("USER"),
        [
            new TextContent("Hej"),
            new UsageContent(new UsageDetails { InputTokenCount = 123 }),
            new ErrorContent("diagnostyka"),
            new ToolApprovalRequestContent("req-1", new FunctionCallContent("c1", "fn")),
            new ToolApprovalResponseContent("req-1", true, new FunctionCallContent("c1", "fn")),
        ]);
        noisyUser.Contents.Add(null!);
        Assert.Equal(
            PromptPrefixTracker.Fingerprint([cleanUser]).MessageHashes[0],
            PromptPrefixTracker.Fingerprint([noisyUser]).MessageHashes[0]);

        // 6. A cancelled token does not save state in the tracker, and null messages throw immediately, before the stream is enumerated.
        var tracker = new PromptPrefixTracker();
        var audited = new EchoChatClient().WithPromptPrefixAudit(tracker, (_, o) => o?.ConversationId);
        Assert.Throws<ArgumentNullException>(() => audited.GetStreamingResponseAsync(null!, cancellationToken: ct));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var convOpts = new ChatOptions { ConversationId = "conv-cancel" };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => audited.GetResponseAsync([baseMsg], convOpts, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in audited.GetStreamingResponseAsync([baseMsg], convOpts, cts.Token))
            {
            }
        });
        Assert.Equal(0, tracker.TrackedConversations);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class EchoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class CollectingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>What of an Anthropic turn counts: after a server-side fallback, in the usage counters, and in the next request.</summary>
public sealed class AnthropicTurnRulesTests
{
    [Theory]
    [InlineData("USD", false)]
    [InlineData("USD", true)]
    [InlineData("PLN", false)]
    [InlineData(null, false)]
    public async Task Extra_aliases_do_not_hide_an_unambiguous_serving_price(string? currency, bool different)
    {
        var reply = ProviderUsageFixture.Reply("Anthropic", false, usage => AddAttemptCounters(usage!.AsObject(), sticky: true));
        await using var server = new FaultyProvider(reply);
        var budget = new ChatUsageBudget();
        using var host = FallbackHost(server, budget, "USD", extraAlias: true, extraCurrency: currency, differentRate: different);
        using var payer = Ziarno.Budgets.LlmBudget.For(new("provider-usage"));
        using var scope = UsageScope.Begin();

        var response = await ProviderUsageFixture.Call(host, stream: false);

        var expected = (different ? 2 * 14655 + 4 * 722 : 14655 + 722) / 1_000_000m;
        Assert.Equal(expected, response.GetCost());
        Assert.Equal(expected, Assert.Single(scope.Records).Cost);
        Assert.Equal(expected, Assert.Single(budget.Settled));
    }

    [Theory]
    [InlineData(true, "general_harms", false)]
    [InlineData(false, "general_harms", false)]
    [InlineData(true, "bio", true)]
    [InlineData(false, "bio", true)]
    [InlineData(true, null, false)]
    [InlineData(false, null, false)]
    [InlineData(false, "general_harms", false, true)]
    [InlineData(true, "general_harms", false, true)]
    [InlineData(true, "unlisted", false)]
    [InlineData(false, "unlisted", false)]
    public async Task The_last_refusal_in_a_chain_is_billed_only_when_applicable(bool sticky, string? category, bool charged, bool malformed = false)
    {
        var root = JsonNode.Parse(ProviderUsageFixture.Read("anthropic-thinking-tool.json"))!;
        root["stop_reason"] = "refusal";
        root["stop_details"] = category is null ? null : new JsonObject { ["category"] = category };
        if (malformed) root.AsObject().Remove("content");
        else root["content"] = new JsonArray();
        var counters = root["usage"]!.AsObject();
        counters["output_tokens"] = 0;
        counters.Remove("output_tokens_details");
        AddAttemptCounters(counters, sticky);
        await using var server = new FaultyProvider(FaultyReply.Body(root.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = FallbackHost(server, budget, "USD");
        using var payer = Ziarno.Budgets.LlmBudget.For(new("provider-usage"));
        using var scope = UsageScope.Begin();

        if (malformed)
        {
            await Assert.ThrowsAsync<LlmException>(() => ProviderUsageFixture.Call(host, stream: false));
        }
        else
        {
            var response = await ProviderUsageFixture.Call(host, stream: false);
            Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
            Assert.Equal((719L, 0L), (response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount));
            Assert.Equal(((sticky ? 0 : 529 * 2 + 476 * 4) + (charged ? 719 : 0)) / 1_000_000m, response.GetCost());
        }

        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records, r => r.Operation == (malformed ? "abandoned" : "chat"));
        Assert.Equal(((sticky ? 0L : 529L) + (charged ? 719L : 0L), sticky ? 0L : 476L), (record.InputTokens, record.OutputTokens));
        Assert.Equal(((sticky ? 0 : 529 * 2 + 476 * 4) + (charged ? 719 : 0)) / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Theory]
    [InlineData("compaction")]
    [InlineData("search")]
    [InlineData("null")]
    [InlineData("missing")]
    public async Task A_billed_decline_uses_its_own_hop_even_when_the_report_is_partial(string variant)
    {
        var events = CallThenFallback();
        var hop = events.Single(e => e["content_block"] is JsonObject block && (string?)block["type"] == "fallback")["content_block"]!;
        hop["trigger"]!["category"] = "bio";
        hop["to"]!["model"] = "claude-haiku-5-5";
        var counters = events.Single(e => (string)e["type"]! == "message_delta")["usage"]!.AsObject();
        AddAttemptCounters(counters, sticky: false);
        var attempts = counters["iterations"]!.AsArray();
        attempts[0]!["output_tokens"] = 0;
        if (variant is "compaction" or "search")
        {
            var extra = JsonNode.Parse(ProviderUsageFixture.Read("anthropic-search-waits-for-tool.json"))!["usage"]!["iterations"]![0]!.DeepClone();
            if (variant == "compaction") extra["type"] = "compaction";
            attempts.Insert(0, extra);
        }
        else if (variant == "null") attempts[0]!["output_tokens"] = null;
        else attempts[0]!.AsObject().Remove("output_tokens");

        await using var server = new FaultyProvider(Stream(events));
        var budget = new ChatUsageBudget();
        await using var host = FallbackHost(server, budget, "USD");
        using var payer = Ziarno.Budgets.LlmBudget.For(new("provider-usage"));
        using var scope = UsageScope.Begin();

        var response = await ProviderUsageFixture.Call(host, stream: true);

        var record = Assert.Single(scope.Records);
        Assert.Equal((2108L, 342L), (record.InputTokens, record.OutputTokens));
        Assert.Equal((1579 + 342 + 529 * 2) / 1_000_000m, response.GetCost());
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Fact]
    public async Task Sticky_routing_keeps_input_and_cache_counters_from_message_start()
    {
        var reply = ProviderUsageFixture.Reply("Anthropic", true, usage =>
        {
            if (usage is not JsonObject u || (long)u["output_tokens"]! <= 4) return;
            foreach (var counter in (string[])["input_tokens", "cache_read_input_tokens", "cache_creation_input_tokens", "cache_creation"])
                u.Remove(counter);
            AddAttemptCounters(u, sticky: true);
        });
        await using var server = new FaultyProvider(reply);
        var budget = new ChatUsageBudget();
        await using var host = FallbackHost(server, budget, "USD");
        using var scope = UsageScope.Begin();

        var response = await ProviderUsageFixture.Call(host, stream: true);

        var record = Assert.Single(scope.Records);
        Assert.Equal((719L, 286L), (response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount));
        Assert.Equal((719L, 715L, 286L, UsageTokenSource.Provider), (record.InputTokens, record.CacheWriteInputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(0.001005m, response.GetCost());
    }

    [Fact]
    public async Task A_missing_attempt_input_is_estimated_without_a_budget()
    {
        var reply = ProviderUsageFixture.Reply("Anthropic", false, usage =>
        {
            AddAttemptCounters(usage!.AsObject(), sticky: false);
            usage["iterations"]![0]!.AsObject().Remove("input_tokens");
        });
        await using var server = new FaultyProvider(reply);
        var budget = new ChatUsageBudget();
        await using var host = FallbackHost(server, budget, "USD");
        using var scope = UsageScope.Begin();

        var response = await ProviderUsageFixture.Call(host, stream: false);

        var record = Assert.Single(scope.Records);
        Assert.True(record.InputTokens > 14655);
        Assert.Equal(1198, record.OutputTokens);
        Assert.Equal(UsageTokenSource.Mixed, record.TokenSource);
        Assert.True(response.GetCost() > (14655 + 722 + 476 * 4) / 1_000_000m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejected_answers_keep_billed_attempts_together_with_the_final_counters(bool streaming)
    {
        FaultyReply reply;
        if (streaming)
        {
            var events = Events("anthropic-thinking-tool.sse");
            var final = events.Single(e => (string)e["type"]! == "message_delta");
            AddAttemptCounters(final["usage"]!.AsObject(), sticky: false);
            final["delta"]!["stop_reason"] = "schema_enforcement_failed";
            reply = Stream(events);
        }
        else
        {
            var original = JsonNode.Parse(ProviderUsageFixture.Read("anthropic-web-search.json"))!;
            AddAttemptCounters(original["usage"]!.AsObject(), sticky: false);
            original.AsObject().Remove("content");
            reply = FaultyReply.Body(original.ToJsonString());
        }

        await using var server = new FaultyProvider(reply);
        var budget = new ChatUsageBudget();
        await using var host = FallbackHost(server, budget, "USD");
        using var payer = Ziarno.Budgets.LlmBudget.For(new("provider-usage"));
        using var scope = UsageScope.Begin();

        await Assert.ThrowsAsync<LlmException>(() => ProviderUsageFixture.Call(host, streaming));

        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        var (input, output) = streaming ? (719L, 286L) : (14655L, 722L);
        Assert.Equal((input + 529, output + 476), (record.InputTokens, record.OutputTokens));
        Assert.Equal((529 * 2 + 476 * 4 + input + output) / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Theory]
    [InlineData("bio", true)]
    [InlineData("frontier_llm", true)]
    [InlineData("reasoning_extraction", true)]
    [InlineData("general_harms", false)]
    [InlineData("cyber", false)]
    [InlineData(null, false)]
    public async Task A_decline_before_output_uses_the_billing_category_of_its_hop(string? category, bool charged)
    {
        var events = CallThenFallback();
        var hop = events.Single(e => e["content_block"] is JsonObject block && (string?)block["type"] == "fallback")["content_block"]!;
        hop["trigger"]!["category"] = category;
        hop["to"]!["model"] = "claude-haiku-5-5";
        var counters = events.Single(e => (string)e["type"]! == "message_delta")["usage"]!.AsObject();
        AddAttemptCounters(counters, sticky: false);
        counters["iterations"]![0]!["output_tokens"] = 0;
        await using var server = new FaultyProvider(Stream(events));
        var budget = new ChatUsageBudget();
        await using var host = FallbackHost(server, budget, "USD");
        using var payer = Ziarno.Budgets.LlmBudget.For(new("provider-usage"));
        using var scope = UsageScope.Begin();

        var response = await ProviderUsageFixture.Call(host, stream: true);

        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records);
        Assert.Equal((1579L, 342L), (response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount));
        Assert.Equal((1579L + (charged ? 529 : 0), 342L, 1263L, 314L),
            (record.InputTokens, record.OutputTokens, record.CachedInputTokens, record.CacheWriteInputTokens));
        Assert.Equal((1579 + 342 + (charged ? 529 * 2 : 0)) / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fallback_without_prices_retains_billed_tokens(bool streaming)
    {
        var reply = ProviderUsageFixture.Reply("Anthropic", streaming, usage =>
        {
            if (usage is JsonObject u && (!streaming || (long)u["output_tokens"]! > 4))
                AddAttemptCounters(u, sticky: false);
        });
        await using var server = new FaultyProvider(reply);
        await using var host = Host(server);
        using var scope = UsageScope.Begin();

        var response = await ProviderUsageFixture.Call(host, streaming);

        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records);
        var (input, output) = streaming ? (719L, 286L) : (14655L, 722L);
        Assert.Equal((input + 529, output + 476), (record.InputTokens, record.OutputTokens));
        Assert.Null(record.Cost);
        Assert.Null(response.GetCost());
    }

    // Only the billing fields of these recordings change. The two sets of counters come from separate real calls.
    private static void AddAttemptCounters(JsonObject usage, bool sticky, string serving = "claude-haiku-5-5")
    {
        var recorded = JsonNode.Parse(ProviderUsageFixture.Read("anthropic-fable-5-2.json"))!;
        var first = recorded["usage"]!["iterations"]![0]!.DeepClone();
        first["model"] = recorded["model"]!.DeepClone();
        var last = usage.DeepClone().AsObject();
        last.Remove("iterations");
        last["type"] = "fallback_message";
        last["model"] = serving;
        usage["iterations"] = sticky ? new JsonArray(last) : new JsonArray(first, last);
    }

    private static ServiceProvider FallbackHost(FaultyProvider server, ChatUsageBudget budget, string? otherCurrency, bool threshold = false,
        bool extraAlias = false, string? extraCurrency = null, bool differentRate = false)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0;
            options.Tools.EmptyTurnNudge = null;
            options.Providers["capture"] = new() { Type = "Anthropic", Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture" };
            options.Models["requested"] = new()
            {
                Provider = "capture", Model = "claude-fable-5-2", MaxOutputTokens = 128,
                Pricing = new()
                {
                    Currency = "USD", InputPerMillion = 2m, CachedInputPerMillion = 2m,
                    CacheWriteInputPerMillion = 2m, OutputPerMillion = 4m,
                    LongContextThresholdTokens = threshold ? 15_000 : null,
                    LongContextInputPerMillion = threshold ? 20m : null,
                    LongContextOutputPerMillion = threshold ? 40m : null,
                },
            };
            if (otherCurrency is not null)
            {
                options.Models["serving"] = new()
                {
                    Provider = "capture", Model = "claude-haiku-5-5", MaxOutputTokens = 128,
                    Pricing = new()
                    {
                        Currency = otherCurrency, InputPerMillion = 1m, CachedInputPerMillion = 1m,
                        CacheWriteInputPerMillion = 1m, OutputPerMillion = 1m,
                    },
                };
            }
            if (extraAlias)
            {
                options.Models["other"] = new()
                {
                    Provider = "capture", Model = "claude-haiku-5-5", MaxOutputTokens = 128,
                    Pricing = extraCurrency is null ? null : new()
                    {
                        Currency = extraCurrency, InputPerMillion = 1m, CachedInputPerMillion = 1m,
                        CacheWriteInputPerMillion = 1m, OutputPerMillion = differentRate ? 3m : 1m,
                    },
                };
            }
            options.Tasks["default"] = new() { Model = "requested" };
        }).AddAnthropic();
        services.AddSingleton<Ziarno.Budgets.ILlmBudget>(budget);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(true, false, "USD")]
    [InlineData(false, false, "USD")]
    [InlineData(true, true, "USD")]
    [InlineData(false, true, "USD")]
    [InlineData(true, false, null)]
    [InlineData(false, false, null)]
    [InlineData(true, false, "PLN")]
    [InlineData(false, false, "PLN")]
    public async Task Server_attempts_are_priced_once_without_replacing_the_answer_counters(bool streaming, bool sticky, string? currency)
    {
        var reply = ProviderUsageFixture.Reply("Anthropic", streaming, usage =>
        {
            if (usage is JsonObject u && (!streaming || (long)u["output_tokens"]! > 4))
                AddAttemptCounters(u, sticky);
        });
        await using var server = new FaultyProvider(reply);
        var budget = new ChatUsageBudget();
        await using var host = FallbackHost(server, budget, currency, threshold: true);
        using var payer = Ziarno.Budgets.LlmBudget.For(new("provider-usage"));
        using var scope = UsageScope.Begin();

        var response = await ProviderUsageFixture.Call(host, streaming);

        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records);
        var (input, output) = streaming ? (719L, 286L) : (14655L, 722L);
        Assert.Equal((input, output), (response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount));
        Assert.Equal((input + (sticky ? 0 : 529), output + (sticky ? 0 : 476)), (record.InputTokens, record.OutputTokens));
        Assert.Equal(streaming ? 715 : 11788, record.CacheWriteInputTokens);
        Assert.Equal(streaming ? 0 : 2861, record.CachedInputTokens);
        var expected = ((sticky ? 0 : 529 * 2 + 476 * 4) + (currency == "USD" ? input + output : 2 * input + 4 * output)) / 1_000_000m;
        Assert.Equal(expected, record.Cost);
        Assert.Equal(expected, response.GetCost());
        Assert.Equal("USD", record.Currency);
        Assert.Equal(expected, Assert.Single(budget.Settled));
    }

    [Fact]
    public async Task Server_search_iterations_are_already_in_the_usage_and_are_not_extra_attempts()
    {
        var body = ProviderUsageFixture.Read("anthropic-search-waits-for-tool-02.json");
        await using var server = new FaultyProvider(FaultyReply.Body(body));
        var budget = new ChatUsageBudget();
        await using var host = FallbackHost(server, budget, "USD");
        using var payer = Ziarno.Budgets.LlmBudget.For(new("provider-usage"));
        using var scope = UsageScope.Begin();

        var response = await ProviderUsageFixture.Call(host, stream: false);

        var record = Assert.Single(scope.Records);
        Assert.Equal((22897L, 418L), (record.InputTokens, record.OutputTokens));
        Assert.Equal((22897 * 2 + 418 * 4) / 1_000_000m, response.GetCost());
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    private const string Tool = "otworz_skrzynke";

    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "key", "2026-10-21",
        PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<JsonObject> Events(string fixture) =>
        [.. File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture))
            .Where(l => l.StartsWith("data: ", StringComparison.Ordinal)).Select(l => JsonNode.Parse(l[6..])!.AsObject())];

    private static FaultyReply Stream(IEnumerable<JsonObject> events) =>
        FaultyReply.Stream(string.Concat(events.Select(e => $"event: {(string)e["type"]!}\ndata: {e.ToJsonString()}\n\n")));

    /// <summary>
    /// The recorded turn with a call, then the <c>fallback</c> block in the documented form, then the recorded turn with text. This is the
    /// documented course of a stream in which the first model refuses partway through.
    /// </summary>
    private static List<JsonObject> CallThenFallback()
    {
        var refused = Events("anthropic-thinking-tool.sse").Where(e => (string)e["type"]! is not ("message_delta" or "message_stop")).ToList();
        var answer = Events("anthropic-text.sse").Where(e => (string)e["type"]! != "message_start").ToList();
        foreach (var block in answer.Where(e => e.ContainsKey("index")))
        {
            block["index"] = (int)block["index"]! + 3;
        }

        return
        [
            .. refused,
            JsonNode.Parse("""{"type":"content_block_start","index":2,"content_block":{"type":"fallback","from":{"model":"claude-fable-5-2"},"to":{"model":"claude-opus-5-6"},"trigger":{"type":"refusal","category":"cyber"}}}""")!.AsObject(),
            JsonNode.Parse("""{"type":"content_block_stop","index":2}""")!.AsObject(),
            .. answer,
        ];
    }

    private static ServiceProvider Host(FaultyProvider server, bool liteLlm = false)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture" };
            if (liteLlm)
            {
                o.Providers["anthropic"].Settings["LiteLlmErrors"] = "Always";
            }

            o.Models["haiku"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "haiku" };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Call_of_a_model_that_refused_partway_through_does_not_run_and_is_not_sent_back()
    {
        await using var server = new FaultyProvider(Stream(CallThenFallback()), Stream(Events("anthropic-text.sse")));
        await using var host = Host(server);
        var runs = 0;
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string? litera = null) => { runs++; return "ok"; }, Tool, "Opens a box.")] };
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var response = await chat.GetStreamingResponseAsync("Open box B.", options, Ct).ToChatResponseAsync(Ct);

        Assert.Equal((0, ChatFinishReason.Stop), (runs, response.FinishReason));
        Assert.DoesNotContain(response.Messages.SelectMany(m => m.Contents), c => c is FunctionCallContent);
        Assert.StartsWith("250 EUR", response.Text, StringComparison.Ordinal);

        await chat.GetStreamingResponseAsync([new(ChatRole.User, "Open box B."), .. response.Messages, new(ChatRole.User, "Thanks.")], options, Ct).ToChatResponseAsync(Ct);

        // The turn goes back from the record: the thinking of the model that answered, without the call and thinking of the one that refused.
        var turn = JsonNode.Parse(server.Bodies[1])!["messages"]![1]!["content"]!.AsArray();
        Assert.Equal(["thinking", "text"], turn.Select(b => (string)b!["type"]!));
        Assert.StartsWith("CAQSiwoK", (string)turn[0]!["signature"]!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tool_use")]
    [InlineData("end_turn")]
    public async Task Stream_through_LiteLLM_gives_out_the_same_calls_as_a_direct_one(string stopReason)
    {
        var events = Events("anthropic-thinking-tool.sse");
        events.Single(e => (string)e["type"]! == "message_delta")["delta"]!["stop_reason"] = stopReason;
        await using var server = new FaultyProvider(Stream(events));
        await using var host = Host(server, liteLlm: true);
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string litera) => "ok", Tool, "Opens a box.").AsDeclarationOnly()] };

        var response = await host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Open box B.", options, Ct).ToChatResponseAsync(Ct);

        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal("B", Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).Arguments?["litera"]?.ToString());
    }

    private static UsageDetails Usage(IEnumerable<JsonObject> events)
    {
        var state = new AnthropicStreamState("anthropic", "claude-haiku-5-5", () => "id");
        foreach (var e in events)
        {
            _ = state.Apply(e.ToJsonString());
        }

        return AnthropicChatClient.BuildResponse([state.Segment], "anthropic", "claude-haiku-5-5").Usage!;
    }

    private static (long?, long?, long?, long?, long?) Counters(UsageDetails usage) =>
        (usage.InputTokenCount, usage.CachedInputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount, usage.ReasoningTokenCount);

    /// <summary>The API reference makes the counters of <c>message_delta</c> nullable and allows more than one such event.</summary>
    [Fact]
    public void Null_counter_or_a_further_delta_without_counters_does_not_erase_the_reported_usage()
    {
        var recorded = Counters(Usage(Events("anthropic-text.sse")));
        Assert.All(new[] { recorded.Item1, recorded.Item2, recorded.Item3, recorded.Item4, recorded.Item5 }, c => Assert.True(c > 0));

        var nulls = Events("anthropic-text.sse");
        var usage = nulls.Single(e => (string)e["type"]! == "message_delta")["usage"]!.AsObject();
        foreach (var name in new[] { "input_tokens", "cache_read_input_tokens", "cache_creation_input_tokens" })
        {
            usage[name] = null;
        }

        Assert.Equal(recorded, Counters(Usage(nulls)));

        foreach (var further in new[] { """{"type":"message_delta","delta":{}}""", """{"type":"message_delta","delta":{},"usage":null}""", """{"type":"message_delta","delta":{},"usage":{"output_tokens":null}}""" })
        {
            var events = Events("anthropic-text.sse");
            events.Insert(events.Count - 1, JsonNode.Parse(further)!.AsObject());
            Assert.Equal(recorded, Counters(Usage(events)));
        }
    }

    private static JsonObject Build(ChatOptions options, params ChatMessage[] messages) =>
        AnthropicRequest.Build(messages, options, Settings, stream: false, useFallback: false);

    /// <summary>The API answers 400 to a system prompt or a turn of whitespace only; from the history, the turn would come back in every request.</summary>
    [Fact]
    public void Whitespace_alone_is_not_sent_as_the_system_prompt_or_as_a_turn()
    {
        var body = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-thinking-tool.json")))!.AsObject();
        body["stop_reason"] = "end_turn";
        body["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "\n\n" });
        using var document = JsonDocument.Parse(body.ToJsonString());
        var blank = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", "claude-haiku-5-5").Messages[0];

        var request = Build(new() { ModelId = "claude-haiku-5-5", Instructions = "  " }, new(ChatRole.System, "\n"), new(ChatRole.User, "Hi"), blank, new(ChatRole.User, "Hello?"));

        Assert.False(request.ContainsKey("system"));
        Assert.Equal("user", (string)Assert.Single(request["messages"]!.AsArray())!["role"]!);
    }

    [Theory]
    [InlineData("")]
    [InlineData("call.1")]
    public void Call_and_its_result_get_the_same_identifier(string id)
    {
        var body = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-thinking-tool.json")))!.AsObject();
        body["content"]!.AsArray().Single(b => (string)b!["type"]! == "tool_use")!["id"] = id;
        using var document = JsonDocument.Parse(body.ToJsonString());
        var recorded = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", "claude-haiku-5-5").Messages[0];
        ChatMessage foreign = new(ChatRole.Assistant, [new FunctionCallContent(id, Tool)]);

        foreach (var turn in new[] { recorded, foreign })
        {
            var messages = Build(new() { ModelId = "claude-haiku-5-5" },
                new(ChatRole.User, "Open box B."), turn, new(ChatRole.Tool, [new FunctionResultContent(id, "ok")]))["messages"]!;
            var call = messages[1]!["content"]!.AsArray().Single(b => (string)b!["type"]! == "tool_use")!;
            Assert.Equal((string)call["id"]!, (string)messages[2]!["content"]![0]!["tool_use_id"]!);
            Assert.Matches("^[a-zA-Z0-9_-]+$", (string)call["id"]!);
        }
    }

    [Theory]
    [InlineData("mediun", ReasoningEffort.Medium, "medium", null)]
    [InlineData("xhigh", ReasoningEffort.None, "xhigh", null)]
    [InlineData("none", ReasoningEffort.None, "low", "disabled")]
    [InlineData(null, ReasoningEffort.None, "low", "disabled")]
    public void Unknown_raw_effort_is_ignored_and_a_known_one_decides_about_thinking(string? raw, ReasoningEffort effort, string expected, string? thinking)
    {
        var options = new ChatOptions { ModelId = "claude-haiku-5-5", Reasoning = new() { Effort = effort } };
        if (raw is not null)
        {
            options.AdditionalProperties = new() { [ZiarnoKeys.Effort] = raw };
        }

        var body = Build(options, new ChatMessage(ChatRole.User, "Hi"));

        Assert.Equal((expected, thinking), ((string?)body["output_config"]!["effort"], (string?)body["thinking"]?["type"]));
    }
}

using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Pipeline;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>Real recordings with changes only in usage; the model is not replaced with a made-up response.</summary>
public sealed class ChatUsageTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Full_usage_from_the_recording_keeps_the_provider_price(bool streaming)
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming));
        var budget = new ChatUsageBudget();
        await using var host = ChatUsageFixture.Host(server, budget);
        using var payer = LlmBudget.For(new("chat-usage"));
        using var scope = UsageScope.Begin();
        var response = await ChatUsageFixture.Call(host, streaming);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Provider, record.TokenSource);
        Assert.Equal(response.Usage!.InputTokenCount, record.InputTokens);
        Assert.Equal(response.Usage.OutputTokenCount, record.OutputTokens);
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(response.Usage), record.Cost);
        Assert.Equal(record.Cost, response.GetCost());
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Theory]
    [InlineData(false, "OpenAI")]
    [InlineData(true, "OpenAI")]
    [InlineData(false, "AzureOpenAI")]
    [InlineData(true, "AzureOpenAI")]
    public async Task Partial_usage_without_total_keeps_the_known_input_and_the_output_reservation(bool streaming, string providerType)
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming, root =>
        {
            root["usage"]!.AsObject().Remove("output_tokens");
            root["usage"]!.AsObject().Remove("total_tokens");
        }));
        var budget = new ChatUsageBudget();
        await using var host = ChatUsageFixture.Host(server, budget, providerType);
        using var payer = LlmBudget.For(new("chat-usage"));
        using var scope = UsageScope.Begin();
        var response = await ChatUsageFixture.Call(host, streaming, new ChatOptions { MaxOutputTokens = 256 });
        var record = Assert.Single(scope.Records);
        Assert.Null(response.Usage?.OutputTokenCount);
        Assert.Equal(streaming ? 32 : 5175, record.InputTokens);
        Assert.Equal(256, record.OutputTokens);
        Assert.Equal(UsageTokenSource.Mixed, record.TokenSource);
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(record.InputTokens, record.CachedInputTokens, 256, record.CacheWriteInputTokens), record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, response.GetCost());
        output.WriteLine($"{providerType}/stream={streaming}: Mixed {record.InputTokens}/{record.OutputTokens}, cost={record.Cost}, reserve={Assert.Single(budget.Requests).EstimatedCost}");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Consistent_total_and_one_counter_give_exact_provider_data_without_repairing_raw(bool streaming, bool missingInput)
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming, root =>
            root["usage"]!.AsObject().Remove(missingInput ? "input_tokens" : "output_tokens")));
        await using var host = ChatUsageFixture.Host(server);
        using var scope = UsageScope.Begin();
        var response = await ChatUsageFixture.Call(host, streaming);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Provider, record.TokenSource);
        Assert.Equal(streaming ? 32 : 5175, record.InputTokens);
        Assert.Equal(streaming ? 90 : 15, record.OutputTokens);
        if (missingInput) Assert.Null(response.Usage?.InputTokenCount); else Assert.Null(response.Usage?.OutputTokenCount);
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(record.InputTokens, record.CachedInputTokens, record.OutputTokens, record.CacheWriteInputTokens), response.GetCost());
    }

    [Fact]
    public async Task Missing_input_keeps_cache_write_and_the_long_context_threshold_without_a_budget()
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(false, root =>
        {
            root["usage"]!.AsObject().Remove("input_tokens");
            root["usage"]!.AsObject().Remove("total_tokens");
        }));
        await using var host = ChatUsageFixture.Host(server, configure: options =>
        {
            var pricing = options.Models["model"].Pricing!;
            pricing.LongContextThresholdTokens = 4000;
            pricing.LongContextInputPerMillion = 2m;
            pricing.LongContextOutputPerMillion = 10m;
        });
        using var scope = UsageScope.Begin();
        var response = await ChatUsageFixture.Call(host, false);
        var record = Assert.Single(scope.Records);
        Assert.Null(response.Usage?.InputTokenCount);
        Assert.Equal(UsageTokenSource.Mixed, record.TokenSource);
        Assert.Equal(5172, record.InputTokens);
        Assert.Equal(5172, record.CacheWriteInputTokens);
        Assert.Equal(15, record.OutputTokens);
        Assert.Equal((5172 * 2.5m + 15 * 10m) / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, response.GetCost());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_counters_missing_keeps_the_known_total_without_reserving_extra_output(bool streaming)
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming, root =>
        {
            root["usage"]!.AsObject().Remove("input_tokens");
            root["usage"]!.AsObject().Remove("output_tokens");
        }));
        var budget = new ChatUsageBudget();
        await using var host = ChatUsageFixture.Host(server, budget);
        using var payer = LlmBudget.For(new("chat-usage"));
        using var scope = UsageScope.Begin();
        var response = await ChatUsageFixture.Call(host, streaming);
        var record = Assert.Single(scope.Records);
        Assert.Null(response.Usage?.InputTokenCount);
        Assert.Null(response.Usage?.OutputTokenCount);
        Assert.Equal(streaming ? 122 : 5190, response.Usage?.TotalTokenCount);
        Assert.Equal(response.Usage?.TotalTokenCount, record.InputTokens + record.OutputTokens);
        Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, response.GetCost());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Null_usage_is_not_a_parser_error_and_gives_an_estimate_instead_of_zero(bool streaming)
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming, root => root["usage"] = null));
        await using var host = ChatUsageFixture.Host(server);
        using var scope = UsageScope.Begin();
        var response = await ChatUsageFixture.Call(host, streaming);
        Assert.Null(response.Usage?.InputTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
        Assert.True(record.Cost > 0m);
        Assert.Equal(record.Cost, response.GetCost());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_zero_stays_provider_and_missing_pricing_does_not_give_zero_cost(bool noPricing)
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(false, root => root["usage"] = new System.Text.Json.Nodes.JsonObject
        {
            ["input_tokens"] = 0, ["output_tokens"] = 0, ["total_tokens"] = 0,
        }));
        await using var host = ChatUsageFixture.Host(server, configure: options => { if (noPricing) options.Models["model"].Pricing = null; });
        using var scope = UsageScope.Begin();
        var response = await ChatUsageFixture.Call(host, false);
        var record = Assert.Single(scope.Records);
        Assert.Equal(0, response.Usage?.InputTokenCount);
        Assert.Equal(0, response.Usage?.OutputTokenCount);
        Assert.Equal(UsageTokenSource.Provider, record.TokenSource);
        if (noPricing) { Assert.Null(record.Cost); Assert.Null(response.GetCost()); }
        else { Assert.Equal(0m, record.Cost); Assert.Equal(0m, response.GetCost()); }
    }

    [Fact]
    public async Task Dispose_right_after_the_tail_settles_one_abandoned_record_equal_to_settle()
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(true, root => root.Remove("usage")));
        var budget = new ChatUsageBudget();
        await using var host = ChatUsageFixture.Host(server, budget);
        using var payer = LlmBudget.For(new("chat-usage"));
        using var scope = UsageScope.Begin();
        var sawBilling = false;
        // The usage layer above failover takes the tail out of the stream, so the layer below it is read here.
        var models = Assert.IsType<FallbackChatClient>(host.GetRequiredService<IZiarno>().Chat().GetService(typeof(FallbackChatClient)));
        await foreach (var update in models.GetStreamingResponseAsync([new(ChatRole.User, ChatUsageFixture.Prompt)],
            cancellationToken: TestContext.Current.CancellationToken))
        {
            if (update.AdditionalProperties?.ContainsKey(ChatUsageAccounting.MetadataKey) == true) { sawBilling = true; break; }
        }
        Assert.True(sawBilling);
        var record = Assert.Single(scope.Records);
        Assert.Equal("abandoned", record.Operation);
        Assert.False(record.Success);
        Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
        Assert.Equal(128, record.OutputTokens);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, budget.Inner.Spent("chat-usage").Today);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Notes_between_the_layers_do_not_reach_the_application(bool streaming)
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming));
        await using var host = ChatUsageFixture.Host(server);
        List<AdditionalPropertiesDictionary?> seen = [];
        if (streaming)
        {
            await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync(ChatUsageFixture.Prompt,
                cancellationToken: TestContext.Current.CancellationToken))
            {
                seen.Add(update.AdditionalProperties);
            }
        }
        else
        {
            seen.Add((await ChatUsageFixture.Call(host, false)).AdditionalProperties);
        }

        var keys = seen.SelectMany(p => p?.Keys ?? []).ToList();
        Assert.Contains(ZiarnoKeys.Cost, keys);
        Assert.DoesNotContain(keys, key => key.StartsWith("ziarno.internal.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Default_2048_is_only_an_estimate_and_not_a_new_request_limit()
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(false, root => root.Remove("usage")));
        await using var host = ChatUsageFixture.Host(server, configure: options => options.Models["model"].MaxOutputTokens = null);
        using var scope = UsageScope.Begin();
        await ChatUsageFixture.Call(host, false);
        Assert.Equal(2048, Assert.Single(scope.Records).OutputTokens);
        var body = System.Text.Json.Nodes.JsonNode.Parse(Assert.Single(server.Requests).Body)!.AsObject();
        Assert.False(body.ContainsKey("max_output_tokens"));
    }

    [Fact]
    public async Task Failover_keeps_the_metadata_of_the_fallback_model_and_its_pricing()
    {
        await using var reject = new FaultyProvider(FaultyReply.Unauthorized());
        await using var spare = new FaultyProvider(ChatUsageFixture.Reply(false, root => root.Remove("usage")));
        var budget = new ChatUsageBudget();
        await using var host = ChatUsageFixture.Host(reject, budget, configure: options =>
        {
            options.Providers["spare"] = new() { Type = "OpenAI", Endpoint = spare.Url, ApiKey = "offline-fixture" };
            options.Models["fallback"] = new() { Provider = "spare", Model = "gpt-6-luna", MaxOutputTokens = 64,
                Pricing = new() { InputPerMillion = 2m, OutputPerMillion = 10m, Currency = "USD" } };
            options.Tasks["default"].Fallback = ["fallback"];
        });
        using var payer = LlmBudget.For(new("chat-usage"));
        using var scope = UsageScope.Begin();
        var response = await ChatUsageFixture.Call(host, false);
        var record = Assert.Single(scope.Records);
        Assert.Equal(("fallback", "spare", UsageTokenSource.Estimate), (record.Model, record.Provider, record.TokenSource));
        Assert.Equal(64, record.OutputTokens);
        Assert.Equal((record.InputTokens * 2m + 64 * 10m) / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, response.GetCost());
        Assert.Equal(new[] { 0m, record.Cost!.Value }, budget.Settled);
        Assert.Single(reject.Requests);
        Assert.Single(spare.Requests);
    }

    [Fact]
    public async Task Completed_hedging_loser_uses_the_same_snapshot_as_the_settlement()
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(false, root => root.Remove("usage")));
        ZiarnoOptions? configured = null;
        var budget = new ChatUsageBudget();
        await using var host = ChatUsageFixture.Host(server, budget, configure: options => configured = options);
        // The response as failover receives it, with the note that the usage layer above it takes out.
        var models = Assert.IsType<FallbackChatClient>(host.GetRequiredService<IZiarno>().Chat().GetService(typeof(FallbackChatClient)));
        ChatResponse response;
        using (LlmBudget.For(new("chat-usage")))
            response = await models.GetResponseAsync([new(ChatRole.User, ChatUsageFixture.Prompt)], cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(configured);
        var catalog = ZiarnoCatalog.Build(configured, ["OpenAI"]);
        var route = catalog.GetTask("default");
        var reporter = new UsageReporter(catalog, [], TimeProvider.System, NullLogger.Instance);
        var fallback = new FallbackChatClient([], new ModelHealth(configured.Failover, TimeProvider.System), configured.Failover, route,
            reporter, NullLogger.Instance, Ziarno.Tokens.TokenEstimator.ForProviderType("OpenAI"));
        using var scope = UsageScope.Begin();
        // The response has already completed in the real HTTP pipeline; this checks finalization of the loser without a clock race.
        await using var cancellation = new HedgeCancellation(CancellationToken.None);
        using var callback = cancellation.Token.Register(() => throw new InvalidOperationException("Synthetic error in the cancellation callback."));
        await fallback.AbandonLoserAsync(route.Primary, Task.FromResult(response), cancellation, new("chat-usage"));
        var record = Assert.Single(scope.Records);
        Assert.Equal("abandoned", record.Operation);
        Assert.False(record.Success);
        Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
        Assert.True(record.Cost > 0);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Single(server.Requests);
    }

    [Fact]
    public void Splitting_a_known_total_and_an_inconsistent_sum_do_not_zero_the_missing_parts()
    {
        var model = Model();
        var totalOnly = ChatUsageAccounting.Resolve(model, new UsageDetails { TotalTokenCount = 122 }, 32, 2048);
        Assert.Equal((32L, 90L, UsageTokenSource.Estimate), (totalOnly.Input, totalOnly.Output, totalOnly.Source));
        var bounded = ChatUsageAccounting.Resolve(model, new UsageDetails { TotalTokenCount = 122, CachedInputTokenCount = 40, ReasoningTokenCount = 20 }, 1000, 2048);
        Assert.Equal((102L, 20L), (bounded.Input, bounded.Output));
        var zero = ChatUsageAccounting.Resolve(model, new UsageDetails { TotalTokenCount = 0 }, 32, 2048);
        Assert.Equal((0L, 0L, UsageTokenSource.Provider, (decimal?)0m), (zero.Input, zero.Output, zero.Source, zero.Cost));
        var conflict = ChatUsageAccounting.Resolve(model, new UsageDetails { TotalTokenCount = 10, CachedInputTokenCount = 40, ReasoningTokenCount = 20 }, 32, 128);
        Assert.Equal((40L, 128L, UsageTokenSource.Estimate), (conflict.Input, conflict.Output, conflict.Source));
        var lower = ChatUsageAccounting.Resolve(model, new UsageDetails { ReasoningTokenCount = 500 }, 32, 128);
        Assert.Equal(500, lower.Output);
    }

    [Fact]
    public void Snapshot_json_keeps_the_price_and_refuses_another_model()
    {
        var value = ChatUsageAccounting.Resolve(Model(), null, 32, 128);
        var metadata = new AdditionalPropertiesDictionary();
        ChatUsageAccounting.Stamp(metadata, value);
        Assert.IsType<System.Text.Json.JsonElement>(metadata[ChatUsageAccounting.MetadataKey]);
        Assert.True(ChatUsageAccounting.TryRead(metadata, "model", "capture", out var read));
        Assert.Equal((value.Input, value.Output, value.Cached, value.Written, value.Source, value.Cost, value.Currency),
            (read.Input, read.Output, read.Cached, read.Written, read.Source, read.Cost, read.Currency));
        Assert.False(ChatUsageAccounting.TryRead(metadata, "foreign", "capture", out _));
    }

    [Fact]
    public void Full_multimodal_usage_keeps_the_existing_price_and_all_counters_in_the_snapshot()
    {
        // Pricing arithmetic metadata only: no model response and no model client.
        var pricing = new ModelPricing
        {
            Currency = "USD", InputPerMillion = 1m, OutputPerMillion = 5m,
            AudioInputPerMillion = 20m, AudioOutputPerMillion = 40m,
            ImageInputPerMillion = 30m, ImageOutputPerMillion = 60m,
        };
        var model = Model() with { Pricing = pricing };
        var usage = new UsageDetails
        {
            InputTokenCount = 100, OutputTokenCount = 50, InputAudioTokenCount = 20, OutputAudioTokenCount = 10,
            AdditionalCounts = new() { [ZiarnoKeys.ImageInputTokens] = 30, [ZiarnoKeys.ImageOutputTokens] = 15, ["custom-count"] = 7 },
        };
        var expected = pricing.Calculate(usage);
        Assert.NotEqual(pricing.Calculate(100, 0, 50), expected);
        var value = ChatUsageAccounting.Resolve(model, usage, 200, 128);
        Assert.Equal(UsageTokenSource.Provider, value.Source);
        Assert.Equal(expected, value.Cost);
        Assert.Equal(20, value.ToUsage().InputAudioTokenCount);
        Assert.Equal(10, value.ToUsage().OutputAudioTokenCount);
        var properties = new AdditionalPropertiesDictionary();
        ChatUsageAccounting.Stamp(properties, value);
        Assert.True(ChatUsageAccounting.TryRead(properties, "model", "capture", out var restored));
        var copied = restored.ToUsage();
        Assert.Equal(expected, pricing.Calculate(copied));
        Assert.Equal(usage.AdditionalCounts, copied.AdditionalCounts);
        copied.AdditionalCounts!["custom-count"] = 99;
        Assert.Equal(7, usage.AdditionalCounts["custom-count"]);
        Assert.Equal(7, value.ToUsage().AdditionalCounts!["custom-count"]);
    }

    [Fact]
    public void Sum_does_not_hide_an_unknown_cost_or_mix_currencies_and_skips_an_ordinary_failure()
    {
        static LlmUsageRecord Record(decimal? cost, string currency = "USD", bool success = true) => new()
        { Task = "t", Model = "m", Provider = "p", Cost = cost, Currency = currency, Success = success };
        using (var scope = UsageScope.Begin())
        {
            UsageScope.Report(Record(1m));
            UsageScope.Report(Record(null));
            Assert.Null(CallCostChatClient.Total(scope));
        }
        using (var scope = UsageScope.Begin())
        {
            UsageScope.Report(Record(1m));
            UsageScope.Report(Record(null, success: false));
            Assert.Equal((1m, "USD"), CallCostChatClient.Total(scope));
        }
        using (var scope = UsageScope.Begin())
        {
            UsageScope.Report(Record(1m));
            UsageScope.Report(Record(2m, "PLN"));
            Assert.Null(CallCostChatClient.Total(scope));
        }
    }

    private static ModelRoute Model() => new("model", "capture", "OpenAI", "gpt-6-luna", null, null, 128, null, null, false, ChatUsageFixture.Pricing());

    /// <summary>The provider charged for the whole response and Ziarno rejected it because of cut-off tool arguments: the cost must reach the budget and the record.</summary>
    [Theory]
    [InlineData(false, "openrouter-haiku-truncated-tool.json")]
    [InlineData(true, "openrouter-haiku-truncated-tool.sse")]
    public async Task Cut_off_tool_call_settles_the_usage_from_the_provider(bool streaming, string fixture)
    {
        await using var server = new FaultyProvider(FaultyReply.FromFile(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "chat-completions", fixture)));
        var budget = new ChatUsageBudget();
        await using var host = ChatUsageFixture.Host(server, budget, "OpenAICompatible");
        using var payer = LlmBudget.For(new("firma-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming));

        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
        var expected = ChatUsageFixture.Pricing().Calculate(565, 0, 40);   // usage from the recording
        var billed = Assert.Single(scope.Records, record => record.Operation == "abandoned");
        Assert.Equal((565L, 40L), (billed.InputTokens, billed.OutputTokens));
        Assert.Equal(UsageTokenSource.Provider, billed.TokenSource);
        Assert.Equal(LlmErrorKind.OutputTruncated, billed.Error);
        Assert.Equal(expected, billed.Cost);
        Assert.Equal(expected, Assert.Single(budget.Settled));
        Assert.Equal(expected, scope.Records.Sum(record => record.Cost ?? 0m));
    }

    /// <summary>The same through a LiteLLM gateway: tokens from the response, not an estimate with zero output.</summary>
    [Theory]
    [InlineData(false, "openrouter-haiku-truncated-tool.json")]
    [InlineData(true, "openrouter-haiku-truncated-tool.sse")]
    public async Task Cut_off_tool_call_through_LiteLLM_settles_the_usage_from_the_provider(bool streaming, string fixture)
    {
        await using var server = new FaultyProvider(FaultyReply.FromFile(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "chat-completions", fixture)));
        var budget = new ChatUsageBudget();
        await using var host = ChatUsageFixture.Host(server, budget, "OpenAICompatible", options =>
        {
            options.Providers["capture"].Settings["LiteLlmErrors"] = "Always";
            options.Transport.LiteLlmAttribution = new() { Endpoints = [server.Url.TrimEnd('/')], HmacKey = Convert.ToBase64String(new byte[32]) };
        });
        using var payer = LlmBudget.For(new("firma-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming));

        Assert.Equal((LlmErrorKind.OutputTruncated, ChatRecoveryMode.Stop), (error.Kind, error.ChatRecovery));   // the gateway retries, not Ziarno
        var expected = streaming ? 0.0000765m : ChatUsageFixture.Pricing().Calculate(565, 0, 40);   // in the stream the gateway gives the cost
        var billed = Assert.Single(scope.Records, record => record.Operation == "abandoned");
        Assert.Equal((565L, 40L), (billed.InputTokens, billed.OutputTokens));
        Assert.Equal(UsageTokenSource.Provider, billed.TokenSource);
        Assert.Equal(expected, Assert.Single(budget.Settled));
    }

    private static ServiceProvider GeminiHost(FaultyProvider server, ILlmBudget budget, int retries)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = retries;
            options.Retry.BaseDelayMs = 1;
            options.Tools.EmptyTurnNudge = null;
            options.Providers["gemini"] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "offline-fixture", Endpoint = server.Url + "v1beta" };
            options.Models["model"] = new() { Provider = "gemini", Model = "gemini-3.6-flash", MaxOutputTokens = 128, Pricing = ChatUsageFixture.Pricing() };
            options.Tasks["default"] = new() { Model = "model" };
        }).AddGoogle();
        services.AddSingleton<ILlmBudget>(budget);
        return services.BuildServiceProvider();
    }

    /// <summary>A Gemini recording; with a finish reason it is a response interrupted without content but with usage from the provider.</summary>
    private static FaultyReply GeminiReply(bool streaming, string? finish = null)
    {
        var recorded = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-text-after-limit.json")))!;
        if (finish is not null)
        {
            var candidate = recorded["candidates"]![0]!.AsObject();
            candidate["finishReason"] = finish;
            candidate.Remove("content");
        }

        var json = recorded.ToJsonString();
        return streaming ? FaultyReply.Stream("data: " + json + "\n\n") : FaultyReply.Body(json);
    }

    /// <summary>Gemini interrupted the response but reported usage: every attempt, including a retried one, reaches the budget and the record.</summary>
    [Theory]
    [InlineData(false, "OTHER", 0)]
    [InlineData(true, "OTHER", 0)]
    [InlineData(false, "MALFORMED_RESPONSE", 1)]
    [InlineData(true, "MALFORMED_RESPONSE", 1)]
    [InlineData(false, "MALFORMED_FUNCTION_CALL", 1)]
    public async Task Interrupted_Gemini_response_settles_the_usage_of_all_attempts(bool streaming, string finish, int retries)
    {
        await using var server = new FaultyProvider(GeminiReply(streaming, finish));   // the last reply repeats
        var budget = new ChatUsageBudget();
        await using var host = GeminiHost(server, budget, retries);
        using var payer = LlmBudget.For(new("firma-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming));

        Assert.Equal((LlmErrorKind.ServerError, finish), (error.Kind, error.ProviderCode));
        var attempts = retries + 1;
        var expected = ChatUsageFixture.Pricing().Calculate(401, 0, 84) * attempts;   // usage from the recording
        var billed = Assert.Single(scope.Records, record => record.Operation == "abandoned");
        Assert.Equal((401L * attempts, 84L * attempts), (billed.InputTokens, billed.OutputTokens));
        Assert.Equal(UsageTokenSource.Provider, billed.TokenSource);
        Assert.Equal(expected, billed.Cost);
        Assert.Equal(expected, Assert.Single(budget.Settled));
    }

    /// <summary>A successful retry does not erase the cost of the attempt that Gemini interrupted.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Successful_retry_after_an_interrupted_Gemini_response_counts_both_attempts(bool streaming)
    {
        await using var server = new FaultyProvider(GeminiReply(streaming, "OTHER"), GeminiReply(streaming));
        var budget = new ChatUsageBudget();
        await using var host = GeminiHost(server, budget, retries: 1);
        using var payer = LlmBudget.For(new("firma-a"));

        var response = await ChatUsageFixture.Call(host, streaming);

        var expected = ChatUsageFixture.Pricing().Calculate(401, 0, 84) * 2;
        Assert.Equal(expected, Assert.Single(budget.Settled));
        Assert.Equal(expected, response.GetCost());
    }

    /// <summary>A retry interrupted midway costs separately, next to the attempt that Gemini interrupted earlier.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_retry_after_an_interrupted_Gemini_response_counts_both_attempts(bool streaming)
    {
        // Streaming: a chunk with the recorded text and an end without finishReason. Without streaming: the provider stays silent and the user gives up.
        var recorded = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-text-after-limit.json")))!.AsObject();
        recorded["candidates"]![0]!.AsObject().Remove("finishReason");
        recorded.Remove("usageMetadata");
        var interrupted = streaming ? FaultyReply.Stream("data: " + recorded.ToJsonString() + "\n\n") : FaultyReply.Silent();

        var alone = await SettledAsync(interrupted);
        var both = await SettledAsync(GeminiReply(streaming, "OTHER"), interrupted);

        Assert.True(alone > 0);
        Assert.Equal(alone + ChatUsageFixture.Pricing().Calculate(401, 0, 84), both);

        async Task<decimal> SettledAsync(params FaultyReply[] replies)
        {
            await using var server = new FaultyProvider(replies);
            var budget = new ChatUsageBudget();
            await using var host = GeminiHost(server, budget, retries: replies.Length - 1);
            using var payer = LlmBudget.For(new("firma-a"));
            using var scope = UsageScope.Begin();
            if (streaming)
            {
                await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: true));
            }
            else
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                var call = host.GetRequiredService<IZiarno>().Chat().GetResponseAsync(ChatUsageFixture.Prompt, cancellationToken: stop.Token);
                await server.WaitForRequestsAsync(replies.Length, cancellationToken: TestContext.Current.CancellationToken);
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            }

            var settled = Assert.Single(budget.Settled);
            Assert.Equal(settled, Assert.Single(scope.Records, record => record.Operation == "abandoned").Cost);
            return settled;
        }
    }

    /// <summary>The provider's last update carries the final usage: stopping on it costs the same as reading the stream to the end.</summary>
    [Fact]
    public async Task Stopping_on_the_finish_update_records_the_same_usage_as_reading_to_the_end()
    {
        var recordings = new List<(long Input, long Output, UsageTokenSource Source, decimal? Cost)>();
        foreach (var stop in new[] { false, true })
        {
            // The recording without the output counter: it follows from the total.
            await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming: true, root => root["usage"]!.AsObject().Remove("output_tokens")));
            var budget = new ChatUsageBudget();
            await using var host = ChatUsageFixture.Host(server, budget);
            using var payer = LlmBudget.For(new("company-a"));
            using var scope = UsageScope.Begin();
            await foreach (var update in host.GetRequiredService<IZiarno>().Chat()
                .GetStreamingResponseAsync(ChatUsageFixture.Prompt, cancellationToken: TestContext.Current.CancellationToken))
            {
                if (stop && update.FinishReason is not null)
                {
                    break;
                }
            }

            var record = Assert.Single(scope.Records);
            Assert.Equal(stop ? "abandoned" : "chat", record.Operation);
            Assert.Equal(record.Cost, Assert.Single(budget.Settled));
            recordings.Add((record.InputTokens, record.OutputTokens, record.TokenSource, record.Cost));
        }

        Assert.True(recordings[0].Output > 0);
        Assert.Equal(recordings[0], recordings[1]);
    }
}

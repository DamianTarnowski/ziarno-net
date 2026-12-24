using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Budgets;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>Authentic pause_turn JSON and truncated SSE; stop_reason is not changed and no model response is made up.</summary>
public sealed class AnthropicPartialUsageBaselineTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(400, LlmErrorKind.InvalidRequest)]
    [InlineData(500, LlmErrorKind.ServerError)]
    public async Task Authentic_pause_turn_and_a_rejected_continuation_keep_the_paid_prefix(int status, LlmErrorKind kind)
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Pause()), FaultyReply.Status(status));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("pause"));
        using var usage = UsageScope.Begin();
        var error = await Assert.ThrowsAsync<LlmException>(() => Plain(host));
        Assert.Equal(kind, error.Kind);
        Assert.Equal(2, server.Requests.Count);
        Continuation(server);
        var record = Assert.Single(usage.Records, value => value.Operation == "abandoned");
        Assert.Equal(456020, record.InputTokens); Assert.Equal(1711, record.OutputTokens);
        Assert.Equal(UsageTokenSource.Provider, record.TokenSource);
        Assert.Equal(464575m / 1_000_000m, record.Cost); // 456020×1 +1711×5. The search fee is outside this price list.
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, budget.Inner.Spent("pause").Today);
        Assert.Single(budget.Requests);
    }

    [Fact]
    public async Task LiteLlm_does_not_retry_the_whole_round_after_accepting_pause_turn()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Pause()), FaultyReply.ServerError(),
            FaultyReply.Body(ProviderUsageFixture.Read("anthropic-web-search.json")));
        await using var host = Host(server, budget: null, retry: 1, liteLlm: true);
        var error = await Assert.ThrowsAsync<LlmException>(() => Plain(host));
        Assert.Equal(ChatRecoveryMode.Stop, error.ChatRecovery);
        Assert.Equal(2, server.Requests.Count);
        Continuation(server);
    }

    [Fact]
    public void For_an_empty_LiteLlm_refusal_the_status_and_header_decide()
    {
        using var response = new HttpResponseMessage();
        response.Headers.Add("rate_limit_type", "requests");
        var denied = AnthropicLiteLlm.Map(403, response.Headers, "", "qa", "claude")!;
        var rate = AnthropicLiteLlm.Map(429, response.Headers, "", "qa", "claude")!;
        Assert.Equal((LlmErrorKind.Unauthorized, ChatRecoveryMode.Stop), (denied.Kind, denied.ChatRecovery));
        Assert.Equal((LlmErrorKind.RateLimited, ChatRecoveryMode.SameRouteOnly), (rate.Kind, rate.ChatRecovery));
        Assert.Null(AnthropicLiteLlm.Map(429, response.Headers, "", "native", "claude", knownGateway: false));
    }

    [Fact]
    public async Task Authentic_pause_turn_error_and_retry_success_count_every_paid_HTTP_once()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Pause()), FaultyReply.ServerError(),
            FaultyReply.Body(ProviderUsageFixture.Read("anthropic-web-search.json")));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, retry: 1);
        using var payer = LlmBudget.For(new("pause-retry"));
        using var usage = UsageScope.Begin();
        var response = await Plain(host);
        Assert.Equal(3, server.Requests.Count);
        Continuation(server);
        var record = Assert.Single(usage.Records);
        Assert.True(record.Success);
        Assert.Equal(470675, record.InputTokens); Assert.Equal(2433, record.OutputTokens);
        Assert.Equal(2861, record.CachedInputTokens); Assert.Equal(11788, record.CacheWriteInputTokens);
        Assert.Equal(UsageTokenSource.Provider, record.TokenSource);
        Assert.Equal(483212.1m / 1_000_000m, record.Cost); // 464575 +6 +2861×.1 +11788×1.25 +722×5.
        Assert.Equal(14655, response.Usage!.InputTokenCount); Assert.Equal(722, response.Usage.OutputTokenCount);
        Assert.Equal(record.Cost, response.GetCost());
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, budget.Inner.Spent("pause-retry").Today);
        Assert.Single(budget.Requests);
    }

    [Fact]
    public async Task Pause_without_usage_does_not_disappear_despite_a_rejected_continuation()
    {
        var body = JsonNode.Parse(Pause())!;
        var unchanged = body.DeepClone();
        body.AsObject().Remove("usage"); unchanged.AsObject().Remove("usage");
        Assert.True(JsonNode.DeepEquals(body, unchanged));
        await using var server = new FaultyProvider(FaultyReply.Body(body.ToJsonString()), FaultyReply.BadRequest());
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("pause-missing"));
        using var usage = UsageScope.Begin();
        await Assert.ThrowsAsync<LlmException>(() => Plain(host));
        var record = Assert.Single(usage.Records, value => value.Operation == "abandoned");
        Assert.Equal(UsageTokenSource.Estimate, record.TokenSource);
        Assert.Equal(budget.Requests.Single().EstimatedCost, record.Cost);
        Assert.True(record.Cost > 0);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Unknown_second_HTTP_after_pause_adds_its_own_estimate_to_the_prefix()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(Pause()), FaultyReply.Drop());
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("pause-unknown"));
        using var usage = UsageScope.Begin();
        await Assert.ThrowsAsync<LlmException>(() => Plain(host));
        var input = budget.Requests.Single().EstimatedCost * 1_000_000m - 4096 * 5m;
        Assert.Equal(decimal.Truncate(input), input);
        var record = Assert.Single(usage.Records, value => value.Operation == "abandoned");
        Assert.Equal(UsageTokenSource.Mixed, record.TokenSource);
        Assert.Equal(456020 + checked((long)input), record.InputTokens);
        Assert.Equal(1711, record.OutputTokens);
        Assert.Equal((464575m + input) / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, budget.Inner.Spent("pause-unknown").Today);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Received_cache_write_does_not_disappear_after_a_disconnect_before_the_first_text()
    {
        await using var server = new FaultyProvider(Cut());
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("partial", "actor"));
        using var usage = UsageScope.Begin();
        var error = await Assert.ThrowsAsync<LlmException>(() => Read(host));
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.Single(server.Requests);
        output.WriteLine($"authentic-message-start: HTTP={server.Requests.Count}, abandoned={usage.Records.Count(value => value.Operation == "abandoned")}, settled={budget.Settled.Single()}, spent={budget.Inner.Spent("partial").Today}; pauseProof=false");
        var record = Assert.Single(usage.Records, value => value.Operation == "abandoned");
        Assert.False(record.Success);
        Assert.Equal(UsageTokenSource.Mixed, record.TokenSource);
        Assert.Equal(719, record.InputTokens);
        Assert.Equal(715, record.CacheWriteInputTokens);
        Assert.Equal(4, record.OutputTokens); // The initial output of 4 is a lower bound, not the final usage.
        Assert.Equal(917.75m / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, budget.Inner.Spent("partial").Today);
        Assert.Equal(record.Cost, usage.TotalCost);
        Assert.Single(budget.Requests);
    }

    [Fact]
    public async Task Retry_after_metadata_sums_the_failed_HTTP_and_the_success_exactly_once()
    {
        await using var server = new FaultyProvider(Cut(), FaultyReply.Stream(Recording()));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, retry: 1);
        using var payer = LlmBudget.For(new("retry", "actor"));
        using var usage = UsageScope.Begin();
        var response = await Read(host);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(719, response.Usage!.InputTokenCount); // The public raw usage still describes the last successful invocation.
        Assert.Equal(286, response.Usage.OutputTokenCount);
        var record = Assert.Single(usage.Records);
        Assert.True(record.Success);
        Assert.Equal(UsageTokenSource.Mixed, record.TokenSource);
        Assert.Equal(1438, record.InputTokens);
        Assert.Equal(1430, record.CacheWriteInputTokens);
        Assert.Equal(290, record.OutputTokens);
        Assert.Equal(3245.5m / 1_000_000m, record.Cost);
        Assert.Equal(record.Cost, response.GetCost());
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, budget.Inner.Spent("retry").Today);
        Assert.Single(budget.Requests); // ModelCost stays above the retry layer.
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Metrics_remain_without_a_budget_or_a_price_list(bool hasBudget, bool hasPrice)
    {
        await using var server = new FaultyProvider(Cut());
        var budget = new ChatUsageBudget();
        await using var host = Host(server, hasBudget ? budget : null, pricing: hasPrice);
        using var payer = LlmBudget.For(new("optional"));
        using var usage = UsageScope.Begin();
        await Assert.ThrowsAsync<LlmException>(() => Read(host));
        var record = Assert.Single(usage.Records, value => value.Operation == "abandoned");
        Assert.Equal(715, record.CacheWriteInputTokens);
        Assert.Equal(UsageTokenSource.Mixed, record.TokenSource);
        if (hasPrice) Assert.Equal(917.75m / 1_000_000m, record.Cost); else Assert.Null(record.Cost);
        Assert.Empty(budget.Requests);
        Assert.Empty(budget.Settled);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Dispose_before_enumeration_starts_does_not_send_HTTP()
    {
        await using var server = new FaultyProvider(Cut());
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var usage = UsageScope.Begin();
        var stream = host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Próba.", Options(), TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);
        await stream.DisposeAsync();
        Assert.Empty(server.Requests);
        Assert.Empty(usage.Records);
        Assert.Empty(budget.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_after_a_fragment_or_full_usage_settles_the_observed_segment(bool afterUsage)
    {
        await using var server = new FaultyProvider(FaultyReply.Stream(Recording()));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("dispose"));
        using var usage = UsageScope.Begin();
        // After FunctionCallContent the MEAI loop buffers Usage until the model is fully drained and the success is recorded.
        // The first thinking fragment comes earlier: abandoning it still interrupts the model.
        await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Próba.", Options(), TestContext.Current.CancellationToken))
            if (!afterUsage || update.Contents.OfType<UsageContent>().Any()) break;
        var record = Assert.Single(usage.Records);
        Assert.Equal(afterUsage ? "chat" : "abandoned", record.Operation);
        if (afterUsage) Assert.True(record.Success); else Assert.False(record.Success);
        Assert.Equal(719, record.InputTokens);
        Assert.Equal(715, record.CacheWriteInputTokens);
        if (afterUsage) Assert.Equal(286, record.OutputTokens); else Assert.True(record.OutputTokens >= 4);
        Assert.Equal(afterUsage ? UsageTokenSource.Provider : UsageTokenSource.Mixed, record.TokenSource);
        if (afterUsage) Assert.Equal(2327.75m / 1_000_000m, record.Cost);
        else Assert.True(record.Cost >= 917.75m / 1_000_000m);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, budget.Inner.Spent("dispose").Today);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_turned_into_a_provider_error()
    {
        // Event 4 has an empty thinking_delta. Only event 6 returns the thinking block; FunctionCallContent comes later.
        await using var server = new FaultyProvider(FaultyReply.Stream(Recording(), breakAfter: 6, then: StreamEnd.Hold));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("cancel"));
        using var usage = UsageScope.Begin();
        using var ct = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        ct.CancelAfter(TimeSpan.FromSeconds(10)); // Backstop of the test harness, not a change of the provider timeout.
        await using (var stream = host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Próba.", Options(), ct.Token).GetAsyncEnumerator(ct.Token))
        {
            Assert.True(await stream.MoveNextAsync());
            Assert.IsType<TextReasoningContent>(Assert.Single(stream.Current.Contents));
            Assert.False(ct.IsCancellationRequested);
            ct.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.MoveNextAsync().AsTask());
        }
        var record = Assert.Single(usage.Records, value => value.Operation == "abandoned");
        Assert.Equal(715, record.CacheWriteInputTokens);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.True(ct.IsCancellationRequested);
    }

    [Fact]
    public async Task Concurrent_calls_of_a_shared_client_have_separate_observations_and_payers()
    {
        await using var server = new FaultyProvider(Cut(), Cut());
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        async Task<LlmUsageRecord> Call(string tenant)
        {
            using var payer = LlmBudget.For(new(tenant, "same-user"));
            using var usage = UsageScope.Begin();
            await Assert.ThrowsAsync<LlmException>(() => Read(host));
            return Assert.Single(usage.Records, value => value.Operation == "abandoned");
        }
        var rows = await Task.WhenAll(Call("a"), Call("b"));
        Assert.Equal(new[] { "a", "b" }, rows.Select(value => value.Tenant));
        Assert.All(rows, row => { Assert.Equal(715, row.CacheWriteInputTokens); Assert.Equal(917.75m / 1_000_000m, row.Cost); });
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(2, budget.Requests.Count);
        Assert.Equal(2, budget.Settled.Count);
        Assert.Equal(rows[0].Cost, budget.Inner.Spent("a").Today);
        Assert.Equal(rows[1].Cost, budget.Inner.Spent("b").Today);
    }

    internal static string Recording() => ProviderUsageFixture.Read("anthropic-thinking-tool.sse");
    private static string Pause()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-pause-web-search.json");
        var bytes = File.ReadAllBytes(path);
        Assert.Equal("d774cc376312eb68905248cca13335d1016a13475fedc57bc00be3595e286bd4", Convert.ToHexStringLower(SHA256.HashData(bytes)));
        using var json = JsonDocument.Parse(bytes);
        Assert.Equal("pause_turn", json.RootElement.GetProperty("stop_reason").GetString());
        return System.Text.Encoding.UTF8.GetString(bytes);
    }
    private static ChatOptions SearchOptions() => new() { ToolMode = ChatToolMode.Auto, Tools = [new HostedWebSearchTool()], AllowMultipleToolCalls = false, MaxOutputTokens = 4096 };
    private static Task<ChatResponse> Plain(ServiceProvider host) => host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("Próba protokołu kontynuacji.", SearchOptions(), TestContext.Current.CancellationToken);
    private static void Continuation(FaultyProvider server)
    {
        var first = JsonNode.Parse(server.Requests[0].Body)!;
        var second = JsonNode.Parse(server.Requests[1].Body)!;
        Assert.True(JsonNode.DeepEquals(first["tools"], second["tools"]));
        Assert.Equal("assistant", second["messages"]!.AsArray().Last()!["role"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Pause())!["content"], second["messages"]!.AsArray().Last()!["content"]));
    }
    internal static FaultyReply Cut() => FaultyReply.Stream(Recording(), breakAfter: 1, then: StreamEnd.End);
    internal static ChatOptions Options()
    {
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":true}""");
        return new() { ToolMode = ChatToolMode.None, Tools = [AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Deklaracja nagrania, bez callbacka.", schema.RootElement.Clone())] };
    }
    internal static async Task<ChatResponse> Read(ServiceProvider host)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Próba.", Options(), TestContext.Current.CancellationToken)) updates.Add(update);
        return updates.ToChatResponse();
    }
    internal static ServiceProvider Host(FaultyProvider server, ILlmBudget? budget, int retry = 0, bool pricing = true, bool liteLlm = false)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = retry; options.Tools.EmptyTurnNudge = "";
            options.Providers["capture"] = new() { Type = "Anthropic", Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture",
                TimeoutSeconds = 10, Settings = new() { ["PromptCaching"] = "false", ["RefusalFallback"] = "false", ["WebSearchMaxUses"] = "12" } };
            if (liteLlm) options.Providers["capture"].Settings["LiteLlmErrors"] = "Always";
            options.Models["model"] = new() { Provider = "capture", Model = "claude-haiku-5-5", MaxOutputTokens = 128,
                Pricing = pricing ? new() { Currency = "USD", InputPerMillion = 1m, CachedInputPerMillion = .1m, CacheWriteInputPerMillion = 1.25m, OutputPerMillion = 5m } : null };
            options.Tasks["default"] = new() { Model = "model", ToolPreselection = false, EmptyTurnNudge = "" };
        }).AddAnthropic();
        if (budget is not null) services.AddSingleton<ILlmBudget>(budget);
        return services.BuildServiceProvider();
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.Pipeline;
using Ziarno.Testing;
using Ziarno.Budgets;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>Authentic JSON/SSE recordings with only the usage changed, and aggregation of authentic segments.</summary>
public sealed class ProviderUsageTests
{
    [Theory]
    [InlineData("Anthropic", false)]
    [InlineData("Anthropic", true)]
    [InlineData("GeminiApi", false)]
    [InlineData("GeminiApi", true)]
    public async Task Full_usage_and_zero_keep_the_provider_source_and_the_same_budget_cost(string provider, bool stream)
    {
        foreach (var zero in new[] { false, true })
        {
            await using var server = new FaultyProvider(ProviderUsageFixture.Reply(provider, stream, zero ? Zero : null));
            var budget = new ChatUsageBudget();
            await using var host = ProviderUsageFixture.Host(server, provider, budget);
            using var payer = LlmBudget.For(new("provider-usage"));
            using var scope = UsageScope.Begin();
            var response = await ProviderUsageFixture.Call(host, stream);
            var record = Assert.Single(scope.Records);
            Assert.Equal(UsageTokenSource.Provider, record.TokenSource);
            Assert.Equal(response.Usage!.InputTokenCount, record.InputTokens);
            Assert.Equal(response.Usage.OutputTokenCount, record.OutputTokens);
            Assert.Equal(record.Cost, Assert.Single(budget.Settled));
            Assert.Equal(record.Cost, response.GetCost());
            if (zero) Assert.Equal(0m, record.Cost); else Assert.True(record.Cost > 0);
            Assert.Single(server.Requests);
        }
    }

    [Theory]
    [InlineData("Anthropic", false, true)]
    [InlineData("Anthropic", true, true)]
    [InlineData("Anthropic", false, false)]
    [InlineData("Anthropic", true, false)]
    [InlineData("GeminiApi", false, true)]
    [InlineData("GeminiApi", true, true)]
    [InlineData("GeminiApi", false, false)]
    [InlineData("GeminiApi", true, false)]
    public async Task Partial_counter_without_Total_has_null_raw_and_an_explicit_settlement(string provider, bool stream, bool input)
    {
        var key = provider == "Anthropic" ? input ? "input_tokens" : "output_tokens" : input ? "promptTokenCount" : "candidatesTokenCount";
        await using var server = new FaultyProvider(ProviderUsageFixture.Reply(provider, stream, usage =>
        {
            usage!.AsObject().Remove(key); usage.AsObject().Remove("totalTokenCount");
        }));
        var budget = new ChatUsageBudget();
        await using var host = ProviderUsageFixture.Host(server, provider, budget);
        using var payer = LlmBudget.For(new("provider-usage"));
        using var scope = UsageScope.Begin();
        var response = await ProviderUsageFixture.Call(host, stream);
        if (input) Assert.Null(response.Usage?.InputTokenCount); else Assert.Null(response.Usage?.OutputTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.Equal(UsageTokenSource.Mixed, record.TokenSource);
        Assert.True(record.Cost > 0);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, response.GetCost());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Anthropic_aggregation_keeps_known_segments_when_one_counter_is_missing(bool input)
    {
        var full = JsonNode.Parse(ProviderUsageFixture.Read("anthropic-web-search.json"))!;
        var missing = full.DeepClone(); missing["usage"]!.AsObject().Remove(input ? "input_tokens" : "output_tokens");
        using var first = JsonDocument.Parse(full.ToJsonString()); using var second = JsonDocument.Parse(missing.ToJsonString());
        var response = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(first.RootElement), AnthropicSegment.FromJson(second.RootElement)], "capture", "claude-haiku-5-5");
        var raw = Assert.IsType<UsageDetails>(response.Usage);
        if (input) Assert.Null(raw.InputTokenCount); else Assert.Null(raw.OutputTokenCount);
        var billing = ChatUsageAccounting.Resolve(Model("Anthropic"), raw, 1, 128);
        // Two authentic segments: the known cache of the second one does not disappear together with its missing input.
        Assert.Equal(input ? 29304 : 29310, billing.Input);
        Assert.Equal(input ? 1444 : 722, billing.Output);
        Assert.Equal(UsageTokenSource.Mixed, billing.Source);
        Assert.Equal((billing.Input + billing.Output) / 1_000_000m, billing.Cost);
    }

    [Fact]
    public void Anthropic_start_output_is_not_the_final_counter_when_the_delta_lacks_it()
    {
        var state = new AnthropicStreamState("capture", "claude-haiku-5-5", () => "fixture");
        foreach (var line in ProviderUsageFixture.Read("anthropic-thinking-tool.sse").Split('\n'))
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var root = JsonNode.Parse(line[6..])!.AsObject();
            if (root["type"]?.GetValue<string>() == "message_delta") root["usage"]!.AsObject().Remove("output_tokens");
            _ = state.Apply(root.ToJsonString());
        }
        Assert.True(state.Completed);
        var response = AnthropicChatClient.BuildResponse([state.Segment], "capture", "claude-haiku-5-5");
        Assert.Null(response.Usage!.OutputTokenCount);
        var billing = ChatUsageAccounting.Resolve(Model("Anthropic"), response.Usage, 1, 128);
        Assert.Equal(719, billing.Input); Assert.Equal(128, billing.Output);
        Assert.Equal(UsageTokenSource.Mixed, billing.Source);
    }

    [Fact]
    public void Anthropic_incomplete_cache_write_is_a_private_floor_and_not_a_full_raw_counter()
    {
        var full = JsonNode.Parse(ProviderUsageFixture.Read("anthropic-web-search.json"))!;
        var partial = full.DeepClone(); partial["usage"]!["cache_creation_input_tokens"] = -1;
        using var a = JsonDocument.Parse(full.ToJsonString()); using var b = JsonDocument.Parse(partial.ToJsonString());
        var raw = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(a.RootElement), AnthropicSegment.FromJson(b.RootElement)], "capture", "fixture").Usage!;
        Assert.Null(raw.InputTokenCount);
        Assert.False(raw.AdditionalCounts?.ContainsKey(ZiarnoKeys.CacheWriteTokens) == true);
        var pricing = Model("Anthropic").Pricing!; pricing.CacheWriteInputPerMillion = 2m;
        var billing = ChatUsageAccounting.Resolve(Model("Anthropic") with { Pricing = pricing }, raw, 1, 128);
        Assert.Equal(11788, billing.Written); Assert.Equal(5722, billing.Cached); Assert.Equal(17522, billing.Input);
        Assert.Equal(30754m / 1_000_000m, billing.Cost);
    }

    [Fact]
    public void Anthropic_cache_write_known_earlier_does_not_disappear_after_a_smaller_final_counter()
    {
        var state = new AnthropicStreamState("capture", "fixture", () => "fixture");
        foreach (var line in ProviderUsageFixture.Read("anthropic-thinking-tool.sse").Split('\n'))
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var root = JsonNode.Parse(line[6..])!.AsObject();
            if (root["type"]?.GetValue<string>() == "message_delta") root["usage"]!["cache_creation_input_tokens"] = 0;
            _ = state.Apply(root.ToJsonString());
        }
        var raw = AnthropicChatClient.BuildResponse([state.Segment], "capture", "fixture").Usage!;
        Assert.Equal(4, raw.InputTokenCount); Assert.Equal(0, ModelPricing.CacheWriteTokens(raw));
        var billing = ChatUsageAccounting.Resolve(Model("Anthropic"), raw, 1, 128);
        Assert.Equal(719, billing.Input); Assert.Equal(715, billing.Written);
        Assert.Equal(UsageTokenSource.Mixed, billing.Source);
    }

    [Fact]
    public void Anthropic_incomplete_cache_read_does_not_remove_the_known_part_of_the_price()
    {
        var full = JsonNode.Parse(ProviderUsageFixture.Read("anthropic-web-search.json"))!;
        var partial = full.DeepClone(); partial["usage"]!["cache_read_input_tokens"] = -1;
        using var a = JsonDocument.Parse(full.ToJsonString()); using var b = JsonDocument.Parse(partial.ToJsonString());
        var raw = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(a.RootElement), AnthropicSegment.FromJson(b.RootElement)], "capture", "fixture").Usage!;
        Assert.Null(raw.InputTokenCount); Assert.Null(raw.CachedInputTokenCount);
        var pricing = Model("Anthropic").Pricing!; pricing.CachedInputPerMillion = 2m;
        var billing = ChatUsageAccounting.Resolve(Model("Anthropic") with { Pricing = pricing }, raw, 1, 128);
        Assert.Equal(26449, billing.Input); Assert.Equal(2861, billing.Cached);
        Assert.Equal(30754m / 1_000_000m, billing.Cost);
    }

    [Fact]
    public void Gemini_Total_derives_missing_IO_but_raw_stays_null()
    {
        var root = JsonNode.Parse(ProviderUsageFixture.Read("gemini-api/text.json"))!;
        root["usageMetadata"]!.AsObject().Remove("candidatesTokenCount");
        using var document = JsonDocument.Parse(root.ToJsonString());
        var response = GeminiParser.Parse(document.RootElement, "capture", "gemini-3.8-flash");
        Assert.Null(response.Usage!.OutputTokenCount);
        var billing = ChatUsageAccounting.Resolve(Model("GeminiApi"), response.Usage, 1, 128);
        Assert.Equal(14, billing.Input); Assert.Equal(273, billing.Output); Assert.Equal(UsageTokenSource.Provider, billing.Source);
    }

    [Fact]
    public void Optional_cache_tool_thought_counters_need_not_be_present_and_overflow_does_not_become_zero()
    {
        var root = JsonNode.Parse(ProviderUsageFixture.Read("anthropic-thinking-tool.json"))!;
        root["usage"]!.AsObject().Remove("cache_read_input_tokens"); root["usage"]!.AsObject().Remove("cache_creation_input_tokens");
        using var document = JsonDocument.Parse(root.ToJsonString());
        var response = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "capture", "claude-haiku-5-5");
        Assert.Equal(4, response.Usage!.InputTokenCount); Assert.Equal(300, response.Usage.OutputTokenCount);
        var gemini = JsonNode.Parse(ProviderUsageFixture.Read("gemini-api/text.json"))!;
        gemini["usageMetadata"]!.AsObject().Remove("thoughtsTokenCount"); gemini["usageMetadata"]!.AsObject().Remove("totalTokenCount");
        using var g = JsonDocument.Parse(gemini.ToJsonString());
        var raw = GeminiParser.Parse(g.RootElement, "capture", "gemini-3.8-flash").Usage!;
        Assert.Equal(14, raw.InputTokenCount); Assert.Equal(5, raw.OutputTokenCount);
        root["usage"]!["input_tokens"] = long.MaxValue; root["usage"]!["cache_creation_input_tokens"] = 1;
        using var overflow = JsonDocument.Parse(root.ToJsonString());
        raw = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(overflow.RootElement)], "capture", "claude-haiku-5-5").Usage!;
        Assert.Null(raw.InputTokenCount); Assert.Null(raw.TotalTokenCount);
        Assert.Equal(long.MaxValue, ChatUsageAccounting.Resolve(Model("Anthropic"), raw, 1, 128).Input);
    }

    [Fact]
    public async Task Gemini_transcription_keeps_the_legacy_usage_profile_without_changing_speech_settlement()
    {
        var root = JsonNode.Parse(ProviderUsageFixture.Read("gemini-api/text.json"))!;
        root["usageMetadata"]!.AsObject().Remove("promptTokenCount");
        using var document = JsonDocument.Parse(root.ToJsonString());
        Assert.Null(GeminiParser.Parse(document.RootElement, "capture", "fixture").Usage!.InputTokenCount);
        Assert.Equal(0, GeminiParser.Parse(document.RootElement, "capture", "fixture", preserveUsagePresence: false).Usage!.InputTokenCount);
        await using var server = new FaultyProvider(FaultyReply.Body(root.ToJsonString()));
        using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
        var provider = new GoogleProvider(services.GetRequiredService<IHttpClientFactory>());
        using var stt = provider.CreateSpeechToTextClient(new ProviderContext("capture", new ProviderOptions
            { Type = "GeminiApi", Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture" }, services));
        await using var audio = typeof(IZiarno).Assembly.GetManifestResourceStream("ziarno-check-dzien-dobry.wav");
        Assert.NotNull(audio);
        var response = await stt.GetTextAsync(audio, new() { ModelId = "gemini-3.8-flash" }, TestContext.Current.CancellationToken);
        Assert.Equal(0, response.Usage!.InputTokenCount); Assert.Equal(273, response.Usage.OutputTokenCount);
        Assert.Single(server.Requests);
    }

    [Fact]
    public void Gemini_legacy_stream_profile_is_separate_from_nullable_chat()
    {
        var chat = new GeminiStreamState("capture", "fixture");
        var legacy = new GeminiStreamState("capture", "fixture", preserveUsagePresence: false);
        foreach (var line in ProviderUsageFixture.Read("gemini-text-after-tools.sse").Split('\n'))
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            var root = JsonNode.Parse(line[6..])!.AsObject();
            root["usageMetadata"]?.AsObject().Remove("promptTokenCount");
            _ = chat.Apply(root.ToJsonString()); _ = legacy.Apply(root.ToJsonString());
        }
        Assert.Null(Assert.Single(chat.Complete().Contents.OfType<UsageContent>()).Details.InputTokenCount);
        Assert.Equal(0, Assert.Single(legacy.Complete().Contents.OfType<UsageContent>()).Details.InputTokenCount);
    }

    private static void Zero(JsonNode? usage)
    {
        foreach (var key in usage!.AsObject().Select(x => x.Key).ToArray())
            if (usage[key] is JsonValue value && value.TryGetValue<long>(out _)) usage[key] = 0;
    }

    private static ModelRoute Model(string provider) => new("model", "capture", provider, "fixture", null, null, 128, null, null, false,
        new() { Currency = "USD", InputPerMillion = 1m, CachedInputPerMillion = 1m, CacheWriteInputPerMillion = 1m, OutputPerMillion = 1m });
}

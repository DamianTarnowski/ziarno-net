using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Providers;
using Ziarno.Testing;

#pragma warning disable ZIARNO006

namespace Ziarno.Tests;

/// <summary>
/// Claude models later than 5.5: a result that does not match the schema (<c>schema_enforcement_failed</c>) and keywords outside JSON
/// Schema in strict mode. The responses are recordings from the API (December 2026).
/// </summary>
public sealed class AnthropicSchemaEnforcementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static ServiceProvider Host(FaultyProvider provider, string model = "claude-sonnet-5-6")
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 3;
            o.Retry.BaseDelayMs = 1;
            o.Failover.BreakAfterFailures = 1;
            o.Providers["local"] = new() { Type = AnthropicProvider.Type, Endpoint = provider.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["m"] = new() { Provider = "local", Model = model, Pricing = new ModelPricing { InputPerMillion = 2m, OutputPerMillion = 10m } };
            o.Tasks["extract"] = new() { Model = "m", MaxOutputTokens = 2048 };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Result_that_does_not_match_the_schema_is_retried_once_then_an_error_with_cost_and_no_open_breaker()
    {
        var failed = FaultyReply.Body(Fixture("anthropic-schema-enforcement-failed.json"));
        await using var provider = new FaultyProvider(failed, failed, failed, failed);
        await using var host = Host(provider);
        var ai = host.GetRequiredService<IZiarno>();
        using var usage = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ai.Chat("extract").GetResponseAsync("Give an example.", cancellationToken: Ct));

        Assert.Equal(LlmException.SchemaEnforcementFailedCode, error.ProviderCode);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Equal(2 * 201, usage.Records.Sum(r => r.InputTokens));
        Assert.True(usage.Records.Sum(r => r.Cost ?? 0) > 0);
        Assert.Null(ai.ModelStatuses().Single(s => s.Model == "m").SkippedUntil);
    }

    [Fact]
    public async Task Stream_ends_with_an_error_and_not_an_ordinary_Stop()
    {
        await using var provider = new FaultyProvider(FaultyReply.Body(Fixture("anthropic-schema-enforcement-failed.sse"), "text/event-stream"));
        await using var host = Host(provider);
        var updates = new List<ChatResponseUpdate>();

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var update in host.GetRequiredService<IZiarno>().Chat("extract").GetStreamingResponseAsync("Give an example.", cancellationToken: Ct))
            {
                updates.Add(update);
            }
        });

        Assert.Equal(LlmException.SchemaEnforcementFailedCode, error.ProviderCode);
        Assert.DoesNotContain(updates, u => u.FinishReason is not null);
    }

    [Fact]
    public async Task Unfinished_tool_call_does_not_leave_the_stream()
    {
        // A recording of the max_tokens limit with only the stop reason replaced: according to the documentation the open block looks the same
        // in both cases.
        var recorded = Fixture("anthropic-truncated-tool-use-strict.sse");
        Assert.Contains("\"stop_reason\":\"max_tokens\"", recorded, StringComparison.Ordinal);
        await using var provider = new FaultyProvider(FaultyReply.Body(
            recorded.Replace("\"stop_reason\":\"max_tokens\"", "\"stop_reason\":\"schema_enforcement_failed\"", StringComparison.Ordinal), "text/event-stream"));
        await using var host = Host(provider);
        var updates = new List<ChatResponseUpdate>();

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var update in host.GetRequiredService<IZiarno>().Chat("extract").GetStreamingResponseAsync("Save it.", cancellationToken: Ct))
            {
                updates.Add(update);
            }
        });

        Assert.Equal(LlmException.SchemaEnforcementFailedCode, error.ProviderCode);
        Assert.DoesNotContain(updates.SelectMany(u => u.Contents), c => c is FunctionCallContent);
    }

    [Theory]
    [InlineData("claude-sonnet-5-6", true)]
    [InlineData("claude-opus-5-6-20261221", true)]
    [InlineData("claude-opus-6", true)]
    [InlineData("claude-haiku-5-5", false)]
    [InlineData("claude-fable-5-2", false)]
    [InlineData("claude-opus-5", false)]
    [InlineData("claude-opus-4-8", false)]
    [InlineData("claude-3-7-sonnet-20250219", false)]
    [InlineData("my-model", false)]
    public void Later_than_5_5_by_version_number(string model, bool later) => Assert.Equal(later, AnthropicModels.IsLaterThan55(model));

    [Fact]
    public void Schema_without_foreign_keywords_keeps_fields_and_nullable()
    {
        var source = JsonNode.Parse("""
            {"type":"object","x-order":1,"additionalProperties":false,"required":["nullable","amount"],"properties":{
              "nullable":{"type":"string","description":"a field named like a keyword","example":"a"},
              "amount":{"type":"number","nullable":true,"x-ui":{"type":"slider"}},
              "state":{"type":["string","null"],"nullable":true,"enum":["x-a",null],"default":"x-a"},
              "list":{"type":"array","items":{"type":"string","x-order":2}}}}
            """)!;
        var before = source.ToJsonString();

        var clean = StrictSchema.WithStandardKeywordsOnly(source);

        Assert.True(JsonNode.DeepEquals(clean, JsonNode.Parse("""
            {"type":"object","additionalProperties":false,"required":["nullable","amount"],"properties":{
              "nullable":{"type":"string","description":"a field named like a keyword"},
              "amount":{"anyOf":[{"type":"number"},{"type":"null"}]},
              "state":{"type":["string","null"],"enum":["x-a",null],"default":"x-a"},
              "list":{"type":"array","items":{"type":"string"}}}}
            """)), clean.ToJsonString());
        Assert.Equal(before, source.ToJsonString());
    }

    [Fact]
    public void Dependencies_between_fields_stay()
    {
        var source = JsonNode.Parse("""{"type":"object","dependencies":{"taxId":["country"],"format":{"required":["country"],"x-a":1}},"$vocabulary":{"https://a":true}}""")!;
        Assert.Equal("""{"type":"object","dependencies":{"taxId":["country"],"format":{"required":["country"]}},"$vocabulary":{"https://a":true}}""",
            StrictSchema.WithStandardKeywordsOnly(source).ToJsonString());
    }

    [Theory]
    [InlineData("claude-sonnet-5-6", false)]
    [InlineData("claude-haiku-5-5", true)]
    public async Task Strict_tool_loses_foreign_keywords_only_on_later_models(string model, bool kept)
    {
        await using var provider = new FaultyProvider(FaultyReply.Body(Fixture("anthropic-fable-5-2.json")));
        await using var host = Host(provider, model);
        var tool = AIFunctionFactory.CreateDeclaration("stock", "Stock of an item.", JsonDocument.Parse(
            """{"type":"object","properties":{"code":{"type":"string","x-order":1}},"required":["code"]}""").RootElement);

        await host.GetRequiredService<IZiarno>().Chat("extract").GetResponseAsync("Stock of B-7?", new ChatOptions { Tools = [tool] }, Ct);

        var sent = JsonNode.Parse(provider.Requests[0].Body)!["tools"]![0]!;
        Assert.True(sent["strict"]!.GetValue<bool>());
        Assert.Equal(kept, sent["input_schema"]!["properties"]!["code"]!["x-order"] is not null);
    }
}

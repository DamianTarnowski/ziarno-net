using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Batch;
using Ziarno.Budgets;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>Public reproducer that also runs against an older SDK; only the usage of an authentic JSONL item is changed.</summary>
public sealed class BatchUsageBaselineTests
{
    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public async Task Missing_usage_of_a_successful_item_is_not_a_free_complete_result(string provider)
    {
        var rows = BatchUsageReplay.Rows(provider);
        BatchUsageReplay.Body(provider, Assert.Single(rows, row => row["custom_id"]!.GetValue<string>() == "stolica")).AsObject().Remove("usage");
        await using var server = new FaultyProvider(BatchUsageReplay.Script(provider, rows));
        var budget = new ChatUsageBudget();
        await using var host = BatchUsageReplay.Host(server, provider, budget);
        using var scope = UsageScope.Begin();
        var results = await host.GetRequiredService<IZiarno>().Batch("partia")
            .GetResultsAsync(BatchUsageReplay.Handle(provider), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(provider == "anthropic" ? 2 : 3, server.Requests.Count);
        Assert.All(server.Requests, request => Assert.Equal("GET", request.Method));
        var item = Assert.Single(results.Items, value => value.CustomId == "stolica");
        Assert.True(item.Succeeded);
        Assert.Null(item.Response!.Usage?.InputTokenCount);
        Assert.Null(item.Response.Usage?.OutputTokenCount);
        Assert.Null(item.Cost); // Older SDK: actual 0, although no counters were received.
        Assert.Null(results.Cost);
    }
}

/// <summary>The real Batch client and InMemoryLlmBudget over a physical loopback; no substitute model client.</summary>
internal static class BatchUsageReplay
{
    internal const string Tenant = "batch-owner";
    internal const string Actor = "batch-actor";

    internal static string Read(string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
        var expected = name switch
        {
            "batch-anthropic-results.jsonl" => "b80c220c58d690080216ad04ba113f5c1132330a5287384527a082bea6a0131f",
            "batch-openai-output.jsonl" => "04c9ee458409623e18cf402920da033c6b90e0b5611d66ae05b1907a2cbc3fce",
            "batch-openai-errors.jsonl" => "381885a8ba68fdddbc3216e3274257ec6034d28fcd682d0039b2b48448ec2b6c",
            "batch-anthropic-canceled-results.jsonl" => "4116ba977240480acf6013890d78c059b3a8f7341314ec4c84c035459ace31e2",
            _ => null,
        };
        if (expected is not null) Assert.Equal(expected, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return Encoding.UTF8.GetString(bytes);
    }

    internal static List<JsonObject> Rows(string provider) => Read(provider == "anthropic" ? "batch-anthropic-results.jsonl" : "batch-openai-output.jsonl")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => !string.IsNullOrWhiteSpace(line))
        .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();

    internal static JsonNode Body(string provider, JsonObject row) => provider == "anthropic" ? row["result"]!["message"]! : row["response"]!["body"]!;
    internal static JsonObject Usage(string provider, List<JsonObject> rows) =>
        Body(provider, Assert.Single(rows, row => row["custom_id"]!.GetValue<string>() == "stolica"))["usage"]!.AsObject();
    internal static string State(string provider) => Read(provider == "anthropic" ? "batch-anthropic-ended.json" : "batch-openai-completed.json");
    internal static string Jsonl(IEnumerable<JsonObject> rows) => string.Join('\n', rows.Select(row => row.ToJsonString()));

    internal static FaultyReply[] Script(string provider, List<JsonObject> rows, string? state = null, bool includeErrors = true)
    {
        var replies = new List<FaultyReply> { FaultyReply.Body(state ?? State(provider)), FaultyReply.Body(Jsonl(rows)) };
        if (provider == "openai") replies.Add(FaultyReply.Body(includeErrors ? Read("batch-openai-errors.jsonl") : ""));
        return [.. replies];
    }

    internal static string Handle(string provider)
    {
        var id = JsonNode.Parse(State(provider))!["id"]!.GetValue<string>();
        static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"zb1:partia:model:{id}:{Encode(Tenant)}:{Encode(Actor)}";
    }

    internal static ServiceProvider Host(FaultyProvider server, string provider, ILlmBudget? budget, bool priced = true, decimal multiplier = .5m,
        ModelPricing? pricingOverride = null, ILlmUsageSink? usageSink = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0;
            options.Providers["capture"] = new()
            {
                Type = provider == "anthropic" ? "Anthropic" : "OpenAI", ApiKey = "offline-batch-fixture", TimeoutSeconds = 5,
                Endpoint = provider == "anthropic" ? server.Url.TrimEnd('/') : server.Url + "v1",
            };
            options.Models["model"] = new()
            {
                Provider = "capture", Model = provider == "anthropic" ? "claude-haiku-5-5" : "gpt-6-luna", MaxOutputTokens = 200,
                Pricing = !priced ? null : pricingOverride ?? new() { InputPerMillion = 1m, CachedInputPerMillion = .1m, CacheWriteInputPerMillion = 1.25m,
                    OutputPerMillion = 5m, BatchMultiplier = multiplier, Currency = "USD" },
            };
            options.Tasks["partia"] = new() { Model = "model" };
        }).AddOpenAI().AddAnthropic();
        if (budget is not null) services.AddSingleton<ILlmBudget>(budget);
        if (usageSink is not null) services.AddSingleton<ILlmUsageSink>(usageSink);
        return services.BuildServiceProvider();
    }
}

internal sealed class BatchUsageCollector : ILlmUsageSink
{
    internal List<LlmUsageRecord> Records { get; } = [];
    public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
    {
        Records.Add(record);
        return ValueTask.CompletedTask;
    }
}

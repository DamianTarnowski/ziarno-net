using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>Baseline on the long-standing public API: the only change is removing usage from a real recording.</summary>
public sealed class ChatUsageBaselineTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Successful_response_without_usage_is_not_free(bool streaming, bool withBudget)
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming, root => root.Remove("usage")));
        var budget = withBudget ? new ChatUsageBudget() : null;
        await using var host = ChatUsageFixture.Host(server, budget);
        using var payer = LlmBudget.For(new("chat-usage", "actor"));
        using var scope = UsageScope.Begin();
        var response = await ChatUsageFixture.Call(host, streaming);
        var record = Assert.Single(scope.Records);
        output.WriteLine($"stream={streaming}, budget={withBudget}: raw={response.Usage?.InputTokenCount}/{response.Usage?.OutputTokenCount}, " +
            $"record={record.InputTokens}/{record.OutputTokens}, cost={record.Cost}, settled={budget?.Settled.SingleOrDefault()}, public={response.GetCost()}");
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.Null(response.Usage?.InputTokenCount);
        Assert.Null(response.Usage?.OutputTokenCount);
        Assert.True(record.InputTokens > 0);
        Assert.Equal(128, record.OutputTokens);
        Assert.True(record.Cost > 0m);
        Assert.Equal(record.Cost, response.GetCost());
        if (budget is not null)
        {
            Assert.Equal(record.Cost, Assert.Single(budget.Settled));
            Assert.Equal(record.Cost, budget.Inner.Spent("chat-usage").Today);
            Assert.Single(budget.Requests);
        }
        Assert.Single(server.Requests);
    }
}

internal static class ChatUsageFixture
{
    internal const string Prompt = "Wymień trzy miasta w Polsce.";
    internal static ModelPricing Pricing() => new()
    {
        Currency = "USD", InputPerMillion = 1m, CachedInputPerMillion = .1m, CacheWriteInputPerMillion = 1.25m, OutputPerMillion = 5m,
    };

    internal static FaultyReply Reply(bool streaming, Action<JsonObject>? change = null)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", streaming ? "responses-text-stream.sse" : "responses-cache-write.json");
        var content = File.ReadAllText(path);
        if (change is null) return FaultyReply.FromFile(path);
        JsonObject Mutate(JsonObject root)
        {
            var original = (JsonObject)root.DeepClone();
            change(root);
            original.Remove("usage");
            var changed = (JsonObject)root.DeepClone();
            changed.Remove("usage");
            Assert.True(JsonNode.DeepEquals(original, changed), "The mutation may change only the usage of the recording.");
            return root;
        }
        if (!streaming) return FaultyReply.Body(Mutate(JsonNode.Parse(content)!.AsObject()).ToJsonString());
        var changedCompleted = 0;
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("data: ", StringComparison.Ordinal)) continue;
            var item = JsonNode.Parse(lines[i][6..])!.AsObject();
            if (item["type"]?.GetValue<string>() != "response.completed") continue;
            Mutate(item["response"]!.AsObject());
            lines[i] = "data: " + item.ToJsonString();
            changedCompleted++;
        }
        Assert.Equal(1, changedCompleted);
        return FaultyReply.Stream(string.Join('\n', lines));
    }

    internal static ServiceProvider Host(FaultyProvider server, ILlmBudget? budget = null, string providerType = "OpenAI",
        Action<ZiarnoOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0;
            options.Tools.EmptyTurnNudge = null;
            options.Providers["capture"] = new() { Type = providerType, Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture" };
            options.Models["model"] = new() { Provider = "capture", Model = "gpt-6-luna", MaxOutputTokens = 128, Pricing = Pricing() };
            options.Tasks["default"] = new() { Model = "model" };
            configure?.Invoke(options);
        }).AddOpenAI();
        if (budget is not null) services.AddSingleton<ILlmBudget>(budget);
        return services.BuildServiceProvider();
    }

    internal static async Task<ChatResponse> Call(ServiceProvider host, bool streaming, ChatOptions? options = null)
    {
        var client = host.GetRequiredService<IZiarno>().Chat();
        if (!streaming) return await client.GetResponseAsync(Prompt, options, TestContext.Current.CancellationToken);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(Prompt, options, TestContext.Current.CancellationToken)) updates.Add(update);
        return updates.ToChatResponse();
    }
}

/// <summary>Observes the real InMemoryLlmBudget; it is not a model client.</summary>
internal sealed class ChatUsageBudget : ILlmBudget
{
    internal InMemoryLlmBudget Inner { get; } = new(new(TenantDaily: 10m));
    internal List<BudgetRequest> Requests { get; } = [];
    internal List<decimal> Settled { get; } = [];
    public async ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
    {
        var result = await Inner.ReserveAsync(request, cancellationToken);
        lock (Requests) Requests.Add(request);
        return result;
    }
    public async ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
    {
        await Inner.SettleAsync(reservation, actualCost, cancellationToken);
        lock (Settled) Settled.Add(actualCost);
    }
}

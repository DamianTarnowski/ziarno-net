using System.Text.Json.Nodes;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>The old public API: a real response without usage is not a confirmed free chat call.</summary>
public sealed class ProviderUsageBaselineTests
{
    [Theory]
    [InlineData("Anthropic", false)]
    [InlineData("Anthropic", true)]
    [InlineData("GeminiApi", false)]
    [InlineData("GeminiApi", true)]
    public async Task Successful_response_without_usage_keeps_null_and_settles_the_estimate(string provider, bool streaming)
    {
        await using var server = new FaultyProvider(ProviderUsageFixture.Reply(provider, streaming, usage => usage?.Parent?.AsObject().Remove(
            provider == "Anthropic" ? "usage" : "usageMetadata")));
        var budget = new ChatUsageBudget();
        await using var host = ProviderUsageFixture.Host(server, provider, budget);
        using var payer = LlmBudget.For(new("provider-usage", "actor"));
        using var scope = UsageScope.Begin();
        var response = await ProviderUsageFixture.Call(host, streaming);
        Assert.Null(response.Usage?.InputTokenCount);
        Assert.Null(response.Usage?.OutputTokenCount);
        var record = Assert.Single(scope.Records);
        Assert.True(record.InputTokens > 0);
        Assert.Equal(128, record.OutputTokens);
        Assert.True(record.Cost > 0);
        Assert.Equal(record.Cost, response.GetCost());
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(record.Cost, budget.Inner.Spent("provider-usage").Today);
        Assert.Single(server.Requests);
    }
}

internal static class ProviderUsageFixture
{
    internal static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    internal static FaultyReply Reply(string provider, bool stream, Action<JsonNode?>? mutate = null)
    {
        var file = provider == "Anthropic" ? stream ? "anthropic-thinking-tool.sse" : "anthropic-web-search.json"
            : stream ? "gemini-text-after-tools.sse" : "gemini-api/text.json";
        var body = Read(file);
        if (mutate is null) return FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", file));
        var key = provider == "Anthropic" ? "usage" : "usageMetadata";
        void Change(JsonObject root)
        {
            var original = root.DeepClone().AsObject();
            mutate(root[key]);
            original.Remove(key);
            var rest = root.DeepClone().AsObject(); rest.Remove(key);
            Assert.True(JsonNode.DeepEquals(original, rest), "Only the usage of the recording is changed, not the model content.");
        }
        if (!stream)
        {
            var root = JsonNode.Parse(body)!.AsObject(); Change(root); return FaultyReply.Body(root.ToJsonString());
        }
        var lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("data: ", StringComparison.Ordinal) || !lines[i][6..].TrimStart().StartsWith('{')) continue;
            var root = JsonNode.Parse(lines[i][6..])!.AsObject();
            if (provider == "Anthropic" && root["type"]?.GetValue<string>() == "message_start") Change(root["message"]!.AsObject());
            else if (root.ContainsKey(key)) Change(root);
            lines[i] = "data: " + root.ToJsonString();
        }
        return FaultyReply.Stream(string.Join('\n', lines));
    }

    internal static ServiceProvider Host(FaultyProvider server, string provider, ILlmBudget? budget = null)
    {
        var services = new ServiceCollection();
        var builder = services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0; options.Tools.EmptyTurnNudge = null;
            options.Providers["capture"] = new() { Type = provider, Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture" };
            options.Models["model"] = new() { Provider = "capture", Model = provider == "Anthropic" ? "claude-haiku-5-5" : "gemini-3.8-flash",
                MaxOutputTokens = 128, Pricing = new() { Currency = "USD", InputPerMillion = 1m, CachedInputPerMillion = 1m,
                    CacheWriteInputPerMillion = 1m, OutputPerMillion = 1m } };
            options.Tasks["default"] = new() { Model = "model" };
        });
        if (provider == "Anthropic") builder.AddAnthropic(); else builder.AddGoogle();
        if (budget is not null) services.AddSingleton<ILlmBudget>(budget);
        return services.BuildServiceProvider();
    }

    internal static async Task<ChatResponse> Call(ServiceProvider host, bool stream)
    {
        var client = host.GetRequiredService<IZiarno>().Chat();
        // The recording contains otworz_skrzynke. A declaration WITHOUT a callback passes the call to the caller, with no further MEAI round.
        // This is configuration of the test tool, not a model response; the recorded output is not changed.
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":true}""");
        var options = new ChatOptions
        {
            ToolMode = ChatToolMode.None,
            Tools = [AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Deklaracja protokołu bez wykonania.", schema.RootElement.Clone())],
        };
        if (!stream) return await client.GetResponseAsync("Krótka próba protokołu.", options, TestContext.Current.CancellationToken);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync("Krótka próba protokołu.", options, TestContext.Current.CancellationToken)) updates.Add(update);
        return updates.ToChatResponse();
    }
}

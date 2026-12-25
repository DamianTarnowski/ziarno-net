using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>Ollama errors carry what the server reported: usage of a rejected response, <c>Retry-After</c>, the size of the vectors.</summary>
public sealed class OllamaErrorAndUsageTests
{
    [Theory]
    [InlineData("content", false)]
    [InlineData("thinking", false)]
    [InlineData("content", true)]
    [InlineData("thinking", true)]
    public async Task Text_or_thinking_does_not_hide_an_unusable_call_list(string field, bool emptyList)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var body = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(path, "ollama-tool-call.json"), TestContext.Current.CancellationToken))!;
        var text = string.Concat(File.ReadLines(Path.Combine(path, "ollama-stream.ndjson"))
            .Where(line => line.Length > 0).Select(line => (string?)JsonNode.Parse(line)!["message"]?["content"]));
        Assert.False(string.IsNullOrWhiteSpace(text));
        body["message"]![field] = text;
        body["message"]!["tool_calls"] = emptyList ? new JsonArray() : new JsonArray(new JsonObject());
        await using var server = new FaultyProvider(FaultyReply.Body(body.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = Host(server.Url, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        if (emptyList)
        {
            var reply = await ChatUsageFixture.Call(host, streaming: false);
            Assert.Equal(ChatFinishReason.Stop, reply.FinishReason);
        }
        else
        {
            var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: false));
            Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        }
        var record = Assert.Single(scope.Records, r => r.Operation == (emptyList ? "chat" : "abandoned"));
        Assert.Single(scope.Records, r => r.Cost is > 0m);
        Assert.Equal((215L, 18L), (record.InputTokens, record.OutputTokens));
        Assert.Equal(emptyList, record.Success);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Theory]
    [InlineData("error")]
    [InlineData("incomplete")]
    [InlineData("message")]
    [InlineData("tool")]
    public async Task Rejected_ollama_messages_keep_the_reported_usage(string field)
    {
        var fixture = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ollama-tool-call.json"),
            TestContext.Current.CancellationToken);
        var root = JsonNode.Parse(fixture)!;
        switch (field)
        {
            case "error": root["error"] = "server busy"; break;
            case "incomplete": root["done"] = false; break;
            case "message": root["message"] = null; break;
            case "tool": root["message"]!["tool_calls"]![0] = null; break;
        }
        await using var server = new FaultyProvider(FaultyReply.Body(root.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = Host(server.Url, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: false));

        if (field == "incomplete") Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        if (field is "message" or "tool") Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal((215L, 18L, UsageTokenSource.Provider), (record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(215, 0, 18), record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    private static ServiceProvider Host(string url, ILlmBudget? budget = null, int? dimensions = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0;
            options.Tools.EmptyTurnNudge = null;
            options.Providers["local"] = new() { Type = "Ollama", Endpoint = url };
            options.Models["model"] = new() { Provider = "local", Model = "gemma4:26b", MaxOutputTokens = 128, Pricing = ChatUsageFixture.Pricing() };
            options.Tasks["default"] = new() { Model = "model" };
            options.Embeddings["default"] = new() { Provider = "local", Model = "bge-m3", Dimensions = dimensions, BatchSize = 1 };
        }).AddOllama();
        if (budget is not null)
        {
            services.AddSingleton(budget);
        }

        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false, 12)]
    [InlineData(true, 24)]
    public async Task Truncated_tool_call_settles_the_usage_reported_by_the_server(bool streaming, int output)
    {
        var fixture = await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", streaming ? "ollama-truncated-tool-call.ndjson" : "ollama-truncated-tool-call.json"),
            TestContext.Current.CancellationToken);
        await using var server = new FaultyProvider(streaming ? FaultyReply.Stream(fixture, "application/x-ndjson") : FaultyReply.Body(fixture));
        var budget = new ChatUsageBudget();
        await using var host = Host(server.Url, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming));

        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
        var billed = Assert.Single(scope.Records, record => record.Operation == "abandoned");
        Assert.Equal((124L, (long)output), (billed.InputTokens, billed.OutputTokens));
        Assert.Equal(UsageTokenSource.Provider, billed.TokenSource);
        Assert.Equal(LlmErrorKind.OutputTruncated, billed.Error);
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(124, 0, output), Assert.Single(budget.Settled));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Rate_limit_keeps_the_retry_time_from_the_header(bool embeddings)
    {
        await using var server = new FaultyProvider(FaultyReply.RateLimited(TimeSpan.FromSeconds(7), """{"error":"server busy"}"""));
        await using var host = Host(server.Url);
        var ai = host.GetRequiredService<IZiarno>();

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            if (embeddings)
            {
                await ai.Embeddings().GenerateAsync(["text"], cancellationToken: TestContext.Current.CancellationToken);
            }
            else
            {
                await ai.Chat().GetResponseAsync("text", cancellationToken: TestContext.Current.CancellationToken);
            }
        });

        Assert.Equal((LlmErrorKind.RateLimited, TimeSpan.FromSeconds(7)), (error.Kind, error.RetryAfter));
    }

    [Theory]
    [InlineData(3, 2, 2)]      // a different size than requested
    [InlineData(null, 2, 3)]   // the size changes between batches
    [InlineData(null, 0, 0)]
    public async Task Vector_of_a_wrong_size_is_a_provider_error(int? requested, int first, int second)
    {
        static FaultyReply Vectors(int size) => FaultyReply.Body(new JsonObject
        {
            ["model"] = "bge-m3",
            ["embeddings"] = new JsonArray(new JsonArray([.. Enumerable.Repeat(0.5, size).Select(v => (JsonNode)v)])),
            ["prompt_eval_count"] = 2,
        }.ToJsonString());
        await using var server = new FaultyProvider(Vectors(first), Vectors(second));
        await using var host = Host(server.Url, dimensions: requested);

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Embeddings()
            .GenerateAsync(["one", "two"], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
    }
}

using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// A Gemini response that Ziarno rejects (the output limit cut off a tool call, no candidate) is still billed by the provider, so its usage
/// must reach the budget and the usage record.
/// </summary>
public sealed class GeminiTruncatedToolCallCostTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Truncated_tool_call_settles_the_usage_reported_by_the_provider(bool streaming)
    {
        // A recording of a real response; only the finish reason is changed.
        var recorded = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-function-call.json"), TestContext.Current.CancellationToken);
        var cut = recorded.Replace("\"STOP\"", "\"MAX_TOKENS\"", StringComparison.Ordinal);
        Assert.NotEqual(recorded, cut);
        var json = JsonNode.Parse(cut)!.ToJsonString();
        await using var server = new FaultyProvider(streaming ? FaultyReply.Stream("data: " + json + "\n\n") : FaultyReply.Body(json));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming));

        Assert.Equal(LlmErrorKind.OutputTruncated, error.Kind);
        var expected = ChatUsageFixture.Pricing().Calculate(203, 0, 22 + 549);   // usage from the recording: response and thoughts
        var billed = Assert.Single(scope.Records, record => record.Operation == "abandoned");
        Assert.Equal((203L, 571L), (billed.InputTokens, billed.OutputTokens));
        Assert.Equal(UsageTokenSource.Provider, billed.TokenSource);
        Assert.Equal(LlmErrorKind.OutputTruncated, billed.Error);
        Assert.Equal(expected, Assert.Single(budget.Settled));
    }

    [Fact]
    public async Task Response_without_a_candidate_is_an_error_that_settles_the_reported_usage()
    {
        // The recording with its candidate removed: neither an answer nor a refusal, so it must not look like an empty successful response.
        var root = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-function-call.json"), TestContext.Current.CancellationToken))!;
        root["candidates"] = new JsonArray();
        await using var server = new FaultyProvider(FaultyReply.Body(root.ToJsonString()));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: false));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        var billed = Assert.Single(scope.Records, record => record.Operation == "abandoned");
        Assert.Equal((203L, 571L, UsageTokenSource.Provider), (billed.InputTokens, billed.OutputTokens, billed.TokenSource));
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(203, 0, 22 + 549), Assert.Single(budget.Settled));
    }

    /// <summary>A retry adds a second billed response: both attempts are recorded with the usage the provider reported.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Attempt_rejected_before_a_truncated_retry_is_settled_together_with_it(bool streaming)
    {
        // The same recording twice with changed finish reasons; the first one also has no content, because a stream that has emitted something is
        // not retried.
        var recorded = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-function-call.json"), TestContext.Current.CancellationToken);
        FaultyReply Ending(string reason)
        {
            var response = JsonNode.Parse(recorded.Replace("\"STOP\"", $"\"{reason}\"", StringComparison.Ordinal))!;
            if (reason == "MALFORMED_FUNCTION_CALL")
            {
                response["candidates"]![0]!.AsObject().Remove("content");
            }

            var json = response.ToJsonString();
            return streaming ? FaultyReply.Stream("data: " + json + "\n\n") : FaultyReply.Body(json);
        }

        await using var server = new FaultyProvider(Ending("MALFORMED_FUNCTION_CALL"), Ending("MAX_TOKENS"));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, retries: 1);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming));

        Assert.Equal((LlmErrorKind.OutputTruncated, 2), (error.Kind, server.Requests.Count));
        var billed = Assert.Single(scope.Records, record => record.Operation == "abandoned");
        Assert.Equal((2 * 203L, 2 * 571L), (billed.InputTokens, billed.OutputTokens));
        Assert.Equal(UsageTokenSource.Provider, billed.TokenSource);
        Assert.Equal(2 * ChatUsageFixture.Pricing().Calculate(203, 0, 571), Assert.Single(budget.Settled));
    }

    private static ServiceProvider Host(FaultyProvider server, ILlmBudget budget, int retries = 0)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = retries;
            options.Retry.BaseDelayMs = 1;
            options.Tools.EmptyTurnNudge = null;
            options.Providers["gemini"] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "offline-fixture", Endpoint = server.Url + "v1beta" };
            options.Models["model"] = new() { Provider = "gemini", Model = "gemini-3.8-flash", MaxOutputTokens = 128, Pricing = ChatUsageFixture.Pricing() };
            options.Tasks["default"] = new() { Model = "model" };
        }).AddGoogle();
        services.AddSingleton<ILlmBudget>(budget);
        return services.BuildServiceProvider();
    }
}

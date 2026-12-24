using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Pipeline;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// An attempt that the provider answered, charged for and marked as failed is replaced by a retry; its reported usage is recorded and settled
/// once, together with whatever ends the call. The answers are Responses API recordings; only their status and usage are changed.
/// </summary>
public sealed class RetriedAttemptCostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static JsonObject Usage(long input, long output) => new() { ["input_tokens"] = input, ["output_tokens"] = output, ["total_tokens"] = input + output };

    private static JsonNode Failed(JsonNode response, JsonObject? usage)
    {
        response["status"] = "failed";
        response["usage"] = usage;
        return response;
    }

    /// <summary>A response with <c>status: failed</c> and without an error description: a transient error of a call that was charged for.</summary>
    internal static FaultyReply FailedReply(bool streaming, JsonObject? usage)
    {
        var content = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", streaming ? "responses-text-stream.sse" : "responses-cache-write.json"));
        if (!streaming)
        {
            return FaultyReply.Body(Failed(JsonNode.Parse(content)!, usage).ToJsonString());
        }

        var events = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var last = JsonNode.Parse(events.Single(e => e.StartsWith("event: response.completed", StringComparison.Ordinal)).Split("data: ")[1])!;
        last["type"] = "response.failed";
        Failed(last["response"]!, usage);
        return FaultyReply.Stream($"{events[0]}\n\nevent: response.failed\ndata: {last.ToJsonString()}\n\n");
    }

    private static FaultyReply Completed(bool streaming, long input, long output) =>
        ChatUsageFixture.Reply(streaming, response => response["usage"] = Usage(input, output));

    private static ServiceProvider Host(FaultyProvider server, ILlmBudget budget, int retries = 1, Action<ZiarnoOptions>? configure = null) =>
        ChatUsageFixture.Host(server, budget, configure: options =>
        {
            options.Retry.MaxRetries = retries;
            options.Retry.BaseDelayMs = options.Retry.MaxDelayMs = 1;
            configure?.Invoke(options);
        });

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_successful_retry_settles_the_failed_attempt_too(bool streaming)
    {
        await using var server = new FaultyProvider(FailedReply(streaming, Usage(100, 10)), Completed(streaming, 20, 2));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var response = await ChatUsageFixture.Call(host, streaming);

        Assert.Equal(2, server.Requests.Count);
        var record = Assert.Single(scope.Records);
        Assert.Equal(("chat", 120L, 12L, UsageTokenSource.Provider), (record.Operation, record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(120, 0, 12), record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
        Assert.Equal(20, response.Usage?.InputTokenCount);   // the response reports only its own usage
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Exhausted_retries_settle_every_reported_attempt_once(bool streaming)
    {
        await using var server = new FaultyProvider(
            FailedReply(streaming, Usage(100, 10)), FailedReply(streaming, Usage(50, 5)), FaultyReply.ServerError(503));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, retries: 2);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming));

        Assert.Equal(3, server.Requests.Count);
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal((150L, 15L, UsageTokenSource.Provider), (record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Cancellation_in_the_pause_before_a_retry_settles_the_failed_attempt(bool streaming)
    {
        await using var server = new FaultyProvider(FailedReply(streaming, Usage(100, 10)));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, configure: options => options.Retry.BaseDelayMs = options.Retry.MaxDelayMs = 60_000);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var client = host.GetRequiredService<IZiarno>().Chat();
        var call = streaming
            ? client.GetStreamingResponseAsync(ChatUsageFixture.Prompt, cancellationToken: cancel.Token).ToChatResponseAsync(cancel.Token)
            : client.GetResponseAsync(ChatUsageFixture.Prompt, cancellationToken: cancel.Token);
        await server.WaitForRequestsAsync(1, cancellationToken: Ct);
        await Task.Delay(300, Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal((100L, 10L, UsageTokenSource.Provider), (record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Failover_charges_the_retried_attempts_to_the_model_that_failed(bool streaming)
    {
        await using var server = new FaultyProvider(
            FailedReply(streaming, Usage(100, 10)), FailedReply(streaming, Usage(50, 5)), Completed(streaming, 20, 2));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, configure: options =>
        {
            options.Models["spare"] = new() { Provider = "capture", Model = "gpt-6-luna", MaxOutputTokens = 128, Pricing = ChatUsageFixture.Pricing() };
            options.Tasks["default"].Fallback = ["spare"];
        });
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await ChatUsageFixture.Call(host, streaming);

        var failed = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal(("model", 150L, 15L), (failed.Model, failed.InputTokens, failed.OutputTokens));
        var answered = Assert.Single(scope.Records, r => r.Operation == "chat");
        Assert.Equal(("spare", 20L, 2L), (answered.Model, answered.InputTokens, answered.OutputTokens));
        Assert.Equal([failed.Cost!.Value, answered.Cost!.Value], budget.Settled);
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    public async Task A_failed_attempt_without_reported_usage_adds_nothing(bool streaming, bool emptyUsage)
    {
        await using var server = new FaultyProvider(FailedReply(streaming, emptyUsage ? [] : null), Completed(streaming, 20, 2));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await ChatUsageFixture.Call(host, streaming);

        var record = Assert.Single(scope.Records);
        Assert.Equal((20L, 2L, UsageTokenSource.Provider), (record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>A provider outside the library reports its failed attempt through the public progress and is counted like the built-in ones.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_custom_provider_can_report_a_failed_attempt(bool streaming)
    {
        var budget = new ChatUsageBudget();
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 1;
            options.Retry.BaseDelayMs = 1;
            options.Tools.EmptyTurnNudge = null;
            options.Providers["own"] = new() { Type = "Own" };
            options.Models["model"] = new() { Provider = "own", Model = "m", Pricing = ChatUsageFixture.Pricing() };
            options.Tasks["default"] = new() { Model = "model" };
        });
        services.AddSingleton<IZiarnoProvider, OwnProvider>();
        services.AddSingleton<ILlmBudget>(budget);
        await using var host = services.BuildServiceProvider();
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await ChatUsageFixture.Call(host, streaming);

        var record = Assert.Single(scope.Records);
        Assert.Equal((120L, 12L), (record.InputTokens, record.OutputTokens));
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(120, 0, 12), record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>Plumbing: the first request fails after its usage has been reported, the second one succeeds.</summary>
    private sealed class OwnProvider : IZiarnoProvider, IChatClient
    {
        private int _calls;

        public IReadOnlyCollection<string> Types => ["Own"];

        public IChatClient CreateChatClient(ProviderContext context) => this;

        public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ProviderContext context, EmbeddingRoute route) => throw new NotSupportedException();

        private ChatResponse Answer()
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                ProviderUsageProgress.BeginInvocation("own", "m")?.BeginHttp()
                    .Update(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 10 }, null, completed: true);
                throw new LlmException(LlmErrorKind.ServerError, "failed", "own", "m");
            }

            return new(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                FinishReason = ChatFinishReason.Stop, Usage = new() { InputTokenCount = 20, OutputTokenCount = 2 },
            };
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Answer());

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in Answer().ToChatResponseUpdates())
            {
                await Task.Yield();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

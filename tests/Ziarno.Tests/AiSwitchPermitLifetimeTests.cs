using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Activities;
using Ziarno.Audit;
using Ziarno.Budgets;
using Ziarno.Testing;

#pragma warning disable ZIARNO008, ZIARNO026 // The switch and the audit journal are experimental.

namespace Ziarno.Tests;

/// <summary>
/// Admissions of the AI switch around a call that does not end normally: the ones of requests that surely ended are closed, the one of a
/// request whose result is unknown stays open for reconciliation. The confirmed usage goes before an estimate also with the switch on.
/// </summary>
public sealed class AiSwitchPermitLifetimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Gate : IAiSwitchGate
    {
        private int _entered;
        private int _released;

        public (int Entered, int Released) Counts => (Volatile.Read(ref _entered), Volatile.Read(ref _released));

        public ValueTask<IAsyncDisposable?> TryEnterAsync(AiSwitchScope target, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _entered);
            return ValueTask.FromResult<IAsyncDisposable?>(new Permit(this));
        }

        private sealed class Permit(Gate gate) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref gate._released);
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>The verified identity and operation that the switch requires, around <paramref name="call"/>.</summary>
    private static async Task AdmittedAsync(Func<Task> call)
    {
        using var payer = new ZiarnoContext("company", "user").Use();
        using var actor = new AiAuditContext("company", "user") { Role = "buyer", Team = "purchasing" }.Use();
        using var operation = AiOperationScope.Begin("analysis");
        using var scope = new AiSwitchScope("company", "offers", "analysis", Role: "buyer", Team: "purchasing", Category: "file").Use();
        await call();
    }

    private static ServiceProvider Host(FaultyProvider server, Gate gate, ILlmBudget budget, int retries = 0, string type = "OpenAI", int batchSize = 3)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = retries;
            options.Retry.BaseDelayMs = 1;
            options.Tools.EmptyTurnNudge = null;
            options.Providers["p"] = new()
            {
                Type = type, ApiKey = "offline-fixture", Endpoint = type switch
                {
                    "Ollama" => server.Url.TrimEnd('/'),
                    "GeminiApi" => server.Url + "v1beta",
                    _ => server.Url + "v1",
                },
            };
            options.Models["model"] = new() { Provider = "p", Model = "gpt-6-luna", Pricing = ChatUsageFixture.Pricing() };
            options.Tasks["default"] = new() { Model = "model" };
            options.Embeddings["default"] = new() { Provider = "p", Model = "text-embedding-3-large", Dimensions = 1024, BatchSize = batchSize,
                Pricing = new() { Currency = "USD", InputPerMillion = 1m } };
        }).AddOpenAI().AddAnthropic().AddGoogle().AddOllama();
        services.AddSingleton<IAiSwitchGate>(gate);
        services.AddSingleton(budget);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("rejected", 2)]
    [InlineData("invalid", 2)]
    [InlineData("cancelled", 1)]
    [InlineData("cut", 1)]
    public async Task A_failed_embedding_call_settles_the_confirmed_usage_and_closes_the_finished_requests(string second, int released)
    {
        var recorded = EmbeddingUsageFixture.Response();   // Azure recording for 3 texts
        var perBatch = recorded["usage"]!["prompt_tokens"]!.GetValue<long>();
        var body = recorded.ToJsonString();
        await using var server = new FaultyProvider(FaultyReply.Body(body), second switch
        {
            "rejected" => FaultyReply.BadRequest(),
            "invalid" => FaultyReply.Body("{}"),
            "cut" => FaultyReply.SilentAfterHeaders("application/json"),
            _ => FaultyReply.Silent(),
        });
        var gate = new Gate();
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, gate, budget);
        using var usage = UsageScope.Begin();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await AdmittedAsync(async () =>
        {
            var call = host.GetRequiredService<IZiarno>().Embeddings().GenerateAsync(["1", "2", "3", new string('x', 4000)], cancellationToken: cancel.Token);
            if (second is "cancelled" or "cut")
            {
                await server.WaitForRequestsAsync(2, cancellationToken: Ct);
                await Task.Delay(300, Ct);
                await cancel.CancelAsync();
            }

            await Assert.ThrowsAnyAsync<Exception>(() => call);
        });

        Assert.Equal((2, released), gate.Counts);
        var record = Assert.Single(usage.Records);
        Assert.Equal(("abandoned", perBatch, UsageTokenSource.Provider), (record.Operation, record.InputTokens, record.TokenSource));
        Assert.Equal(perBatch / 1_000_000m, budget.SettledCost);
    }

    /// <summary>The update with the finish reason ends the request, even if the consumer reads no further; before it the result is unknown.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_consumer_that_stops_at_the_end_of_a_stream_closes_the_admission(bool atTheEnd)
    {
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming: true));
        var gate = new Gate();
        await using var host = Host(server, gate, new ChatUsageBudget());

        await AdmittedAsync(async () =>
        {
            await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync(ChatUsageFixture.Prompt, cancellationToken: Ct))
            {
                if (atTheEnd ? update.FinishReason is not null : update.Text.Length > 0)
                {
                    break;
                }
            }
        });

        Assert.Equal((1, atTheEnd ? 1 : 0), gate.Counts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_answer_rejected_after_it_was_received_closes_the_admission(bool streaming)
    {
        var reply = streaming
            ? FaultyReply.Stream(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-text-stream.sse"))
                .Replace("event: response.completed", "event: response.failed", StringComparison.Ordinal)
                .Replace("\"type\":\"response.completed\"", "\"type\":\"response.failed\"", StringComparison.Ordinal)
                .Replace("\"status\":\"completed\",\"access_programs\"", "\"status\":\"failed\",\"access_programs\"", StringComparison.Ordinal))
            : FaultyReply.Body(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-cache-write.json"))
                .Replace("\"status\": \"completed\",\n  \"access_programs\"", "\"status\": \"failed\",\n  \"access_programs\"", StringComparison.Ordinal));
        await using var server = new FaultyProvider(reply);
        var gate = new Gate();
        await using var host = Host(server, gate, new ChatUsageBudget());

        await AdmittedAsync(() => Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming)));

        Assert.Equal((1, 1), gate.Counts);
    }

    /// <summary>An accepted answer that cannot be read is estimated, as in a call without retries, and added to the usage of the failed attempt.</summary>
    [Fact]
    public async Task An_unreadable_answer_after_a_retry_is_added_as_an_estimate()
    {
        await using var server = new FaultyProvider(
            RetriedAttemptCostTests.FailedReply(streaming: false, RetriedAttemptCostTests.Usage(100, 10)), FaultyReply.Body("<html>"));
        var gate = new Gate();
        var budget = new ChatUsageBudget();
        await using var host = Host(server, gate, budget, retries: 1);
        using var usage = UsageScope.Begin();

        await AdmittedAsync(() => Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: false)));

        Assert.Equal((2, 2), gate.Counts);
        var record = Assert.Single(usage.Records, r => r.Operation == "abandoned");
        Assert.Equal((10L, UsageTokenSource.Mixed), (record.OutputTokens, record.TokenSource));
        Assert.True(record.InputTokens > 100);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>The documented error events of the providers: the provider ended the answer itself, although it reported no usage.</summary>
    [Theory]
    [InlineData("OpenAI", """{"type":"response.failed","response":{"status":"failed"}}""")]
    [InlineData("OpenAI", """{"type":"error","code":"server_error","message":"failed"}""")]
    [InlineData("OpenAI", """{"error":{"message":"failed"}}""")]
    [InlineData("OpenAI", """{"type":"response.incomplete","response":{"status":"incomplete","output":[{"type":"function_call","call_id":"c","name":"n","arguments":"{}"}]}}""")]
    [InlineData("OpenAICompatible", """{"error":{"code":502,"message":"failed"}}""")]
    [InlineData("OpenAICompatible", """{"error":"failed"}""")]
    [InlineData("OpenAICompatible", """{"choices":[{"index":0,"delta":{},"finish_reason":"error"}]}""")]
    [InlineData("Anthropic", """{"type":"error","error":{"type":"overloaded_error","message":"failed"}}""")]
    [InlineData("GeminiApi", """{"error":{"code":503,"message":"failed","status":"UNAVAILABLE"}}""")]
    [InlineData("GeminiApi", """{"promptFeedback":{"blockReason":"SAFETY"}}""")]
    [InlineData("GeminiApi", """{"candidates":[{"finishReason":"OTHER"}]}""")]
    [InlineData("Ollama", """{"error":"failed"}""")]
    public async Task An_answer_that_the_provider_ended_with_a_failure_closes_the_admission_without_usage(string type, string data)
    {
        var reply = type == "Ollama" ? FaultyReply.Stream(data + "\n", "application/x-ndjson") : FaultyReply.Stream("data: " + data + "\n\n");
        await using var server = new FaultyProvider(reply);
        var gate = new Gate();
        await using var host = Host(server, gate, new ChatUsageBudget(), type: type);

        await AdmittedAsync(() => Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: true)));

        Assert.Equal((1, 1), gate.Counts);
    }

    /// <summary>A stream that breaks leaves the result unknown, also when the provider had already reported some usage or a retry follows.</summary>
    [Theory]
    [InlineData("OpenAI", "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r\"}}\n\n")]
    [InlineData("OpenAI", "data: {\"type\":\n\n")]
    [InlineData("GeminiApi", "data: {\"candidates\":[{\"content\":{\"parts\":[]}}],\"usageMetadata\":{\"promptTokenCount\":10,\"candidatesTokenCount\":1}}\n\n")]
    public async Task A_broken_stream_leaves_the_admission_open_and_a_failed_answer_after_it_does_not(string type, string broken)
    {
        var failed = type == "OpenAI" ? """{"type":"response.failed","response":{"status":"failed"}}""" : """{"error":{"code":503,"message":"failed","status":"UNAVAILABLE"}}""";
        foreach (var brokenFirst in new[] { true, false })
        {
            FaultyReply[] replies = [FaultyReply.Stream(broken), FaultyReply.Stream("data: " + failed + "\n\n")];
            await using var server = new FaultyProvider(brokenFirst ? replies : [replies[1], replies[0]]);
            var gate = new Gate();
            await using var host = Host(server, gate, new ChatUsageBudget(), retries: 1, type: type);

            await AdmittedAsync(() => Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: true)));

            Assert.Equal((2, 1), gate.Counts);
        }
    }

    /// <summary>The provider said that the first batch used no tokens, so the rejected second one does not turn the call into an estimate.</summary>
    [Fact]
    public async Task A_confirmed_usage_of_zero_is_settled_as_zero()
    {
        await using var server = new FaultyProvider(
            FaultyReply.Body("""{"data":[{"index":0,"embedding":[1,2]}],"usage":{"prompt_tokens":0,"total_tokens":0}}"""), FaultyReply.BadRequest());

        var (record, budget) = await FailedEmbeddingAsync(server);

        Assert.Equal(("abandoned", 0L, UsageTokenSource.Provider), (record.Operation, record.InputTokens, record.TokenSource));
        Assert.Equal((0m, 0m), (record.Cost, budget.SettledCost));
    }

    /// <summary>The connection broke after the texts were sent, so the gateway may charge for them. The record says that the cost is unknown.</summary>
    [Fact]
    public async Task An_embedding_request_without_an_answer_counts_in_the_budget_as_an_estimate()
    {
        await using var server = new FaultyProvider(FaultyReply.Drop());

        var (record, budget) = await FailedEmbeddingAsync(server);

        Assert.Equal(("abandoned", (decimal?)null, true), (record.Operation, record.Cost, Assert.Single(record.LiteLlmCalls!).OutcomeUnknown));
        Assert.True(budget.SettledCost > 0, $"{budget.SettledCost}");
    }

    /// <summary>A stream that broke before a successful retry: the first request may still run at the provider, whatever the second one returned.</summary>
    [Fact]
    public async Task A_successful_retry_leaves_the_admission_of_the_broken_attempt_open()
    {
        await using var server = new FaultyProvider(
            FaultyReply.Stream("data: {\"type\":\"response.created\",\"response\":{\"id\":\"r\"}}\n\n", breakAfter: 1), ChatUsageFixture.Reply(streaming: true));
        var gate = new Gate();
        await using var host = Host(server, gate, new ChatUsageBudget(), retries: 1);

        await AdmittedAsync(() => ChatUsageFixture.Call(host, streaming: true));

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal((2, 1), gate.Counts);
    }

    /// <summary>One batch confirmed zero, the next one said nothing: the known part is zero, so the rejected third batch is not estimated.</summary>
    [Theory]
    [InlineData("OpenAI")]
    [InlineData("GeminiApi")]
    [InlineData("Ollama")]
    public async Task A_confirmed_zero_next_to_an_unknown_batch_does_not_charge_the_rejected_one(string type)
    {
        string[] answers = type switch
        {
            "OpenAI" => ["""{"data":[{"index":0,"embedding":[1,2]}],"usage":{"prompt_tokens":0,"total_tokens":0}}""", """{"data":[{"index":0,"embedding":[1,2]}]}"""],
            "GeminiApi" => ["""{"embeddings":[{"values":[1,2]}],"usageMetadata":{"promptTokenCount":0}}""", """{"embeddings":[{"values":[1,2]}]}"""],
            _ => ["""{"embeddings":[[1,2]],"prompt_eval_count":0}""", """{"embeddings":[[1,2]]}"""],
        };
        // Gemini sends the batches in parallel: the delay lets the other two answers arrive before the rejection.
        await using var server = new FaultyProvider(FaultyReply.Body(answers[0]), FaultyReply.Body(answers[1]),
            type == "GeminiApi" ? FaultyReply.BadRequest().After(TimeSpan.FromSeconds(1)) : FaultyReply.BadRequest());
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, new Gate(), budget, batchSize: 1, type: type);
        using var usage = UsageScope.Begin();

        await AdmittedAsync(() => Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Embeddings()
            .GenerateAsync(["x", "y", new string('z', 4000)], new() { Dimensions = 2 }, Ct)));

        Assert.Equal(3, server.Requests.Count);
        Assert.Equal((0L, 0m), (Assert.Single(usage.Records).InputTokens, budget.SettledCost));   // the long input alone would be about a thousand tokens
    }

    /// <summary>An accepted answer that says nothing about usage is not a confirmed zero, whether or not its vectors can be read.</summary>
    [Theory]
    [InlineData("<html>")]
    [InlineData("""{"data":[{"index":0,"embedding":[]}]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1,2]}]}""")]
    public async Task An_embedding_answer_without_usage_is_estimated(string first)
    {
        await using var server = new FaultyProvider(FaultyReply.Body(first), FaultyReply.BadRequest());

        var (record, budget) = await FailedEmbeddingAsync(server);

        Assert.Equal(("abandoned", UsageTokenSource.Estimate), (record.Operation, record.TokenSource));
        Assert.True(record.Cost > 0);
        Assert.Equal(record.Cost, budget.SettledCost);
    }

    private static async Task<(LlmUsageRecord Record, EmbeddingUsageBudget Budget)> FailedEmbeddingAsync(FaultyProvider server)
    {
        var budget = new EmbeddingUsageBudget();
        await using var host = Host(server, new Gate(), budget, batchSize: 1);
        using var usage = UsageScope.Begin();
        await AdmittedAsync(() => Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Embeddings()
            .GenerateAsync(["x", new string('y', 4000)], new() { Dimensions = 2 }, Ct)));
        return (Assert.Single(usage.Records), budget);
    }
}

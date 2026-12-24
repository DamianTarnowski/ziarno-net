using System.Net.Sockets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// What an attempt cost when it did not end by itself: the limit of a model round, a caller who stops reading, a timeout that a retry follows.
/// The usage that the provider had already sent is settled once; only what it did not say is estimated. The events contain the documented
/// counters and just enough of a response to reach the parser.
/// </summary>
public sealed class InterruptedAttemptAccountingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A tool call is held back until the answer ends, so its usage has not reached the caller when the stream goes silent.</summary>
    private const string GeminiCall =
        """{"usageMetadata":{"promptTokenCount":100,"candidatesTokenCount":500,"totalTokenCount":600},"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"pick","args":{}}}]}}]}""";

    private const string GeminiText =
        """{"usageMetadata":{"promptTokenCount":100,"candidatesTokenCount":500,"totalTokenCount":600},"candidates":[{"content":{"role":"model","parts":[{"text":"x"}]}FINISH}]}""";

    private const string CompatibleText =
        """{"id":"c","choices":[{"index":0,"delta":{"content":"x"}FINISH}],"usage":{"prompt_tokens":100,"completion_tokens":500,"total_tokens":600}}""";

    private const string CompatibleCall =
        """{"id":"c","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"1","type":"function","function":{"name":"pick","arguments":"{}"}}]}}],"usage":{"prompt_tokens":100,"completion_tokens":500,"total_tokens":600}}""";

    private static FaultyReply Event(string json, StreamEnd then) => FaultyReply.Stream("data: " + json + "\n\n", breakAfter: 1, then: then);

    private static ServiceProvider Host(FaultyProvider server, ILlmBudget budget, string type, Action<ZiarnoOptions>? configure = null,
        Action<IServiceCollection>? register = null)
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Retry.MaxRetries = 0;
            options.Retry.BaseDelayMs = options.Retry.MaxDelayMs = 1;
            options.Tools.EmptyTurnNudge = null;
            options.Providers["p"] = new()
            {
                Type = type, ApiKey = "offline-fixture", Endpoint = server.Url + (type == "GeminiApi" ? "v1beta" : "v1"),
            };
            options.Models["model"] = new() { Provider = "p", Model = "m", MaxOutputTokens = 128, Pricing = ChatUsageFixture.Pricing() };
            options.Tasks["default"] = new() { Model = "model" };
            configure?.Invoke(options);
        }).AddOpenAI().AddGoogle().AddAnthropic();
        services.AddSingleton(budget);
        register?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static async Task ReadAsync(ServiceProvider host, bool stopAtText = false, CancellationToken cancellationToken = default)
    {
        await foreach (var update in host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync(ChatUsageFixture.Prompt, cancellationToken: cancellationToken))
        {
            if (stopAtText && update.Text.Length > 0)
            {
                return;
            }
        }
    }

    [Theory]
    [InlineData("GeminiApi", GeminiCall)]
    [InlineData("OpenAICompatible", CompatibleCall)]
    public async Task A_round_limit_keeps_the_usage_received_before_it(string type, string received)
    {
        await using var server = new FaultyProvider(Event(received, StreamEnd.Hold));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, type, options => options.Tasks["default"].RoundTimeoutSeconds = 1);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: true));

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal((100L, 500L, UsageTokenSource.Provider), (record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>The provider sends the counters together with the text, and the caller stops at that text.</summary>
    [Theory]
    [InlineData("GeminiApi", GeminiText, "")]
    [InlineData("GeminiApi", GeminiText, ",\"finishReason\":\"STOP\"")]
    [InlineData("OpenAICompatible", CompatibleText, "")]
    [InlineData("OpenAICompatible", CompatibleText, ",\"finish_reason\":\"stop\"")]
    public async Task A_stream_stopped_by_the_caller_is_settled_with_the_usage_already_sent(string type, string received, string finish)
    {
        await using var server = new FaultyProvider(Event(received.Replace("FINISH", finish, StringComparison.Ordinal), StreamEnd.Hold));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, type);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await ReadAsync(host, stopAtText: true, Ct);

        var record = Assert.Single(scope.Records);
        Assert.Equal((100L, 500L, UsageTokenSource.Provider), (record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(ChatUsageFixture.Pricing().Calculate(100, 0, 500), record.Cost);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>The total and the input say how long the output was, also when the provider does not name it.</summary>
    [Theory]
    [InlineData("GeminiApi", """{"usageMetadata":{"promptTokenCount":100,"totalTokenCount":600},"candidates":[{"content":{"role":"model","parts":[{"text":"x"}]}}]}""", 100L)]
    [InlineData("OpenAICompatible", """{"id":"c","choices":[{"index":0,"delta":{"content":"x"}}],"usage":{"prompt_tokens":100,"total_tokens":600}}""", 100L)]
    [InlineData("OpenAICompatible", """{"id":"c","choices":[{"index":0,"delta":{"content":"x"}}],"usage":{"total_tokens":600}}""", null)]
    [InlineData("OpenAICompatible", """{"id":"c","choices":[{"index":0,"delta":{"content":"x"}}],"usage":{"completion_tokens":500,"total_tokens":600}}""", 100L)]
    [InlineData("GeminiApi", """{"usageMetadata":{"promptTokenCount":100,"thoughtsTokenCount":20,"totalTokenCount":600},"candidates":[{"content":{"role":"model","parts":[{"text":"x"}]}}]}""", 100L)]
    [InlineData("GeminiApi", """{"usageMetadata":{"toolUsePromptTokenCount":10,"candidatesTokenCount":500,"totalTokenCount":600},"candidates":[{"content":{"role":"model","parts":[{"text":"x"}]}}]}""", 100L)]
    [InlineData("GeminiApi", """{"usageMetadata":{"thoughtsTokenCount":20,"totalTokenCount":600},"candidates":[{"content":{"role":"model","parts":[{"text":"x"}]}}]}""", null)]
    public async Task A_total_without_the_output_settles_a_stopped_stream(string type, string received, long? input)
    {
        await using var server = new FaultyProvider(Event(received, StreamEnd.Hold));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, type);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await ReadAsync(host, stopAtText: true, Ct);

        var record = Assert.Single(scope.Records);
        Assert.Equal(600L, record.InputTokens + record.OutputTokens);
        if (input is { } known) Assert.Equal(known, record.InputTokens);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>A counter that arrives after the total, and does not fit in it, still counts.</summary>
    [Fact]
    public async Task Thoughts_reported_after_the_total_are_settled_when_the_stream_is_stopped()
    {
        await using var server = new FaultyProvider(FaultyReply.Stream(
            """
            data: {"usageMetadata":{"promptTokenCount":100,"totalTokenCount":100}}

            data: {"usageMetadata":{"thoughtsTokenCount":20},"candidates":[{"content":{"role":"model","parts":[{"text":"x"}]}}]}


            """.ReplaceLineEndings("\n"), breakAfter: 2, then: StreamEnd.Hold));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, "GeminiApi");
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await ReadAsync(host, stopAtText: true, Ct);

        var record = Assert.Single(scope.Records);
        Assert.Equal((100L, 20L), (record.InputTokens, record.OutputTokens));
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>The same counters from an attempt that a retry replaced.</summary>
    [Theory]
    [InlineData("""{"id":"c","choices":[],"usage":{"total_tokens":600}}""", null)]
    [InlineData("""{"id":"c","choices":[],"usage":{"prompt_tokens":100,"total_tokens":600}}""", 100L)]
    [InlineData("""{"id":"c","choices":[],"usage":{"completion_tokens":500,"total_tokens":600}}""", 100L)]
    public async Task A_total_without_the_output_settles_an_attempt_replaced_by_a_retry(string received, long? input)
    {
        await using var server = new FaultyProvider(Event(received, StreamEnd.Drop),
            Event(CompatibleText.Replace("FINISH", ",\"finish_reason\":\"stop\"", StringComparison.Ordinal), StreamEnd.End));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, "OpenAICompatible", options => options.Retry.MaxRetries = 1);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await ReadAsync(host, cancellationToken: Ct);

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(1200L, scope.Records.Sum(r => r.InputTokens + r.OutputTokens));
        if (input is { } known) Assert.Equal(known + 100L, scope.Records.Sum(r => r.InputTokens));
        Assert.Equal(scope.Records.Sum(r => r.Cost), budget.Settled.Sum());
    }

    /// <summary>The same stream read to its end counts the usage once.</summary>
    [Theory]
    [InlineData("GeminiApi", GeminiText, ",\"finishReason\":\"STOP\"")]
    [InlineData("OpenAICompatible", CompatibleText, ",\"finish_reason\":\"stop\"")]
    public async Task A_stream_read_to_its_end_is_settled_once(string type, string received, string finish)
    {
        await using var server = new FaultyProvider(Event(received.Replace("FINISH", finish, StringComparison.Ordinal), StreamEnd.End));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, type);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await ReadAsync(host, cancellationToken: Ct);

        var record = Assert.Single(scope.Records);
        Assert.Equal(("chat", 100L, 500L), (record.Operation, record.InputTokens, record.OutputTokens));
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>The attempt that timed out is already counted, and no other request was on its way when the caller cancelled the pause.</summary>
    [Fact]
    public async Task Cancellation_in_the_pause_after_a_timeout_adds_no_second_attempt()
    {
        await using var server = new FaultyProvider(Event(GeminiCall, StreamEnd.Hold));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, "GeminiApi", options =>
        {
            options.Retry.MaxRetries = 1;
            options.Retry.BaseDelayMs = options.Retry.MaxDelayMs = 60_000;
            options.Providers["p"].Settings["StreamIdleTimeoutSeconds"] = "1";
        });
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = ReadAsync(host, cancellationToken: cancel.Token);
        await server.WaitForRequestsAsync(1, cancellationToken: Ct);
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.Equal((100L, 500L), (record.InputTokens, record.OutputTokens));
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>Claude reports its requests itself; one that got no headers in time is charged like that of any other provider.</summary>
    [Fact]
    public async Task Cancellation_in_the_pause_keeps_the_input_of_a_Claude_request_that_timed_out()
    {
        await using var server = new FaultyProvider(FaultyReply.Silent());
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, "Anthropic", options =>
        {
            options.Retry.MaxRetries = 1;
            options.Retry.BaseDelayMs = options.Retry.MaxDelayMs = 60_000;
            options.Providers["p"].Settings["HeadersTimeoutSeconds"] = "1";
        });
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = ReadAsync(host, cancellationToken: cancel.Token);
        await server.WaitForRequestsAsync(1, cancellationToken: Ct);
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.Single(server.Requests);
        var record = Assert.Single(scope.Records, r => r.Operation == "abandoned");
        Assert.True(record.InputTokens > 0);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>A verified gateway stream has been read to its end before its first text is passed on, so its usage is final when the caller stops there.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_buffered_gateway_stream_stopped_at_the_first_text_keeps_its_final_usage(bool cancelled)
    {
        var final = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 500, TotalTokenCount = 600 };
        using var gateway = new Pipeline.LiteLlmReliabilityChatClient(
            new FinishedStream(final), defaultSeconds: 30, roundLimit: null, nativeStream: true);
        var progress = new Pipeline.ProviderUsageProgress("p", "m");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        using (progress.Enter())
        {
            await using var updates = gateway.GetStreamingResponseAsync("question", cancellationToken: cancel.Token).GetAsyncEnumerator(cancel.Token);
            Assert.True(await updates.MoveNextAsync());
            Assert.Equal("x", updates.Current.Text);
            if (cancelled)
            {
                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await updates.MoveNextAsync());
            }
        }

        Assert.Equal((100L, 500L), (progress.Unread?.InputTokenCount, progress.Unread?.OutputTokenCount));
    }

    /// <summary>The gateway ended the answer and counted it; Ziarno refuses the answer, but the cost is known.</summary>
    [Theory]
    [InlineData("length", LlmErrorKind.OutputTruncated)]
    [InlineData("content_filter", LlmErrorKind.ContentFiltered)]
    public async Task A_refused_end_of_a_buffered_gateway_stream_keeps_its_usage(string finish, LlmErrorKind kind)
    {
        var final = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 500, TotalTokenCount = 600 };
        using var gateway = new Pipeline.LiteLlmReliabilityChatClient(
            new FinishedStream(final, new ChatFinishReason(finish)), defaultSeconds: 30, roundLimit: null, nativeStream: true);

        var error = await Assert.ThrowsAsync<LlmException>(() => gateway.GetStreamingResponseAsync("question", cancellationToken: Ct).ToChatResponseAsync(Ct));

        Assert.Equal(kind, error.Kind);
        var usage = Assert.IsType<UsageDetails>(error.Data["ziarno.chat.billed_usage"]);   // the key of BilledUsage
        Assert.Equal((100L, 500L), (usage.InputTokenCount, usage.OutputTokenCount));
    }

    /// <summary>The Anthropic client reports its requests itself, so the refusal of the gateway layer must not add the same usage again.</summary>
    [Theory]
    [InlineData("max_tokens", LlmErrorKind.OutputTruncated)]
    [InlineData("refusal", LlmErrorKind.ContentFiltered)]
    public async Task A_refused_end_of_a_Claude_stream_behind_a_gateway_is_charged_once(string stopReason, LlmErrorKind kind)
    {
        var stream = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-text.sse"))
            .Replace("\"stop_reason\":\"end_turn\"", $"\"stop_reason\":\"{stopReason}\"", StringComparison.Ordinal);
        await using var server = new FaultyProvider(FaultyReply.Stream(stream));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, "Anthropic", options =>
        {
            options.Providers["p"].Endpoint = server.Url;
            options.Transport.LiteLlmReliability = new() { Providers = ["p"], AllowLoopbackHttp = true };
        });
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() => ReadAsync(host, cancellationToken: Ct));

        Assert.Equal(kind, error.Kind);
        var record = Assert.Single(scope.Records, r => r.Cost > 0m);   // the failed call itself has a record without tokens
        Assert.Equal((2 + 314 + 1263, 342), (record.InputTokens, record.OutputTokens));   // the last counters of the recording
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>A refused connection reached no model, so the retry that succeeds is the only cost.</summary>
    [Fact]
    public async Task A_refused_connection_before_a_Claude_answer_costs_nothing()
    {
        await using var server = new FaultyProvider(FaultyReply.Body(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-thinking-dropped.json"))));
        var budget = new ChatUsageBudget();
        var connections = 0;
        await using var host = Host(server, budget, "Anthropic", options =>
        {
            options.Retry.MaxRetries = 1;
            options.Providers["p"].Endpoint = server.Url;
        }, services => services.AddHttpClient(ProviderContext.HttpClientNameFor("p")).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = async (context, ct) =>
            {
                if (Interlocked.Increment(ref connections) == 1)
                {
                    throw new SocketException((int)SocketError.ConnectionRefused);
                }

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(context.DnsEndPoint, ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        }));
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        var response = await host.GetRequiredService<IZiarno>().Chat().GetResponseAsync(ChatUsageFixture.Prompt, cancellationToken: Ct);

        Assert.Equal(2, connections);
        var record = Assert.Single(scope.Records);
        Assert.Equal(response.Usage!.InputTokenCount, record.InputTokens);
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));
    }

    /// <summary>Plumbing only: one text and a complete end with <paramref name="usage"/>.</summary>
    private sealed class FinishedStream(UsageDetails usage, ChatFinishReason? finish = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "x");
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(usage)]) { FinishReason = finish ?? ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>A request that got no answer in time may still run at the provider: its input counts, whether or not a retry succeeds.</summary>
    [Theory]
    [InlineData("OpenAI", false)]
    [InlineData("OpenAI", true)]
    [InlineData("GeminiApi", true)]
    public async Task A_timeout_followed_by_a_retry_is_charged_like_one_without_it(string type, bool streaming)
    {
        long estimated;
        await using (var silent = new FaultyProvider(FaultyReply.Silent()))
        {
            await using var alone = Host(silent, new ChatUsageBudget(), type, Limits);
            using var scope = UsageScope.Begin();
            await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(alone, streaming));
            estimated = Assert.Single(scope.Records, r => r.Operation == "abandoned").InputTokens;
            Assert.True(estimated > 0);
        }

        var answer = type == "OpenAI"
            ? ChatUsageFixture.Reply(streaming, response => response["usage"] = RetriedAttemptCostTests.Usage(20, 2))
            : Event(GeminiText.Replace("FINISH", ",\"finishReason\":\"STOP\"", StringComparison.Ordinal)
                .Replace("\"promptTokenCount\":100,\"candidatesTokenCount\":500,\"totalTokenCount\":600",
                    "\"promptTokenCount\":20,\"candidatesTokenCount\":2,\"totalTokenCount\":22", StringComparison.Ordinal), StreamEnd.End);
        await using var server = new FaultyProvider(FaultyReply.Silent(), answer);
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, type, options =>
        {
            Limits(options);
            options.Retry.MaxRetries = 1;
        });
        using var payer = LlmBudget.For(new("company-a"));
        using var usage = UsageScope.Begin();

        var response = await ChatUsageFixture.Call(host, streaming);

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(20, response.Usage?.InputTokenCount);
        var record = Assert.Single(usage.Records);
        Assert.Equal((20 + estimated, 2L, UsageTokenSource.Mixed), (record.InputTokens, record.OutputTokens, record.TokenSource));
        Assert.Equal(record.Cost, Assert.Single(budget.Settled));

        static void Limits(ZiarnoOptions options)
        {
            options.Providers["p"].TimeoutSeconds = 1;
            options.Providers["p"].Settings["HeadersTimeoutSeconds"] = "1";
        }
    }

    /// <summary>The provider named its price without counting tokens, and the stream ended without a finish reason.</summary>
    [Fact]
    public async Task A_broken_stream_keeps_the_cost_given_by_the_provider()
    {
        await using var server = new FaultyProvider(Event("""{"id":"c","choices":[],"usage":{"cost":0.0123}}""", StreamEnd.End));
        var budget = new ChatUsageBudget();
        await using var host = Host(server, budget, "OpenAICompatible", options => options.Models["model"].Pricing!.UseProviderCost = true);
        using var payer = LlmBudget.For(new("company-a"));
        using var scope = UsageScope.Begin();

        await Assert.ThrowsAsync<LlmException>(() => ChatUsageFixture.Call(host, streaming: true));

        Assert.Equal(0.0123m, Assert.Single(scope.Records, r => r.Operation == "abandoned").Cost);
        Assert.Equal(0.0123m, Assert.Single(budget.Settled));
    }
}

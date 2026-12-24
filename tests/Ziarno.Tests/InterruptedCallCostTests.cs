using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Budgets;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Cost of an interrupted call: "Stop" after the first fragment, a stream dropped after the first fragment, a timeout of the last model
/// and before failover, the hedging loser, a retry before the interruption. The budget settles exactly what the usage records show, and
/// no call has two cost records. No models: the real OpenAI client (Responses API) and a local socket server that replays recordings of
/// real responses (<c>responses-text-stream.sse</c>, whole or cut after the first text fragment, <c>responses-cache-write.json</c>),
/// stays silent, rejects with 400/429, or drops the connection.
/// </summary>
public sealed class InterruptedCallCostTests : IDisposable
{
    private static readonly ModelPricing Pricing = new()
    {
        InputPerMillion = 1m, CachedInputPerMillion = 0.1m, CacheWriteInputPerMillion = 1.25m, OutputPerMillion = 5m,
    };

    private readonly List<ScriptedServer> _servers = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _servers.ForEach(s => s.Dispose());
    }

    [Fact]
    public async Task Stop_after_the_first_fragment_gives_an_interruption_record_equal_to_the_budget()
    {
        var main = Server(Reply.StreamFirstChunkThenHold);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny" }, ("glowny", main));
        await using (host)
        {
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                await foreach (var update in Chat(host).GetStreamingResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: Ct))
                {
                    if (update.Text.Length > 0)
                    {
                        break;   // "Stop" in a chat right after the first fragment
                    }
                }
            }

            var record = Assert.Single(sink.Records);
            Assert.Equal(("abandoned", true, false, (LlmErrorKind?)null), (record.Operation, record.Streaming, record.Success, record.Error));
            Assert.Equal(("firma-a", "glowny", 2L), (record.Tenant, record.Model, record.OutputTokens));   // "Wars": 4 characters ≈ 2 tokens
            Assert.True(record.InputTokens > 0);
            Assert.Equal(Pricing.Calculate(record.InputTokens, 0, record.OutputTokens), record.Cost);
            Assert.Equal(record.Cost, budget.Spent("firma-a").Today);
        }
    }

    [Fact]
    public async Task Stream_dropped_after_the_first_fragment_gives_one_cost_record_without_failover()
    {
        var main = Server(Reply.StreamFirstChunkThenDrop);
        var spare = Server(Reply.StreamFull);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny", Fallback = ["zapas"] }, ("glowny", main), ("zapas", spare));
        await using (host)
        {
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                await Assert.ThrowsAsync<LlmException>(async () =>
                {
                    await foreach (var update in Chat(host).GetStreamingResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: Ct))
                    {
                        if (update.Text.Length > 0)
                        {
                            main.Drop();
                        }
                    }
                });
            }

            Assert.Equal(0, spare.Connections);   // a response must not be stitched together from two models
            var abandoned = Assert.Single(sink.Records, r => r.Operation == "abandoned");
            Assert.NotNull(abandoned.Error);
            Assert.Equal(2L, abandoned.OutputTokens);
            Assert.Null(Assert.Single(sink.Records, r => r.Operation == "chat").Cost);   // the call error record has no cost
            Assert.Equal(sink.Records.Sum(r => r.Cost ?? 0), budget.Spent("firma-a").Today);
            Assert.True(budget.Spent("firma-a").Today > 0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Timeout_of_the_last_model_gives_an_estimate_in_the_budget_and_in_the_records(bool streaming)
    {
        var silent = Server(Reply.Silent);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny" }, ("glowny", silent));
        await using (host)
        {
            LlmException error;
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                error = await Assert.ThrowsAsync<LlmException>(() => CallAsync(Chat(host), streaming));
            }

            Assert.Equal(LlmErrorKind.Timeout, error.Kind);
            var abandoned = Assert.Single(sink.Records, r => r.Operation == "abandoned");
            Assert.Equal((LlmErrorKind?)LlmErrorKind.Timeout, abandoned.Error);
            Assert.Equal((0L, Pricing.Calculate(abandoned.InputTokens, 0, 0)), (abandoned.OutputTokens, abandoned.Cost));
            Assert.Equal(abandoned.Cost, budget.Spent("firma-a").Today);
            Assert.Equal(2, sink.Records.Count);   // + the call error record without a cost
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Timeout_before_failover_gives_one_interruption_record_and_the_fallback_response(bool streaming)
    {
        var silent = Server(Reply.Silent);
        var spare = Server(streaming ? Reply.StreamFull : Reply.Json);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny", Fallback = ["zapas"] }, ("glowny", silent), ("zapas", spare));
        await using (host)
        {
            decimal? cost;
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                cost = await CallAsync(Chat(host), streaming);
            }

            var abandoned = Assert.Single(sink.Records, r => r.Operation == "abandoned");   // exactly one: failover does not add its own record
            Assert.Equal(("glowny", (LlmErrorKind?)LlmErrorKind.Timeout), (abandoned.Model, abandoned.Error));
            var answered = Assert.Single(sink.Records, r => r.Operation == "chat");
            Assert.Equal(("zapas", true), (answered.Model, answered.Success));
            Assert.Equal(sink.Records.Sum(r => r.Cost ?? 0), budget.Spent("firma-a").Today);
            Assert.Equal(budget.Spent("firma-a").Today, cost);   // the call cost includes the abandoned model
        }
    }

    [Fact]
    public async Task Retry_after_429_and_Stop_give_one_interruption_record()
    {
        var main = Server(Reply.RateLimited, Reply.StreamFirstChunkThenHold);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny" }, ("glowny", main));
        await using (host)
        {
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                await foreach (var update in Chat(host).GetStreamingResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: Ct))
                {
                    if (update.Text.Length > 0)
                    {
                        break;
                    }
                }
            }

            Assert.Equal(2, main.Connections);   // 429, then a retry under the same reservation
            var record = Assert.Single(sink.Records);
            Assert.Equal("abandoned", record.Operation);
            Assert.Equal(record.Cost, budget.Spent("firma-a").Today);
        }
    }

    /// <summary>The payer of a stream is the one from its start: a consumer that changes it while reading does not split the reservation from the record.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Payer_changed_while_reading_a_stream_does_not_take_over_its_cost(bool stop)
    {
        var main = Server(stop ? Reply.StreamFirstChunkThenHold : Reply.StreamFull);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny" }, ("glowny", main));
        await using (host)
        {
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                var stream = Chat(host).GetStreamingResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: Ct).GetAsyncEnumerator(Ct);
                Assert.True(await stream.MoveNextAsync());
                using (LlmBudget.For(new BudgetSubject("firma-b")))
                {
                    while ((!stop || stream.Current.Text.Length == 0) && await stream.MoveNextAsync())
                    {
                    }

                    await stream.DisposeAsync();
                    Assert.Equal("firma-b", LlmBudget.Subject?.Tenant);
                }
            }

            var record = Assert.Single(sink.Records);
            Assert.Equal((stop ? "abandoned" : "chat", "firma-a"), (record.Operation, record.Tenant));
            Assert.Equal(record.Cost, budget.Spent("firma-a").Today);
            Assert.Equal(0m, budget.Spent("firma-b").Today);
        }
    }

    /// <summary>
    /// A stream returned out of the scope of its payer and read later, through the whole pipeline: the payer of the call pays, not the one of the
    /// reader. A payer in the options goes first, and a stream requested without any payer takes the one of its reader.
    /// </summary>
    [Theory]
    [InlineData("firma-a", null, null, "firma-a")]
    [InlineData("firma-a", null, "firma-b", "firma-a")]
    [InlineData(null, null, "firma-b", "firma-b")]
    [InlineData("firma-a", "firma-c", "firma-b", "firma-c")]
    [InlineData(null, "firma-c", "firma-b", "firma-c")]
    public async Task Stream_is_paid_by_the_payer_from_the_moment_of_the_call(string? atCall, string? inOptions, string? atReading, string expected)
    {
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny" }, ("glowny", Server(Reply.StreamFull)));
        await using (host)
        {
            var options = inOptions is null ? null : new ChatOptions().WithBudget(new BudgetSubject(inOptions));
            IAsyncEnumerable<ChatResponseUpdate> stream;
            using (atCall is null ? null : LlmBudget.For(new BudgetSubject(atCall)))
            {
                stream = Chat(host).GetStreamingResponseAsync("Wymień trzy miasta w Polsce.", options, Ct);
            }

            using (atReading is null ? null : LlmBudget.For(new BudgetSubject(atReading)))
            {
                await foreach (var _ in stream)
                {
                    Assert.Equal(atReading, LlmBudget.Subject?.Tenant);
                }
            }

            var record = Assert.Single(sink.Records);
            Assert.Equal(expected, record.Tenant);
            Assert.True(record.Cost > 0m);
            Assert.All((string[])["firma-a", "firma-b", "firma-c"], tenant => Assert.Equal(tenant == expected ? record.Cost : 0m, budget.Spent(tenant).Today));
        }
    }

    /// <summary>The layer of LiteLLM data classes stands above the others, so it must hand down the payer of the call as well.</summary>
    [Theory]
    [InlineData("firma-a", "firma-a")]
    [InlineData(null, "firma-b")]
    public async Task Data_class_layer_hands_down_the_payer_from_the_moment_of_the_call(string? atCall, string expected)
    {
        var probe = new PayerProbe();
        using var dataClass = AiDataClassScope.Use("public");
        using var client = new LiteLlmDataClassChatClient(probe, new LiteLlmDataClassPolicy(
            new() { ["public"] = 0 }, [], [], [], localOnly: false, requireClassifiedTextForCloud: false, "local", null, null, null, null, []));
        IAsyncEnumerable<ChatResponseUpdate> stream;
        using (atCall is null ? null : LlmBudget.For(new BudgetSubject(atCall)))
        {
            stream = client.GetStreamingResponseAsync("x", cancellationToken: Ct);
        }

        using (LlmBudget.For(new BudgetSubject("firma-b")))
        {
            await foreach (var _ in stream) { }
        }

        Assert.Equal(expected, probe.Payer);
    }

    private sealed class PayerProbe : IChatClient
    {
        public string? Payer { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Payer = LlmBudget.Subject?.Tenant;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "x")).ToChatResponseUpdates().ToAsyncEnumerable();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task Stream_rejected_before_the_first_fragment_has_no_cost()
    {
        var rejecting = Server(Reply.Reject400);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny" }, ("glowny", rejecting));
        await using (host)
        {
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                Assert.Equal(LlmErrorKind.InvalidRequest, (await Assert.ThrowsAsync<LlmException>(() => CallAsync(Chat(host), streaming: true))).Kind);
            }

            Assert.DoesNotContain(sink.Records, r => r.Operation == "abandoned");
            Assert.Equal(0m, budget.Spent("firma-a").Today);   // the input estimate is not charged for a rejected request
        }
    }

    [Fact]
    public async Task Cancellation_by_the_caller_without_a_stream_gives_an_interruption_record()
    {
        var silent = Server(Reply.Silent);
        var (host, budget, sink) = Build(o =>
        {
            o.Tasks["default"] = new() { Model = "glowny" };
            o.Providers["glowny"].TimeoutSeconds = 60;
        }, ("glowny", silent));
        await using (host)
        {
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Chat(host).GetResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: cancel.Token));
            }

            var record = Assert.Single(sink.Records);
            Assert.Equal(("abandoned", false, (LlmErrorKind?)null), (record.Operation, record.Streaming, record.Error));
            Assert.Equal(record.Cost, budget.Spent("firma-a").Today);
            Assert.True(record.Cost > 0);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hedging_loser_gives_one_interruption_record_equal_to_the_budget(bool streaming)
    {
        var silent = Server(Reply.Silent);
        var spare = Server(streaming ? Reply.StreamFull : Reply.Json);
        var (host, budget, sink) = Build(o =>
        {
            o.Tasks["default"] = new() { Model = "glowny", Fallback = ["zapas"], HedgeAfterSeconds = 0.2 };
            o.Providers["glowny"].TimeoutSeconds = 60;
            o.Providers["glowny"].Settings["HeadersTimeoutSeconds"] = "60";
        }, ("glowny", silent), ("zapas", spare));
        await using (host)
        {
            decimal? cost;
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                cost = await CallAsync(Chat(host), streaming);
            }

            // In a stream the loser closes in the background (the winner's first fragment does not wait for it), so allow a moment for the record.
            for (var i = 0; i < 100 && !sink.Records.Any(r => r.Operation == "abandoned"); i++)
            {
                await Task.Delay(20, Ct);
            }

            var abandoned = Assert.Single(sink.Records, r => r.Operation == "abandoned");
            Assert.Equal(("glowny", (LlmErrorKind?)null), (abandoned.Model, abandoned.Error));
            Assert.Equal("zapas", Assert.Single(sink.Records, r => r.Operation == "chat").Model);
            Assert.Equal(sink.Records.Sum(r => r.Cost ?? 0), budget.Spent("firma-a").Today);
            if (!streaming)
            {
                Assert.Equal(budget.Spent("firma-a").Today, cost);   // without a stream the loser is included in the call cost
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Normal_call_has_no_interruption_record(bool streaming)
    {
        var server = Server(streaming ? Reply.StreamFull : Reply.Json);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny" }, ("glowny", server));
        await using (host)
        {
            decimal? cost;
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                cost = await CallAsync(Chat(host), streaming);
            }

            var record = Assert.Single(sink.Records);
            Assert.Equal(("chat", true), (record.Operation, record.Success));
            Assert.Equal(Pricing.Calculate(record.InputTokens, record.CachedInputTokens, record.OutputTokens, record.CacheWriteInputTokens), record.Cost);
            Assert.Equal((record.Cost, record.Cost), (budget.Spent("firma-a").Today, cost));
            Assert.Equal(streaming ? (32L, 90L) : (5175L, 15L), (record.InputTokens, record.OutputTokens));
        }
    }

    [Fact]
    public async Task Default_payer_of_the_budget_is_also_in_the_usage_records()
    {
        // Without a payer in the call the budget charges the default payer; the records (normal and interrupted) must carry the same tenant,
        // otherwise the per-tenant summary does not match the budget.
        var main = Server(Reply.Json, Reply.StreamFirstChunkThenHold);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny" }, new BudgetSubject("aplikacja"), ("glowny", main));
        await using (host)
        {
            await Chat(host).GetResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: Ct);
            await foreach (var update in Chat(host).GetStreamingResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: Ct))
            {
                if (update.Text.Length > 0)
                {
                    break;
                }
            }

            Assert.Equal(["chat", "abandoned"], sink.Records.Select(r => r.Operation));
            Assert.All(sink.Records, r => Assert.Equal("aplikacja", r.Tenant));
            Assert.Equal(sink.Records.Sum(r => r.Cost ?? 0), budget.Spent("aplikacja").Today);
        }
    }

    [Fact]
    public void Usage_of_an_interrupted_stream_is_completed_with_an_estimate()
    {
        // Anthropic reports the input at the start of the stream: it stays exact, and the output is not lower than the generated text.
        var seen = new UsageDetails { InputTokenCount = 5000, CachedInputTokenCount = 4000, OutputTokenCount = 1 };
        var usage = ModelCostChatClient.Interrupted(seen, sawUsage: true, estimatedInput: 7000, estimatedOutput: 40);
        Assert.Equal((5000L, 4000L, 40L), (usage.InputTokenCount, usage.CachedInputTokenCount, usage.OutputTokenCount));

        var none = ModelCostChatClient.Interrupted(new UsageDetails(), sawUsage: false, estimatedInput: 7000, estimatedOutput: 40);
        Assert.Equal((7000L, (long?)null, 40L), (none.InputTokenCount, none.CachedInputTokenCount, none.OutputTokenCount));
    }

    private static IChatClient Chat(ServiceProvider host) => host.GetRequiredService<IZiarno>().Chat();

    /// <summary>A call without a stream or a whole streamed call; returns the call cost (<c>GetCost</c>).</summary>
    private static async Task<decimal?> CallAsync(IChatClient chat, bool streaming)
    {
        if (!streaming)
        {
            return (await chat.GetResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: Ct)).GetCost();
        }

        List<ChatResponseUpdate> updates = [];
        await foreach (var update in chat.GetStreamingResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: Ct))
        {
            updates.Add(update);
        }

        return updates.ToChatResponse().GetCost();
    }

    private ScriptedServer Server(params Reply[] script)
    {
        var server = new ScriptedServer(script);
        _servers.Add(server);
        return server;
    }

    private static (ServiceProvider Host, InMemoryLlmBudget Budget, Collector Sink) Build(
        Action<ZiarnoOptions> configure, params (string Name, ScriptedServer Server)[] models) => Build(configure, null, models);

    private static (ServiceProvider Host, InMemoryLlmBudget Budget, Collector Sink) Build(
        Action<ZiarnoOptions> configure, BudgetSubject? defaultPayer, params (string Name, ScriptedServer Server)[] models)
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 10m));
        var sink = new Collector();
        var services = new ServiceCollection();
        if (defaultPayer is not null)
        {
            services.AddSingleton(new BudgetOptions { DefaultSubject = defaultPayer });
        }

        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 2;
            o.Retry.BaseDelayMs = 1;
            o.Retry.MaxDelayMs = 5;
            foreach (var (name, server) in models)
            {
                o.Providers[name] = new()
                {
                    Type = "OpenAI", Endpoint = server.Url, ApiKey = "nieistotny", TimeoutSeconds = 1, Settings = { ["HeadersTimeoutSeconds"] = "1" },
                };
                o.Models[name] = new() { Provider = name, Model = "gpt-6.1-sol", Reasoning = "low", Pricing = Pricing };
            }

            configure(o);
        }).AddOpenAI();
        services.AddSingleton<ILlmBudget>(budget);
        services.AddSingleton<ILlmUsageSink>(sink);
        return (services.BuildServiceProvider(), budget, sink);
    }

    private enum Reply
    {
        Silent,
        Reject400,
        RateLimited,
        RateLimitedLong,
        StreamFirstChunkThenHold,
        StreamFirstChunkThenDrop,
        StreamFull,
        Json,
    }

    private sealed class Collector : ILlmUsageSink
    {
        private readonly ConcurrentQueue<LlmUsageRecord> _records = new();

        public List<LlmUsageRecord> Records => [.. _records];

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            _records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Local HTTP server on a raw socket: consecutive requests get consecutive responses from the scenario (the last one repeats).
    /// Streams and JSON are recordings of real Responses API responses from <c>Fixtures</c>.
    /// </summary>
    private sealed class ScriptedServer : IDisposable
    {
        private const string RejectBody = """{"error":{"message":"rejected (test)","type":"invalid_request_error","code":"invalid_value"}}""";
        private const string RateLimitBody = """{"error":{"message":"too many requests (test)","type":"requests","code":"rate_limit_exceeded"}}""";

        private static readonly string[] StreamEvents = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-text-stream.sse"))
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries);

        private static readonly byte[] JsonBody = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-cache-write.json"));

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<Socket> _held = [];
        private readonly Reply[] _script;
        private readonly TaskCompletionSource _drop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _connections;

        public ScriptedServer(Reply[] script)
        {
            _script = script;
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        public int Connections => Volatile.Read(ref _connections);

        /// <summary>Drops the connection of <see cref="Reply.StreamFirstChunkThenDrop"/>. Not after a fixed time, because a reset also discards what the client has not read yet.</summary>
        public void Drop() => _drop.TrySetResult();

        public void Dispose()
        {
            _listener.Stop();
            lock (_held)
            {
                _held.ForEach(s => s.Dispose());
            }
        }

        /// <summary>Stream events up to and including the first text fragment.</summary>
        private static IEnumerable<string> FirstChunk()
        {
            foreach (var e in StreamEvents)
            {
                yield return e;
                if (e.StartsWith("event: response.output_text.delta", StringComparison.Ordinal))
                {
                    yield break;
                }
            }
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                var index = Interlocked.Increment(ref _connections) - 1;
                _ = ServeAsync(socket, _script[Math.Min(index, _script.Length - 1)]);
            }
        }

        private async Task ServeAsync(Socket socket, Reply reply)
        {
            try
            {
                await ReadRequestAsync(socket);
                switch (reply)
                {
                    case Reply.Silent:
                        Hold(socket);
                        return;
                    case Reply.Reject400:
                        await SendAsync(socket, "400 Bad Request", "application/json", Encoding.UTF8.GetBytes(RejectBody));
                        break;
                    case Reply.RateLimitedLong:
                        await SendAsync(socket, "429 Too Many Requests", "application/json", Encoding.UTF8.GetBytes(RateLimitBody), "Retry-After: 20\r\n");
                        break;
                    case Reply.RateLimited:
                        await SendAsync(socket, "429 Too Many Requests", "application/json", Encoding.UTF8.GetBytes(RateLimitBody), "Retry-After: 0\r\n");
                        break;
                    case Reply.Json:
                        await SendAsync(socket, "200 OK", "application/json", JsonBody);
                        break;
                    default:
                        await socket.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n"));
                        var events = reply == Reply.StreamFull ? StreamEvents : FirstChunk();
                        foreach (var e in events)
                        {
                            await socket.SendAsync(Encoding.UTF8.GetBytes(e + "\n\n"));
                        }

                        if (reply == Reply.StreamFirstChunkThenHold)
                        {
                            Hold(socket);
                            return;
                        }

                        if (reply == Reply.StreamFirstChunkThenDrop)
                        {
                            await _drop.Task;
                            socket.LingerState = new LingerOption(true, 0);   // RST: a dropped connection, not a normal end
                            socket.Close();
                            return;
                        }

                        break;
                }

                socket.Shutdown(SocketShutdown.Both);
                socket.Dispose();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                socket.Dispose();
            }
        }

        private void Hold(Socket socket)
        {
            lock (_held)
            {
                _held.Add(socket);   // the connection stays open without a further response until the end of the test
            }
        }

        private static async Task SendAsync(Socket socket, string status, string contentType, byte[] body, string extraHeaders = "")
        {
            await socket.SendAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\n{extraHeaders}Connection: close\r\n\r\n"));
            await socket.SendAsync(body);
        }

        private static async Task ReadRequestAsync(Socket socket)
        {
            var buffer = new List<byte>();
            var chunk = new byte[8192];
            var headerEnd = -1;
            var contentLength = 0;
            while (true)
            {
                var read = await socket.ReceiveAsync(chunk);
                if (read == 0)
                {
                    return;
                }

                buffer.AddRange(chunk.AsSpan(0, read).ToArray());
                if (headerEnd < 0)
                {
                    var text = Encoding.ASCII.GetString([.. buffer]);
                    var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        headerEnd = end + 4;
                        var line = text[..end].Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                        contentLength = line is null ? 0 : int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    }
                }

                if (headerEnd >= 0 && buffer.Count >= headerEnd + contentLength)
                {
                    return;
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_in_the_pause_after_429_costs_nothing(bool streaming)
    {
        var main = Server(Reply.RateLimitedLong, Reply.StreamFull);
        var (host, budget, sink) = Build(o => o.Tasks["default"] = new() { Model = "glowny" }, ("glowny", main));
        await using (host)
        {
            using (LlmBudget.For(new BudgetSubject("firma-a")))
            {
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                cancel.CancelAfter(TimeSpan.FromSeconds(2));   // the 429 returns at once, the pause takes 20 s
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    if (!streaming)
                    {
                        await Chat(host).GetResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: cancel.Token);
                        return;
                    }

                    await foreach (var _ in Chat(host).GetStreamingResponseAsync("Wymień trzy miasta w Polsce.", cancellationToken: cancel.Token))
                    {
                    }
                });
            }

            Assert.Equal(1, main.Connections);   // the only request was rejected
            Assert.DoesNotContain(sink.Records, r => r.Operation == "abandoned");
            Assert.Equal(0m, budget.Spent("firma-a").Today);
        }
    }
}

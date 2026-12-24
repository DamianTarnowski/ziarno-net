using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// What a provider written outside Ziarno can rely on: ordinary .NET exceptions count as errors of the model, the time limit holds, and an answer
/// without usage still has a cost. The provider is a stub, because the subject is the pipeline around it.
/// </summary>
public sealed class OwnProviderContractTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class OwnProvider : IZiarnoProvider
    {
        public Func<CancellationToken, Task<ChatResponse>> Main { get; set; } = null!;

        public Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? MainStream { get; init; }

        public Func<CancellationToken, Task<ChatResponse>> Spare { get; init; } =
            static _ => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "from the spare")));

        public IReadOnlyCollection<string> Types { get; } = ["Own"];

        public IChatClient CreateChatClient(ProviderContext context) =>
            context.Name == "main" ? new Client(ct => Main(ct), MainStream) : new Client(Spare, null);

        private sealed class Client(
            Func<CancellationToken, Task<ChatResponse>> respond, Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? stream) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                respond(cancellationToken);

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
                IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                if (stream is not null)
                {
                    await foreach (var update in stream(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        yield return update;
                    }

                    yield break;
                }

                foreach (var update in (await respond(cancellationToken).ConfigureAwait(false)).ToChatResponseUpdates())
                {
                    yield return update;
                }
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }
    }

    private static (ServiceProvider Host, IZiarno Ai) Host(Func<CancellationToken, Task<ChatResponse>> main, int? timeout = null) =>
        Host(new OwnProvider { Main = main }, timeout);

    private static (ServiceProvider Host, IZiarno Ai) Host(
        OwnProvider provider, int? timeout = null, Action<ZiarnoOptions>? configure = null, Action<IServiceCollection>? add = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IZiarnoProvider>(provider);
        add?.Invoke(services);
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["main"] = new() { Type = "Own", TimeoutSeconds = timeout };
            o.Providers["spare"] = new() { Type = "Own" };
            o.Models["a"] = new() { Provider = "main", Model = "model-a", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Models["b"] = new() { Provider = "spare", Model = "model-b", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "a", Fallback = ["b"] };
            configure?.Invoke(o);
        });
        var host = services.BuildServiceProvider();
        return (host, host.GetRequiredService<IZiarno>());
    }

    [Theory]
    [InlineData("http", LlmErrorKind.Unavailable, false)]
    [InlineData("http", LlmErrorKind.Unavailable, true)]
    [InlineData("status", LlmErrorKind.RateLimited, false)]
    [InlineData("json", LlmErrorKind.ServerError, false)]
    [InlineData("json", LlmErrorKind.ServerError, true)]
    [InlineData("timeout", LlmErrorKind.Timeout, false)]
    public async Task Ordinary_exception_gets_a_kind_and_goes_to_the_fallback_model(string what, LlmErrorKind kind, bool streaming)
    {
        var (host, ai) = Host(_ => throw (what switch
        {
            "http" => new HttpRequestException("connection refused"),
            "status" => new HttpRequestException("too many", null, HttpStatusCode.TooManyRequests),
            "json" => new JsonException("not JSON"),
            _ => (Exception)new TaskCanceledException("HttpClient.Timeout"),
        }));
        using var owned = host;
        using var usage = UsageScope.Begin();

        var response = streaming
            ? await ai.Chat("default").GetStreamingResponseAsync("Hi", cancellationToken: Ct).ToChatResponseAsync(Ct)
            : await ai.Chat("default").GetResponseAsync("Hi", cancellationToken: Ct);

        Assert.Equal("from the spare", response.Text);
        Assert.Equal(kind, ai.ModelStatuses().Single(s => s.Model == "a").LastErrorKind);
        // Nothing is charged for a refused call; a call without an answer in time may be, so its input is estimated.
        Assert.Equal(kind == LlmErrorKind.Timeout ? ["a", "b"] : ["b"], usage.Records.Select(r => r.Model));
    }

    /// <summary>A client that never looks at the limit still loses the call to the fallback model.</summary>
    [Fact]
    public async Task Time_limit_of_the_provider_holds_without_help_from_the_client()
    {
        var (host, ai) = Host(async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null!;
        }, timeout: 1);
        using var owned = host;

        Assert.Equal("from the spare", (await ai.Chat("default").GetResponseAsync("Hi", cancellationToken: Ct)).Text);
    }

    private static async Task<ChatResponse> AskAsync(IZiarno ai, bool streaming, string prompt = "Hi", CancellationToken? stop = null) => streaming
        ? await ai.Chat("default").GetStreamingResponseAsync(prompt, cancellationToken: stop ?? Ct).ToChatResponseAsync(stop ?? Ct)
        : await ai.Chat("default").GetResponseAsync(prompt, cancellationToken: stop ?? Ct);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Status_402_is_a_billing_failure_and_stops_a_task_that_asks_for_it(bool streaming)
    {
        var main = new OwnProvider { Main = static _ => throw new HttpRequestException("pay", null, HttpStatusCode.PaymentRequired) };
        var (host, ai) = Host(main, configure: static o => o.Tasks["default"].StopOnBillingFailure = true);
        using var owned = host;

        var error = await Assert.ThrowsAsync<LlmException>(() => AskAsync(ai, streaming));

        Assert.Equal((LlmErrorKind.QuotaExhausted, true, 402), (error.Kind, error.IsProviderBillingFailure, (int?)error.StatusCode));
    }

    /// <summary>The text of an exception written outside Ziarno can carry an address with a key; only its kind goes to the message, the state and the log.</summary>
    [Theory]
    [InlineData("http", "HttpRequestException, NameResolutionError")]
    [InlineData("plain", "HttpRequestException")]
    [InlineData("io", "IOException")]
    [InlineData("socket", "SocketException, ConnectionRefused")]
    public async Task Text_of_a_foreign_exception_stays_only_in_the_inner_exception(string what, string expected)
    {
        const string Secret = "https://example.test/v1?key=offline-secret";
        Exception original = what switch
        {
            "http" => new HttpRequestException(HttpRequestError.NameResolutionError, Secret),
            "plain" => new HttpRequestException(Secret),
            "io" => new IOException(Secret),
            _ => new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused, Secret),
        };
        var log = new PricingDriftTests.WarningLog();
        var provider = new OwnProvider { Main = _ => throw original, Spare = static _ => throw new NotSupportedException(Secret) };
        var (host, ai) = Host(provider, add: services => services.AddLogging(b => b.AddProvider(log)));
        using var owned = host;

        var error = await Assert.ThrowsAsync<LlmException>(() => AskAsync(ai, streaming: false));

        Assert.Same(original, error.InnerException);
        Assert.Contains($"({expected})", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("offline-secret", ai.ModelStatuses().Single(s => s.Model == "a").LastError!, StringComparison.Ordinal);
        Assert.Contains(log.Messages, line => line.Contains(nameof(NotSupportedException), StringComparison.Ordinal));
        Assert.DoesNotContain(log.Messages, line => line.Contains("offline-secret", StringComparison.Ordinal));
    }

    private sealed class LateAnswer(TaskCompletionSource disposed) : ChatResponse, IDisposable
    {
        public void Dispose() => disposed.TrySetResult();
    }

    /// <summary>A client that ignores its token loses the call too; what it returns later is released.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Client_that_ignores_its_token_does_not_hold_the_call(bool streaming, bool callerCancels)
    {
        var late = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<ChatResponseUpdate> Stream()
        {
            started.TrySetResult();
            try
            {
                await late.Task;
                yield return new ChatResponseUpdate(ChatRole.Assistant, "late");
            }
            finally
            {
                released.TrySetResult();
            }
        }

        var provider = new OwnProvider { Main = _ => { started.TrySetResult(); return late.Task; }, MainStream = streaming ? _ => Stream() : null };
        var (host, ai) = Host(provider, timeout: callerCancels ? 3 : 1);   // a cancelled caller waits for the exact cost, but not longer than the limit
        using var owned = host;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = AskAsync(ai, streaming, stop: stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        if (callerCancels)
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        }
        else
        {
            Assert.Equal("from the spare", (await call.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Text);
            Assert.Equal(LlmErrorKind.Timeout, ai.ModelStatuses().Single(s => s.Model == "a").LastErrorKind);
        }

        Assert.False(released.Task.IsCompleted);
        late.SetResult(new LateAnswer(released));
        await released.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
    }

    /// <summary>The limits of a round and of a single call end the wait for such a client too, long before the limit of the provider (10 minutes).</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Shorter_limits_hold_for_a_client_that_ignores_its_token(bool streaming, bool round)
    {
        var never = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<ChatResponseUpdate> Stream()
        {
            await never.Task;
            yield break;
        }

        var (host, ai) = Host(new OwnProvider { Main = _ => never.Task, MainStream = streaming ? _ => Stream() : null },
            configure: o => o.Tasks["default"].RoundTimeoutSeconds = round ? 1 : null);
        using var owned = host;
        var options = round ? null : new ChatOptions { AdditionalProperties = new() { [ZiarnoKeys.TimeoutSeconds] = 1 } };
        var chat = ai.Chat("default");

        var call = streaming
            ? chat.GetStreamingResponseAsync("Hi", options, Ct).ToChatResponseAsync(Ct)
            : chat.GetResponseAsync("Hi", options, Ct);
        await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(30), Ct));

        Assert.True(call.IsCompleted);
        Assert.Equal(LlmErrorKind.Timeout, ai.ModelStatuses().Single(s => s.Model == "a").LastErrorKind);
        Assert.Equal("from the spare", (await call).Text);
    }

    /// <summary>A client told to stop still sends what it has: the end of a finished answer is passed on, anything else only counts in the cost.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task What_comes_after_the_time_limit_counts_in_the_cost(bool round, bool finished)
    {
        async IAsyncEnumerable<ChatResponseUpdate> Stream([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "a");
            await Task.Delay(Timeout.Infinite, ct).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            if (round)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "b");   // the round gives the caller the update that has used up its time
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new() { InputTokenCount = 1_000, OutputTokenCount = 50 })])
            {
                FinishReason = finished ? ChatFinishReason.Stop : null,
            };
        }

        var (host, ai) = Host(new OwnProvider { MainStream = ct => Stream(ct) }, timeout: round ? null : 1,
            configure: o => o.Tasks["default"].RoundTimeoutSeconds = round ? 1 : null);
        using var owned = host;
        using var usage = UsageScope.Begin();

        var call = AskAsync(ai, streaming: true);
        if (finished)
        {
            Assert.Equal(round ? "ab" : "a", (await call).Text);
        }
        else
        {
            Assert.Equal(LlmErrorKind.Timeout, (await Assert.ThrowsAsync<LlmException>(() => call)).Kind);
        }

        var record = Assert.Single(usage.Records, r => r.Cost is not null);
        Assert.Equal((1_000L, 50L, 0.001_25m), (record.InputTokens, record.OutputTokens, record.Cost));
    }

    /// <summary>
    /// The first update comes only after the limit, or the client ends its stream quietly when it is told to stop, or its cleanup hangs: in each
    /// case the caller has nothing yet, so the spare model answers.
    /// </summary>
    [Theory]
    [InlineData("late", true)]
    [InlineData("quiet", true)]
    [InlineData("quiet", false)]
    [InlineData("hangs", true)]
    [InlineData("hangs", false)]
    public async Task Client_that_stops_badly_after_a_limit_does_not_pass_for_an_answer(string how, bool round)
    {
        var never = new TaskCompletionSource();
        async IAsyncEnumerable<ChatResponseUpdate> Stream([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                if (how != "quiet")
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, "cut");
                }
            }
            finally
            {
                if (how == "hangs") await never.Task;
            }
        }

        var (host, ai) = Host(new OwnProvider { MainStream = ct => Stream(ct) }, timeout: round ? null : 1,
            configure: o => o.Tasks["default"].RoundTimeoutSeconds = round ? 1 : null);
        using var owned = host;

        var answer = await AskAsync(ai, streaming: true).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal("from the spare", answer.Text);
        Assert.Equal(LlmErrorKind.Timeout, ai.ModelStatuses().Single(s => s.Model == "a").LastErrorKind);
    }

    /// <summary>A provider that reports its requests itself sends the same usage once more in an update that comes too late, and then a retry follows.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // only the output comes late
    public async Task Late_usage_that_the_provider_has_already_reported_counts_once(bool whole)
    {
        var attempt = 0;
        async IAsyncEnumerable<ChatResponseUpdate> Stream([EnumeratorCancellation] CancellationToken ct = default)
        {
            var first = Interlocked.Increment(ref attempt) == 1;
            var spent = new UsageDetails { InputTokenCount = first ? 100 : 20, OutputTokenCount = first ? 10 : 2 };
            if (first)
            {
                Pipeline.ProviderUsageProgress.BeginInvocation("main", "model-a")!.BeginHttp()
                    .Update(whole ? spent : new UsageDetails { InputTokenCount = 100 }, null, completed: false);
                spent = whole ? spent : new UsageDetails { OutputTokenCount = 10 };
                await Task.Delay(Timeout.Infinite, ct).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(spent)]) { FinishReason = first ? null : ChatFinishReason.Stop };
        }

        var (host, ai) = Host(new OwnProvider { MainStream = ct => Stream(ct) }, timeout: 1, configure: static o =>
        {
            o.Retry.MaxRetries = 1;
            o.Tasks["default"].Fallback = [];
        });
        using var owned = host;
        using var usage = UsageScope.Begin();

        await AskAsync(ai, streaming: true);

        Assert.Equal(2, attempt);
        var record = Assert.Single(usage.Records);
        Assert.Equal((120L, 12L), (record.InputTokens, record.OutputTokens));
    }

    /// <summary>A provider that reports only the input of its requests: the output is estimated from the whole text, no matter where the caller stops.</summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task Finished_answer_costs_the_same_when_the_caller_stops_at_its_end(int requests, bool usageInTheAnswer)
    {
        async IAsyncEnumerable<ChatResponseUpdate> Stream()
        {
            await Task.Yield();
            var invocation = Pipeline.ProviderUsageProgress.BeginInvocation("main", "model-a")!;
            for (var i = 1; i <= requests; i++)
            {
                invocation.BeginHttp().Update(new UsageDetails { InputTokenCount = 1_000 }, null, completed: true);
                yield return new ChatResponseUpdate(ChatRole.Assistant, new string('x', 4_000 / requests));
            }

            invocation.Return();
            yield return new ChatResponseUpdate(ChatRole.Assistant, usageInTheAnswer ? [new UsageContent(new() { InputTokenCount = 1_000 * requests })] : [])
            {
                FinishReason = ChatFinishReason.Stop,
            };
        }

        var (host, ai) = Host(new OwnProvider { MainStream = _ => Stream() });
        using var owned = host;
        var costs = new List<decimal>();
        foreach (var stops in new[] { false, true })
        {
            using var usage = UsageScope.Begin();
            await foreach (var update in ai.Chat("default").GetStreamingResponseAsync("Hi", cancellationToken: Ct))
            {
                if (stops && update.FinishReason is not null)
                {
                    break;
                }
            }

            costs.Add(Assert.Single(usage.Records).Cost!.Value);
        }

        var output = (costs[1] - 0.001m * requests) * 1_000_000m / 5m;
        Assert.InRange(output, 400m, 1_500m);   // 4000 letters in all the requests together; neither a half of them nor the reserved 2048 tokens
        if (usageInTheAnswer)
        {
            Assert.Equal(costs[0], costs[1]);
        }
    }

    /// <summary>The answer tells the output of both requests together, so nothing is estimated from its text.</summary>
    [Fact]
    public async Task Output_that_only_the_whole_answer_reports_is_not_estimated()
    {
        var provider = new OwnProvider
        {
            Main = static _ =>
            {
                var invocation = Pipeline.ProviderUsageProgress.BeginInvocation("main", "model-a")!;
                invocation.BeginHttp().Update(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 3 }, null, completed: true);
                invocation.BeginHttp().Update(new UsageDetails { InputTokenCount = 100 }, null, completed: true);
                invocation.Return();
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, new string('x', 400)))
                {
                    FinishReason = ChatFinishReason.Stop, Usage = new() { InputTokenCount = 200, OutputTokenCount = 5 },
                });
            },
        };
        var (host, ai) = Host(provider);
        using var owned = host;
        using var usage = UsageScope.Begin();

        await ai.Chat("default").GetResponseAsync("Hi", cancellationToken: Ct);

        var record = Assert.Single(usage.Records);
        Assert.Equal((200L, 5L, 0.000_225m), (record.InputTokens, record.OutputTokens, record.Cost));
    }

    /// <summary>The input that the second request gives as a total is as certain as a counter, so both stay below the long-context threshold.</summary>
    [Fact]
    public async Task Input_told_by_a_total_is_priced_for_its_own_request()
    {
        var provider = new OwnProvider
        {
            Main = _ =>
            {
                var invocation = Pipeline.ProviderUsageProgress.BeginInvocation("main", "model-a")!;
                invocation.BeginHttp().Update(new UsageDetails { InputTokenCount = 60_000 }, null, completed: true);
                invocation.BeginHttp().Update(new UsageDetails { OutputTokenCount = 1_000, TotalTokenCount = 61_000 }, null, completed: true);
                invocation.Return();
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "x"))
                {
                    FinishReason = ChatFinishReason.Stop, Usage = new() { InputTokenCount = 120_000 },
                });
            },
        };
        var (host, ai) = Host(provider, configure: static o => o.Models["a"].Pricing = new()
        {
            InputPerMillion = 1m, OutputPerMillion = 5m, LongContextThresholdTokens = 100_000, LongContextInputPerMillion = 2m, LongContextOutputPerMillion = 10m,
        });
        using var owned = host;
        using var usage = UsageScope.Begin();

        await ai.Chat("default").GetResponseAsync("Hi", cancellationToken: Ct);

        var record = Assert.Single(usage.Records);
        Assert.Equal((120_000L, 1_000L), (record.InputTokens, record.OutputTokens));
        Assert.Equal(0.125m, record.Cost);
    }

    /// <summary>The total tells the missing counter exactly, also when the caller stops at the last update.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Total_of_a_finished_answer_is_exact_also_when_the_caller_stops_at_its_end(bool stops)
    {
        static async IAsyncEnumerable<ChatResponseUpdate> Stream()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, new string('x', 400));
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new() { InputTokenCount = 100, TotalTokenCount = 110 })])
            {
                FinishReason = ChatFinishReason.Stop,
            };
        }

        var (host, ai) = Host(new OwnProvider { MainStream = static _ => Stream() });
        using var owned = host;
        using var usage = UsageScope.Begin();

        await foreach (var update in ai.Chat("default").GetStreamingResponseAsync("Hi", cancellationToken: Ct))
        {
            if (stops && update.FinishReason is not null)
            {
                break;
            }
        }

        Assert.Equal(0.000_15m, Assert.Single(usage.Records).Cost);
    }

    /// <summary>Two requests below the long-context threshold stay below it together, also when the provider does not count their output.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData(1_000L, null)]
    [InlineData(1_000L, 2_000L)]
    public async Task Requests_of_one_answer_are_priced_separately(long? output, long? second)
    {
        var provider = new OwnProvider
        {
            Main = _ =>
            {
                var invocation = Pipeline.ProviderUsageProgress.BeginInvocation("main", "model-a")!;
                invocation.BeginHttp().Update(new UsageDetails { InputTokenCount = 60_000, OutputTokenCount = output }, null, completed: true);
                invocation.BeginHttp().Update(new UsageDetails { InputTokenCount = 60_000, OutputTokenCount = second }, null, completed: true);
                invocation.Return();
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "x"))
                {
                    FinishReason = ChatFinishReason.Stop, Usage = new() { InputTokenCount = 120_000, OutputTokenCount = output is null ? null : 3_000 },
                });
            },
        };
        var (host, ai) = Host(provider, configure: static o => o.Models["a"].Pricing = new()
        {
            InputPerMillion = 1m, OutputPerMillion = 5m, LongContextThresholdTokens = 100_000, LongContextInputPerMillion = 2m, LongContextOutputPerMillion = 10m,
        });
        using var owned = host;

        var cost = (await ai.Chat("default").GetResponseAsync("Hi", cancellationToken: Ct)).GetCost()!.Value;

        if (output is null)
        {
            Assert.InRange(cost, 0.12m, 0.121m);   // the estimate of a one-letter answer
        }
        else
        {
            Assert.Equal(0.135m, cost);
        }
    }

    /// <summary>The limit is for the silence of the model: neither a long answer nor a slow reader uses it up.</summary>
    [Fact]
    public async Task Stream_may_last_longer_than_the_time_limit_of_the_provider()
    {
        static async IAsyncEnumerable<ChatResponseUpdate> Stream([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(250, ct);
                yield return new ChatResponseUpdate(ChatRole.Assistant, "x");
            }
        }

        var (host, ai) = Host(new OwnProvider { MainStream = static ct => Stream(ct) }, timeout: 2);
        using var owned = host;
        var text = "";

        await foreach (var update in ai.Chat("default").GetStreamingResponseAsync("Hi", cancellationToken: Ct))
        {
            if (text.Length == 0 && update.Text.Length > 0)
            {
                await Task.Delay(2_500, Ct);
            }

            text += update.Text;
        }

        Assert.Equal(new string('x', 10), text);
    }

    public static TheoryData<bool, long?, long?, long?, decimal, decimal> Counters()
    {
        TheoryData<bool, long?, long?, long?, decimal, decimal> data = [];
        foreach (var streaming in (bool[])[false, true])
        {
            // 1 USD and 5 USD per million; both texts have 4000 characters, so each is several hundred to a few thousand tokens.
            data.Add(streaming, null, null, null, 0.001m, 0.05m);
            data.Add(streaming, 1_000_000, null, null, 1.001m, 1.05m);
            data.Add(streaming, null, 1_000_000, null, 5.000_1m, 5.01m);
            data.Add(streaming, null, null, 1_000_000, 1m, 5m);          // only the total is known
            data.Add(streaming, 1_000, 5, null, 0.001_025m, 0.001_025m);   // reported counters stay exact
            data.Add(streaming, 0, 0, null, 0m, 0m);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Counters))]
    public async Task Usage_without_a_counter_is_completed_with_an_estimate(bool streaming, long? input, long? output, long? total, decimal from, decimal to)
    {
        var (host, ai) = Host(_ => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, new string('x', 4_000)))
        {
            FinishReason = ChatFinishReason.Stop,
            Usage = new() { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = total },
        }));
        using var owned = host;
        using var usage = UsageScope.Begin();

        var response = await AskAsync(ai, streaming, new string('y', 4_000));

        Assert.InRange(response.GetCost()!.Value, from, to);
        Assert.Equal(response.GetCost(), Assert.Single(usage.Records).Cost);
        Assert.Equal((input, output, total), (response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount, response.Usage?.TotalTokenCount));
    }

    [Fact]
    public async Task Stream_stopped_at_its_end_with_empty_usage_is_not_free_and_a_free_model_stays_free()
    {
        foreach (var price in (decimal[])[1m, 0m])
        {
            var provider = new OwnProvider
            {
                Main = static _ => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, new string('x', 4_000)))
                {
                    FinishReason = ChatFinishReason.Stop, Usage = new(),
                }),
            };
            var (host, ai) = Host(provider, configure: o => o.Models["a"].Pricing = new() { InputPerMillion = price, OutputPerMillion = price });
            using var owned = host;
            using var usage = UsageScope.Begin();
            var answer = await provider.Main(Ct);
            var left = answer.ToChatResponseUpdates().Length;   // every update of the provider, but not the end of the stream

            await foreach (var update in ai.Chat("default").GetStreamingResponseAsync(new string('y', 4_000), cancellationToken: Ct))
            {
                if (--left == 0)
                {
                    break;
                }
            }

            var record = Assert.Single(usage.Records);
            Assert.Equal("abandoned", record.Operation);
            Assert.True(record.OutputTokens > 100);
            Assert.Equal(price > 0m, record.Cost > 0m);
        }
    }

    /// <summary>Property names do not depend on case, also in an answer that is put together because the content filter blocked it.</summary>
    [Fact]
    public async Task Blocked_stream_with_property_names_that_differ_in_case_goes_to_the_fallback()
    {
        static async IAsyncEnumerable<ChatResponseUpdate> Stream()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, AdditionalProperties = new() { ["Request-Id"] = "1" } };
            yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.ContentFilter, AdditionalProperties = new() { ["request-id"] = "2" } };
        }

        var (host, ai) = Host(new OwnProvider { MainStream = static _ => Stream() }, configure: static o => o.Failover.OnContentFilter = true);
        using var owned = host;

        Assert.Equal("from the spare", (await AskAsync(ai, streaming: true)).Text);
    }

    [Fact]
    public async Task Answer_without_usage_costs_the_estimate_and_a_programming_error_is_not_hidden()
    {
        var (host, ai) = Host(_ => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, new string('x', 4_000)))));
        using (host)
        {
            var response = await ai.Chat("default").GetResponseAsync(new string('y', 4_000), cancellationToken: Ct);
            Assert.InRange(response.GetCost()!.Value, 0.000_5m, 0.05m);
        }

        var (broken, other) = Host(_ => throw new InvalidOperationException("a bug of the provider"));
        using (broken)
        {
            Assert.Equal("a bug of the provider", (await Assert.ThrowsAsync<InvalidOperationException>(() => other.Chat("default").GetResponseAsync("Hi", cancellationToken: Ct))).Message);
        }
    }

    private sealed class Http(Func<Task<HttpResponseMessage>> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return respond();
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The token server fails: parallel calls share one request and its error, and a token that still works is used until it expires.</summary>
    [Fact]
    public async Task Google_token_is_fetched_once_for_everybody_and_survives_a_failed_refresh()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ziarno-adc-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, """{"type":"authorized_user","client_id":"id","client_secret":"offline-fixture","refresh_token":"offline-fixture"}""", Ct);
        try
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fail = true;
            using var http = new Http(async () =>
            {
                await gate.Task;
                return fail
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"token-1","expires_in":3600}""") };
            });
            var clock = new Clock();
            var tokens = new GoogleAccessTokens(http, clock);

            var calls = Enumerable.Range(0, 20).Select(_ => Assert.ThrowsAsync<LlmException>(() => tokens.GetTokenAsync(file, Ct))).ToList();
            await Task.Delay(50, Ct);
            gate.SetResult();
            var errors = await Task.WhenAll(calls);
            Assert.All(errors, error => Assert.True(error.IsTransient));
            Assert.Equal(20, errors.Distinct().Count());   // the pipeline writes to the exception, so each caller has its own
            Assert.Equal(1, http.Requests);

            fail = false;
            Assert.Equal("token-1", await tokens.GetTokenAsync(file, Ct));
            fail = true;
            clock.Now += TimeSpan.FromMinutes(57);   // time to refresh, but the token is valid for three more minutes
            Assert.Equal("token-1", await tokens.GetTokenAsync(file, Ct));
            var asked = http.Requests;
            Assert.Equal("token-1", await tokens.GetTokenAsync(file, Ct));
            Assert.Equal(asked, http.Requests);   // the next attempt comes after a pause
            clock.Now += TimeSpan.FromMinutes(4);
            await Assert.ThrowsAsync<LlmException>(() => tokens.GetTokenAsync(file, Ct));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("https://proxy.example/v1beta", false)]
    public void Voice_through_a_proxy_of_the_Gemini_API_needs_its_own_address(string? endpoint, bool allowed)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["gemini"] = new() { Type = "GeminiApi", ApiKey = "offline-fixture", Endpoint = endpoint };
            o.Models["live"] = new() { Provider = "gemini", Model = "gemini-3.1-flash-live-preview" };
            o.Realtime.Tasks["voice"] = new() { Model = "live" };
        }).AddGoogle();
        using var host = services.BuildServiceProvider();

        if (allowed)
        {
            Assert.NotNull(host.GetRequiredService<IZiarno>().Realtime("voice"));
        }
        else
        {
            Assert.Contains("LiveEndpoint", Assert.ThrowsAny<Exception>(() => host.GetRequiredService<IZiarno>().Realtime("voice")).ToString(), StringComparison.Ordinal);
        }
    }
}

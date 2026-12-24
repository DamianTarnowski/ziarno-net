using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Budgets;
using Ziarno.Pipeline;

namespace Ziarno.Tests;

/// <summary>
/// Hedging cost without models: hedging is configured per task and applies only to small input, and a cancelled call (the loser of
/// the race, or the caller giving up) settles the input estimate in the budget instead of zero. Checked on the real Anthropic client
/// and a local server that accepts the connection and stays silent.
/// </summary>
public sealed class HedgingCostTests
{
    private static readonly string[] Types = ["AzureOpenAI", "OpenAI", "Ollama"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Per_task_hedging_overrides_the_global_setting()
    {
        var options = CatalogTests.Config();
        options.Failover.HedgeAfterSeconds = 8;
        options.Tasks["ocr"].HedgeAfterSeconds = 0;
        options.Tasks["czat"] = new() { Model = "sol", Fallback = ["stary"], HedgeAfterSeconds = 2.5 };

        var catalog = ZiarnoCatalog.Build(options, Types);

        Assert.Equal(8, catalog.GetTask("default").HedgeAfterSeconds);
        Assert.Null(catalog.GetTask("ocr").HedgeAfterSeconds);
        Assert.Equal(2.5, catalog.GetTask("czat").HedgeAfterSeconds);

        options.Failover.HedgeAfterSeconds = null;
        Assert.Null(ZiarnoCatalog.Build(options, Types).GetTask("default").HedgeAfterSeconds); // off by default
        options.Tasks["czat"].HedgeAfterSeconds = -1;
        Assert.Contains("HedgeAfterSeconds must not be negative",
            Assert.Throws<InvalidOperationException>(() => ZiarnoCatalog.Build(options, Types)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Hedging_only_for_small_input_without_files_by_address()
    {
        List<ChatMessage> small = [new(ChatRole.User, "Ile mam niezapłaconych faktur?")];
        // about 59 thousand characters of Polish text, about 22 thousand tokens in the GPT estimate
        List<ChatMessage> document = [new(ChatRole.User, string.Concat(Enumerable.Repeat("Faktura VAT nr 12/2026 za usługi księgowe w październiku. ", 1000)))];
        List<ChatMessage> photo = [new(ChatRole.User, [new TextContent("Co jest na zdjęciu?"), new DataContent(new byte[200_000], "image/jpeg")])];
        List<ChatMessage> uri = [new(ChatRole.User, [new TextContent("Odczytaj fakturę."), new UriContent("gs://faktury/fv-11.pdf", "application/pdf")])];
        List<ChatMessage> hosted = [new(ChatRole.User, [new TextContent("Odczytaj fakturę."), new HostedFileContent("file-123")])];

        var gpt = new Ziarno.Tokens.TokenEstimator(Ziarno.Tokens.TokenProfile.OpenAI, tokenizer: null);
        Assert.True(FallbackChatClient.Hedges(small, null, 16_000, gpt));
        Assert.True(FallbackChatClient.Hedges(photo, null, 16_000, gpt)); // an image is a constant of about 1600 tokens
        Assert.False(FallbackChatClient.Hedges(document, null, 16_000, gpt));
        Assert.True(FallbackChatClient.Hedges(document, null, 0, gpt)); // 0: no limit
        Assert.False(FallbackChatClient.Hedges(uri, null, 16_000, gpt));
        Assert.False(FallbackChatClient.Hedges(hosted, null, 16_000, gpt));

        // The same document in English has about half as many tokens as in Polish; the hedging limit counts tokens, not characters.
        List<ChatMessage> english = [new(ChatRole.User, string.Concat(Enumerable.Repeat("The invoice for accounting services in October was paid. ", 1000)))];
        Assert.True(FallbackChatClient.Hedges(english, null, 16_000, gpt));
    }

    [Fact]
    public async Task Cancelled_call_settles_the_input_estimate_not_zero()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        List<Socket> held = [];
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    var socket = await silent.AcceptSocketAsync(Ct);
                    lock (held)
                    {
                        held.Add(socket);
                    }
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
                {
                    return;
                }
            }
        }, Ct);

        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["zawieszony"] = new()
            {
                Type = "Anthropic", Endpoint = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/", ApiKey = "nieistotny", TimeoutSeconds = 60,
            };
            o.Models["wiszacy"] = new()
            {
                Provider = "zawieszony", Model = "claude-haiku-5-5", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m },
            };
            o.Tasks["default"] = new() { Model = "wiszacy" };
            o.Retry.MaxRetries = 0;
        }).AddAnthropic();
        services.AddSingleton<ILlmBudget>(budget);
        await using var host = services.BuildServiceProvider();
        var chat = host.GetRequiredService<IZiarno>().Chat();

        using var payer = LlmBudget.For(new BudgetSubject("firma-a"));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat.GetResponseAsync(new string('a', 30_000), cancellationToken: cancel.Token));

        // Claude counter: 30 thousand ASCII letters × 0.2001 + request and message overhead of 9 = 6012 tokens × 1 USD per million.
        // The provider received the request, so the cost is not zero.
        Assert.Equal(0.006012m, budget.Spent("firma-a").Today);
        silent.Stop();
        lock (held)
        {
            held.ForEach(s => s.Dispose());
        }
    }

    /// <summary>The caller gives up during a race: an attempt that still manages to answer was paid for, so it has a record like a loser of the race.</summary>
    [Fact]
    public async Task Attempt_that_answers_after_the_caller_gave_up_has_a_usage_record()
    {
        var provider = new DeafProvider();
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = new() { Type = "Deaf" };
            o.Models["a"] = new() { Provider = "p", Model = "a", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Models["b"] = new() { Provider = "p", Model = "b", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "a", Fallback = ["b"], HedgeAfterSeconds = 0.01 };
        });
        services.AddSingleton<Ziarno.Providers.IZiarnoProvider>(provider);
        services.AddSingleton<ILlmBudget>(budget);
        await using var host = services.BuildServiceProvider();
        using var payer = LlmBudget.For(new BudgetSubject("company-a"));
        using var scope = UsageScope.Begin();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = host.GetRequiredService<IZiarno>().Chat().GetResponseAsync("question", cancellationToken: cancel.Token);
        await provider.BothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        provider.Answer.SetResult();

        for (var i = 0; i < 200 && !scope.Records.Any(r => r.Model == "b"); i++)
        {
            await Task.Delay(20, Ct);
        }

        var late = Assert.Single(scope.Records, r => r.Model == "b");
        Assert.Equal(("abandoned", "company-a", 10L, 2L), (late.Operation, late.Tenant, late.InputTokens, late.OutputTokens));
        Assert.Equal(scope.Records.Sum(r => r.Cost ?? 0), budget.Spent("company-a").Today);   // with the estimate of the cancelled "a"
    }

    /// <summary>A cancelled call needs a moment to close its connection. The cost of the call and the budget must not miss it.</summary>
    [Fact]
    public async Task Stream_cost_includes_a_loser_that_closes_after_the_winner_has_finished()
    {
        var (host, budget) = SlowHost(hedgeAfter: 0.01);
        await using var _ = host;
        using var payer = LlmBudget.For(new BudgetSubject("company-a"));
        using var scope = UsageScope.Begin();

        var response = await host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("question", cancellationToken: Ct).ToChatResponseAsync(Ct);

        Assert.Equal("fast", response.Text);
        Assert.Equal(["a", "b"], scope.Records.Select(r => r.Model).Order());
        Assert.Equal(scope.Records.Sum(r => r.Cost ?? 0), response.GetCost());
        Assert.Equal(response.GetCost(), budget.Spent("company-a").Today);
    }

    /// <summary>The response does not wait long for an attempt that closes slowly, and its cost is then unknown, not the winner's cost alone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cost_is_unknown_while_a_cancelled_attempt_is_still_closing(bool streaming)
    {
        var (host, budget) = SlowHost(hedgeAfter: 0.01, closing: TimeSpan.FromSeconds(1.5));
        await using var _ = host;
        using var payer = LlmBudget.For(new BudgetSubject("company-a"));
        using var scope = UsageScope.Begin();
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var response = streaming
            ? await chat.GetStreamingResponseAsync("question", cancellationToken: Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync("question", cancellationToken: Ct);

        Assert.Equal(("fast", "b"), (response.Text, response.GetModelAlias()));
        Assert.Null(response.GetCost());
        for (var i = 0; i < 100 && scope.Records.Count < 2; i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.Equal(["a", "b"], scope.Records.Select(r => r.Model).Order());   // the record and the budget get it a moment later
        Assert.Equal(scope.TotalCost, budget.Spent("company-a").Today);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Caller_who_gives_up_before_the_hedge_gets_the_exception_with_the_budget_settled(bool streaming)
    {
        var (host, budget) = SlowHost(hedgeAfter: 30);
        await using var _ = host;
        using var payer = LlmBudget.For(new BudgetSubject("company-a"));
        using var scope = UsageScope.Begin();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var call = streaming
            ? chat.GetStreamingResponseAsync("question", cancellationToken: cancel.Token).ToChatResponseAsync(Ct)
            : chat.GetResponseAsync("question", cancellationToken: cancel.Token);
        // Not after a fixed time: a call cancelled before it reaches the provider costs nothing and has no record.
        await host.GetServices<Ziarno.Providers.IZiarnoProvider>().OfType<SlowToCloseProvider>().Single().Started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        var record = Assert.Single(scope.Records);
        Assert.Equal(("abandoned", "a"), (record.Operation, record.Model));
        Assert.True(record.Cost > 0);
        Assert.Equal(record.Cost, budget.Spent("company-a").Today);
    }

    private static (ServiceProvider Host, InMemoryLlmBudget Budget) SlowHost(double hedgeAfter, TimeSpan? closing = null)
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 1m));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["p"] = new() { Type = "Slow" };
            o.Models["a"] = new() { Provider = "p", Model = "a", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Models["b"] = new() { Provider = "p", Model = "b", Pricing = new() { InputPerMillion = 1m, OutputPerMillion = 5m } };
            o.Tasks["default"] = new() { Model = "a", Fallback = ["b"], HedgeAfterSeconds = hedgeAfter };
        });
        services.AddSingleton<Ziarno.Providers.IZiarnoProvider>(new SlowToCloseProvider(closing ?? TimeSpan.FromMilliseconds(200)));
        services.AddSingleton<ILlmBudget>(budget);
        return (services.BuildServiceProvider(), budget);
    }

    /// <summary>Plumbing only: model "a" stays silent and needs a moment to close after a cancellation, "b" answers at once with a fixed usage.</summary>
    private sealed class SlowToCloseProvider(TimeSpan closing) : Ziarno.Providers.IZiarnoProvider, IChatClient
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyCollection<string> Types => ["Slow"];
        public IChatClient CreateChatClient(Ziarno.Providers.ProviderContext context) => this;

        private async Task WaitAsync(ChatOptions? options, CancellationToken cancellationToken)
        {
            if (options?.ModelId != "a") return;
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                await Task.Delay(closing, CancellationToken.None);
            }
        }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await WaitAsync(options, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "fast")) { Usage = new() { InputTokenCount = 10, OutputTokenCount = 2 } };
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await WaitAsync(options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "fast");
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new() { InputTokenCount = 10, OutputTokenCount = 2 })]) { FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>Plumbing only: model "a" waits until it is cancelled, "b" ignores cancellation and returns a fixed usage when released.</summary>
    private sealed class DeafProvider : Ziarno.Providers.IZiarnoProvider, IChatClient
    {
        private int _started;

        public TaskCompletionSource BothStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyCollection<string> Types => ["Deaf"];
        public IChatClient CreateChatClient(Ziarno.Providers.ProviderContext context) => this;

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _started) == 2)
            {
                BothStarted.SetResult();
            }

            await Answer.Task.WaitAsync(options?.ModelId == "a" ? cancellationToken : CancellationToken.None);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "late")) { Usage = new() { InputTokenCount = 10, OutputTokenCount = 2 } };
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

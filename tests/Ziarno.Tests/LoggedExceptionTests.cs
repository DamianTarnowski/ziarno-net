using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Activities;
using Ziarno.Audit;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Testing;
using Ziarno.Tools;

#pragma warning disable ZIARNO008, ZIARNO026 // The switch and the audit journal are experimental.

namespace Ziarno.Tests;

/// <summary>
/// Exceptions of application callbacks in ordinary logs: the type, a safe code and the stack trace stay, the message does not,
/// because callbacks quote the content they work on.
/// </summary>
public sealed class LoggedExceptionTests
{
    private const string Secret = "PESEL 44051401359";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReadPrivateRow() => throw new FormatException(Secret);

    private static Exception Thrown()
    {
        try
        {
            ReadPrivateRow();
        }
        catch (FormatException inner)
        {
            try
            {
                throw new InvalidOperationException("Row: " + Secret, new HttpRequestException(Secret, inner, HttpStatusCode.BadGateway)) { Data = { ["row"] = Secret } };
            }
            catch (InvalidOperationException outer)
            {
                return outer;
            }
        }

        throw new InvalidOperationException("Unreachable.");
    }

    [Fact]
    public void Type_code_and_stack_stay_and_messages_do_not()
    {
        var logged = LoggedException.From(Thrown());
        var text = logged.ToString();

        Assert.DoesNotContain("44051401359", text, StringComparison.Ordinal);
        Assert.Empty(logged.Data);
        Assert.Contains("System.InvalidOperationException", text, StringComparison.Ordinal);
        Assert.Contains("System.Net.Http.HttpRequestException (502)", text, StringComparison.Ordinal);
        Assert.Contains("System.FormatException", text, StringComparison.Ordinal);
        Assert.Contains(nameof(ReadPrivateRow), text, StringComparison.Ordinal);
        Assert.Same(logged, LoggedException.From(logged));
    }

    [Fact]
    public void A_provider_error_keeps_its_kind_and_message()
    {
        var logged = LoggedException.From(new LlmException(LlmErrorKind.RateLimited, "a (model): 429."));

        Assert.Contains("RateLimited, a (model): 429.", logged.Message, StringComparison.Ordinal);
    }

    private sealed class BrokenAudit : IToolAuditSink
    {
        public ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken) => throw Thrown();
    }

    private sealed class BrokenGuard : IInjectionGuard
    {
        public Task<double> CheckAsync(string content, CancellationToken cancellationToken = default) => throw Thrown();
    }

    [Theory]
    [InlineData(GuardFailureMode.Allow)]
    [InlineData(GuardFailureMode.Suspicious)]
    public async Task Audit_guard_and_policy_callbacks_do_not_put_their_messages_in_logs(GuardFailureMode mode)
    {
        var logs = new Sink();
        var logger = logs.CreateLogger("tools");
        var box = new Toolbox { Guard = new BrokenGuard(), GuardFailure = mode }
            .Read(AIFunctionFactory.Create(() => "row", "read"))
            .Write(AIFunctionFactory.Create(() => "ok", "write"));
        var tools = box.For(new ToolContext("t1") { WritePolicyVerifierAsync = (_, _) => throw Thrown(), WritePolicyVersion = "v1" }, new BrokenAudit(), logger);

        foreach (var tool in tools.OfType<AIFunction>())
        {
            await tool.InvokeAsync(new(), Ct);
        }

        Assert.True(logs.Entries.Count >= 3);
        logs.AssertPrivate();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failing_tool_in_the_loop_does_not_put_its_message_in_logs(bool streaming)
    {
        var logs = new Sink();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
        using var loop = new ToolLoopChatClient(new ToolRoundChatClient(new Recorded(), factory.CreateLogger("round")),
            new ToolLoopSettings("default", 5, null, false), factory, null);
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(string (string litera) => throw Thrown(), "otworz_skrzynke")] };

        var response = streaming
            ? await loop.GetStreamingResponseAsync("Open box B.", options, Ct).ToChatResponseAsync(Ct)
            : await loop.GetResponseAsync("Open box B.", options, Ct);

        logs.AssertPrivate();

        // The application still gets the whole exception with the result.
        var result = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.Contains(Secret, result.Exception!.Message, StringComparison.Ordinal);
    }

    private sealed class BrokenAccounting : ILlmUsageSink, ILlmBudget, IAiSwitchGate, IAsyncDisposable
    {
        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken) => throw Thrown();

        public ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken) => new(new BudgetReservation(request, new object()));

        public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken) => throw Thrown();

        public ValueTask<IAsyncDisposable?> TryEnterAsync(AiSwitchScope target, CancellationToken cancellationToken = default) => new(this);

        public ValueTask DisposeAsync() => throw Thrown();
    }

    [Fact]
    public async Task Usage_sinks_budgets_and_admissions_do_not_put_their_messages_in_logs()
    {
        var logs = new Sink();
        var broken = new BrokenAccounting();
        await using var server = new FaultyProvider(ChatUsageFixture.Reply(streaming: false));
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
        services.AddZiarno(options =>
        {
            options.Providers["p"] = new() { Type = "OpenAI", ApiKey = "offline-fixture", Endpoint = server.Url + "v1" };
            options.Models["model"] = new() { Provider = "p", Model = "gpt-6-luna", Pricing = ChatUsageFixture.Pricing() };
            options.Tasks["default"] = new() { Model = "model" };
        }).AddOpenAI();
        services.AddSingleton<ILlmUsageSink>(broken);
        services.AddSingleton<ILlmBudget>(broken);
        services.AddSingleton<IAiSwitchGate>(broken);
        await using var host = services.BuildServiceProvider();
        using var payer = new ZiarnoContext("company", "user").Use();
        using var actor = new AiAuditContext("company", "user") { Role = "buyer", Team = "purchasing" }.Use();
        using var operation = AiOperationScope.Begin("analysis");
        using var scope = new AiSwitchScope("company", "offers", "analysis", Role: "buyer", Team: "purchasing", Category: "file").Use();

        await ChatUsageFixture.Call(host, streaming: false);

        Assert.Equal(3, logs.Entries.Count(e => e.Exception is not null));   // the admission, the settlement and the sink
        logs.AssertPrivate();
    }

    /// <summary>A recorded call, then a recorded text.</summary>
    private sealed class Recorded : IChatClient
    {
        private int _calls;

        private ChatResponse Next()
        {
            var file = _calls++ == 0 ? "gemini-function-call.json" : "gemini-text-after-limit.json";
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)));
            return GeminiParser.Parse(document.RootElement, "gemini", "gemini-3.8-flash");
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Next());

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in Next().ToChatResponseUpdates())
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

    private sealed class Sink : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(string Text, Exception? Exception)> Entries { get; } = new();

        /// <summary>At least one entry has an exception, every one of them can be traced to its source, and none quotes the message.</summary>
        public void AssertPrivate()
        {
            Assert.DoesNotContain(Entries, e => (e.Text + e.Exception).Contains("44051401359", StringComparison.Ordinal));
            var errors = Entries.Where(e => e.Exception is not null).ToList();
            Assert.NotEmpty(errors);
            Assert.All(errors, e => Assert.Contains(nameof(ReadPrivateRow), e.Exception!.ToString(), StringComparison.Ordinal));
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((formatter(state, exception), exception));

        public void Dispose()
        {
        }
    }
}

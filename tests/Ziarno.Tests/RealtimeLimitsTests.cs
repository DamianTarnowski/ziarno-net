using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Budgets;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Limits, accounting and tool execution of a voice session on a provider object that only passes on the messages the test gives it.
/// No model behavior is simulated here: the messages carry usage and calls, and the subject is what Ziarno does with them.
/// </summary>
public sealed class RealtimeLimitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly BudgetSubject Payer = new("tenant-1", "user-1");

    [Fact]
    public async Task Session_closed_while_a_usage_sink_is_busy_still_charges_the_response()
    {
        var provider = new ChannelProvider();
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var sink = new BlockingSink();
        await using var host = Host(provider, services: s =>
        {
            s.AddSingleton<ILlmBudget>(budget);
            s.AddSingleton<ILlmUsageSink>(sink);
        });
        using var payer = LlmBudget.For(Payer);
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        provider.Emit(ResponseDone(outputTokens: 1000));
        var reading = Task.Run(() => ReadAsync(session), Ct);
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        await session.DisposeAsync();
        sink.Release.SetResult();
        await reading.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal(0.01m, Assert.Single(sink.Records).Cost);
        Assert.Equal(0.01m, budget.Spent(Payer.Tenant).Today);
    }

    [Fact]
    public async Task Cost_limit_closes_the_provider_before_the_consumer_gets_the_message()
    {
        var provider = new ChannelProvider();
        await using var host = Host(provider, o => o.Realtime.Tasks["voice"].MaxSessionCost = 0.005m);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        provider.Emit(ResponseDone(outputTokens: 1000));

        await using var reader = session.GetStreamingResponseAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await reader.MoveNextAsync());

        // The consumer has the message and does not ask for the next one.
        Assert.Equal(RealtimeServerMessageType.ResponseDone, reader.Current.Type);
        Assert.Equal(1, provider.Closed);

        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(RealtimeEndReason.MaxCost, Assert.IsType<RealtimeSessionEndedMessage>(reader.Current).Reason);
        Assert.False(await reader.MoveNextAsync());
        Assert.Equal(1, provider.Closed);
    }

    [Fact]
    public async Task Time_limit_closes_the_provider_when_nobody_reads_and_a_later_reader_gets_the_reason()
    {
        var provider = new ChannelProvider();
        await using var host = Host(provider, o => o.Realtime.Tasks["voice"].MaxSessionSeconds = 1);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        await provider.ClosedSignal.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var ended = Assert.IsType<RealtimeSessionEndedMessage>(Assert.Single(await ReadAsync(session)));
        Assert.Equal(RealtimeEndReason.MaxDuration, ended.Reason);
    }

    [Fact]
    public async Task Time_limit_during_a_read_ends_with_the_reason()
    {
        var provider = new ChannelProvider();
        await using var host = Host(provider, o => o.Realtime.Tasks["voice"].MaxSessionSeconds = 1);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        var messages = await ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal(RealtimeEndReason.MaxDuration, Assert.IsType<RealtimeSessionEndedMessage>(Assert.Single(messages)).Reason);
        Assert.Equal(1, provider.Closed);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Time_limit_is_reported_after_the_provider_session_is_closed(bool reading)
    {
        // Closing the side channel of a browser call also hangs the call up; an application that stops at the end of the session must not cut it off.
        var provider = new ChannelProvider { Closing = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = Host(provider, o => o.Realtime.Tasks["voice"].MaxSessionSeconds = 1);
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        var read = reading ? ReadAsync(session) : null;
        await provider.ClosedSignal.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var finished = read ?? session.DisposeAsync().AsTask();
        await Task.WhenAny(finished, Task.Delay(200, Ct));

        Assert.False(finished.IsCompleted);
        provider.Closing.SetResult();
        await finished.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await session.DisposeAsync();
    }

    [Fact]
    public void Time_limits_that_a_timer_cannot_hold_stop_startup()
    {
        using var host = Host(new ChannelProvider(), o =>
        {
            o.Realtime.ConnectTimeoutSeconds = int.MaxValue;
            o.Realtime.MaxSessionSeconds = int.MaxValue;
            o.Realtime.Tasks["voice"].MaxSessionSeconds = int.MaxValue;
        });

        var error = Assert.Throws<OptionsValidationException>(() => host.GetRequiredService<IOptions<ZiarnoOptions>>().Value);

        Assert.Contains(error.Failures, f => f.Contains("Realtime:ConnectTimeoutSeconds", StringComparison.Ordinal));
        Assert.Contains(error.Failures, f => f.Contains("Realtime:MaxSessionSeconds", StringComparison.Ordinal));
        Assert.Contains(error.Failures, f => f.Contains("voice: MaxSessionSeconds", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tools_switched_off_do_not_run_at_the_start_or_after_a_session_update()
    {
        var provider = new ChannelProvider();
        await using var host = Host(provider);
        var runs = 0;
        var tool = AIFunctionFactory.Create(() => ++runs, "count", "Counts.");
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [tool], ToolMode = ChatToolMode.None }, Ct);
        await using var reader = session.GetStreamingResponseAsync(Ct).GetAsyncEnumerator(Ct);

        Assert.NotEqual("1", await CallAsync(provider, reader, "call-1"));
        Assert.Equal(0, runs);

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { ToolMode = ChatToolMode.Auto }), Ct);
        Assert.Equal("1", await CallAsync(provider, reader, "call-2"));

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { ToolMode = ChatToolMode.None }), Ct);
        Assert.NotEqual("1", await CallAsync(provider, reader, "call-3"));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Only_the_required_function_runs_until_a_session_update_allows_the_others()
    {
        var provider = new ChannelProvider();
        await using var host = Host(provider);
        int count = 0, close = 0;
        AITool[] tools = [AIFunctionFactory.Create(() => ++count, "count", "Counts."), AIFunctionFactory.Create(() => ++close, "close", "Closes.")];
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = tools, ToolMode = ChatToolMode.RequireSpecific("count") }, Ct);
        await using var reader = session.GetStreamingResponseAsync(Ct).GetAsyncEnumerator(Ct);

        Assert.Contains("count", await CallAsync(provider, reader, "call-1", name: "close"), StringComparison.Ordinal);   // the refusal names the allowed one
        Assert.Equal(0, close);
        Assert.Equal("1", await CallAsync(provider, reader, "call-2"));

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { ToolMode = ChatToolMode.RequireAny }), Ct);
        Assert.Equal("1", await CallAsync(provider, reader, "call-3", name: "close"));

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { ToolMode = ChatToolMode.RequireSpecific("close") }), Ct);
        Assert.NotEqual("2", await CallAsync(provider, reader, "call-4"));
        Assert.Equal(1, count);
        Assert.Equal(1, close);
    }

    [Fact]
    public async Task Response_with_a_tool_mode_that_the_session_does_not_allow_is_refused()
    {
        var provider = new ChannelProvider();
        await using var host = Host(provider);
        AITool[] tools = [AIFunctionFactory.Create(() => 1, "count", "Counts."), AIFunctionFactory.Create(() => 1, "close", "Closes.")];
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = tools, ToolMode = ChatToolMode.None }, Ct);
        Task Ask(ChatToolMode? mode) => session.SendAsync(new CreateResponseRealtimeClientMessage { ToolMode = mode }, Ct);
        async Task RefusedAsync(ChatToolMode mode) => Assert.Contains("ToolMode", (await Assert.ThrowsAsync<InvalidOperationException>(() => Ask(mode))).Message, StringComparison.Ordinal);

        await RefusedAsync(ChatToolMode.Auto);
        await RefusedAsync(ChatToolMode.RequireSpecific("count"));
        await Ask(ChatToolMode.None);
        await Ask(null);

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { ToolMode = ChatToolMode.RequireSpecific("count") }), Ct);
        await RefusedAsync(ChatToolMode.Auto);
        await RefusedAsync(ChatToolMode.RequireAny);
        await RefusedAsync(ChatToolMode.RequireSpecific("close"));
        await Ask(ChatToolMode.RequireSpecific("count"));
        await Ask(ChatToolMode.None);

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { ToolMode = ChatToolMode.Auto }), Ct);
        await Ask(ChatToolMode.RequireSpecific("close"));
        Assert.Equal(5, provider.Sent.OfType<CreateResponseRealtimeClientMessage>().Count());
    }

    [Fact]
    public async Task Session_closed_while_the_record_is_being_built_still_charges_the_response()
    {
        var provider = new ChannelProvider();
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        var time = new HookedTime();
        await using var host = Host(provider, services: s =>
        {
            s.AddSingleton<ILlmBudget>(budget);
            s.AddSingleton<TimeProvider>(time);
        });
        using var payer = LlmBudget.For(Payer);
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        // The record of a response reads the clock before the reservation is settled; the application closes the session at that moment.
        time.OnRead = () => session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        provider.Emit(ResponseDone(outputTokens: 1000));
        await ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Null(time.OnRead);
        Assert.Equal(1, provider.Closed);
        Assert.Equal(0.01m, budget.Spent(Payer.Tenant).Today);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Session_closed_without_a_response_frees_its_reservation(bool reading)
    {
        var provider = new ChannelProvider();
        var budget = new ChatUsageBudget();
        await using var host = Host(provider, services: s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        var reader = reading ? ReadAsync(session) : Task.CompletedTask;

        await session.DisposeAsync();
        await reader.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal([0m], budget.Settled);
    }

    private sealed class HookedTime : TimeProvider
    {
        public Action? OnRead { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            if (OnRead is { } hook)
            {
                OnRead = null;
                hook();
            }

            return base.GetUtcNow();
        }
    }

    [Fact]
    public async Task Call_from_a_response_cut_off_by_the_output_limit_does_not_run()
    {
        var provider = new ChannelProvider();
        await using var host = Host(provider);
        var runs = 0;
        var tool = AIFunctionFactory.Create(() => ++runs, "count", "Counts.");
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [tool] }, Ct);
        await using var reader = session.GetStreamingResponseAsync(Ct).GetAsyncEnumerator(Ct);

        var result = await CallAsync(provider, reader, "call-1", new LlmException(LlmErrorKind.OutputTruncated, "cut off", "fake", "voice-model"));

        Assert.Equal(0, runs);
        Assert.Contains(ZiarnoTexts.Polish ? "ucięta" : "cut off", result, StringComparison.Ordinal);
    }

    /// <summary>Emits a tool call and a message after it (the loop answers the call before it reads on), and returns the result sent back.</summary>
    private static async Task<string?> CallAsync(ChannelProvider provider, IAsyncEnumerator<RealtimeServerMessage> reader, string callId, Exception? error = null, string name = "count")
    {
        provider.Emit(new ResponseOutputItemRealtimeServerMessage(RealtimeServerMessageType.ResponseOutputItemDone)
        {
            Item = new RealtimeConversationItem([new FunctionCallContent(callId, name, new Dictionary<string, object?>()) { Exception = error }]),
        });
        provider.Emit(new RealtimeServerMessage { Type = new RealtimeServerMessageType("test.after") });
        while (await reader.MoveNextAsync() && reader.Current.Type != new RealtimeServerMessageType("test.after"))
        {
        }

        return provider.Sent.OfType<CreateConversationItemRealtimeClientMessage>()
            .SelectMany(m => m.Item.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == callId).Result?.ToString();
    }

    private static ResponseCreatedRealtimeServerMessage ResponseDone(long outputTokens) => new(RealtimeServerMessageType.ResponseDone)
    {
        Status = "completed",
        Usage = new UsageDetails { InputTokenCount = 0, OutputTokenCount = outputTokens },
    };

    private static async Task<List<RealtimeServerMessage>> ReadAsync(IRealtimeClientSession session)
    {
        var messages = new List<RealtimeServerMessage>();
        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            messages.Add(message);
        }

        return messages;
    }

    private static ServiceProvider Host(ChannelProvider provider, Action<ZiarnoOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        var collection = new ServiceCollection();
        services?.Invoke(collection);
        collection.AddSingleton<IZiarnoProvider>(provider);
        collection.AddZiarno(o =>
        {
            o.Providers["fake"] = new() { Type = ChannelProvider.Type, ApiKey = "k" };
            o.Models["rt"] = new() { Provider = "fake", Model = "voice-model", Pricing = new ModelPricing { OutputPerMillion = 10m, AudioInputPerMillion = 10m, AudioOutputPerMillion = 10m } };
            o.Realtime.Tasks["voice"] = new() { Model = "rt" };
            configure?.Invoke(o);
        });
        return collection.BuildServiceProvider();
    }

    private sealed class BlockingSink : ILlmUsageSink
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<LlmUsageRecord> Records { get; } = new();

        public async ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task;
            Records.Enqueue(record);
        }
    }

    /// <summary>A session that passes on the messages emitted by the test; like the real ones, it takes over the options of a session update.</summary>
    private sealed class ChannelProvider : IZiarnoProvider, IRealtimeClient, IRealtimeClientSession
    {
        public const string Type = "Channel";

        private readonly Channel<RealtimeServerMessage> _messages = Channel.CreateUnbounded<RealtimeServerMessage>();
        private int _closed;

        public ConcurrentQueue<RealtimeClientMessage> Sent { get; } = new();

        public int Closed => _closed;

        /// <summary>When set, closing the session takes until the test completes it.</summary>
        public TaskCompletionSource? Closing { get; init; }

        public TaskCompletionSource ClosedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        IReadOnlyCollection<string> IZiarnoProvider.Types => [Type];

        public RealtimeSessionOptions? Options { get; private set; }

        public void Emit(RealtimeServerMessage message) => Assert.True(_messages.Writer.TryWrite(message));

        public IChatClient CreateChatClient(ProviderContext context) => throw new NotSupportedException();

        public bool SupportsRealtime(ProviderOptions options) => true;

        public IRealtimeClient CreateRealtimeClient(ProviderContext context) => this;

        public Task<IRealtimeClientSession> CreateSessionAsync(RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default)
        {
            Options = options;
            return Task.FromResult<IRealtimeClientSession>(this);
        }

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            if (message is SessionUpdateRealtimeClientMessage update)
            {
                Options = update.Options;
            }

            Sent.Enqueue(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var message in _messages.Reader.ReadAllAsync(cancellationToken))
            {
                yield return message;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public ValueTask DisposeAsync()
        {
            // Ziarno closes the session on a limit and the application disposes it afterwards; like the real ones, the second call does not wait.
            var first = Interlocked.Exchange(ref _closed, 1) == 0;
            _messages.Writer.TryComplete();
            ClosedSignal.TrySetResult();
            return first && Closing is { } closing ? new ValueTask(closing.Task) : ValueTask.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}

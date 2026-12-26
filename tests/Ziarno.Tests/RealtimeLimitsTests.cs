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

    /// <summary>The cost of a conversation is known only after each answer. A budget in another currency could not record it, so nothing is opened.</summary>
    [Theory]
    [InlineData("PLN", false)]
    [InlineData("USD", true)]
    public async Task Session_priced_in_another_currency_than_the_budget_does_not_start(string currency, bool opens)
    {
        var provider = new ChannelProvider();
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        await budget.SettleAsync(await budget.ReserveAsync(new BudgetRequest(Payer, "chat", "m", 1m, "USD"), Ct), 1m, Ct);
        await using var host = Host(provider, o => o.Models["rt"].Pricing!.Currency = currency, s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);

        var opening = host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        if (opens)
        {
            await (await opening).DisposeAsync();
        }
        else
        {
            Assert.Equal(LlmErrorKind.InvalidRequest, (await Assert.ThrowsAsync<LlmException>(() => opening)).Kind);
        }

        Assert.Equal(opens ? 1 : 0, provider.Opened);
    }

    private static async Task<InMemoryLlmBudget> UsdBudgetAsync()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        await budget.SettleAsync(await budget.ReserveAsync(new BudgetRequest(Payer, "chat", "m", 1m, "USD"), Ct), 1m, Ct);
        return budget;
    }

    /// <summary>What counts is the model that holds the conversation, not the first one of the task.</summary>
    [Theory]
    [InlineData("USD", "PLN", false)]
    [InlineData("USD", "USD", true)]
    public async Task Fallback_model_starts_only_with_the_currency_of_the_budget(string primary, string fallback, bool opens)
    {
        var provider = new ChannelProvider { Unavailable = "voice-model" };
        var budget = await UsdBudgetAsync();
        await using var host = Host(provider, o => AddFallback(o, primary, fallback), s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);

        var opening = host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        if (opens)
        {
            await using var session = await opening;
        }
        else
        {
            var error = await Assert.ThrowsAsync<LlmException>(() => opening);
            Assert.Equal((LlmErrorKind.InvalidRequest, "backup"), (error.Kind, error.ModelAlias));
        }

        Assert.Equal(opens ? 1 : 0, provider.Opened);
    }

    [Theory]
    [InlineData("backup", true)]
    [InlineData("rt", false)]
    public async Task Side_channel_is_checked_with_the_model_of_the_connection(string model, bool opens)
    {
        var provider = new ChannelProvider();
        var budget = await UsdBudgetAsync();
        await using var host = Host(provider, o => AddFallback(o, "PLN", "USD"), s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);

        var opening = host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new ZiarnoRealtimeSessionOptions { CallId = "call-1", CallModel = model }, Ct);

        if (opens)
        {
            await using var session = await opening;
        }
        else
        {
            Assert.Equal(LlmErrorKind.InvalidRequest, (await Assert.ThrowsAsync<LlmException>(() => opening)).Kind);
        }

        Assert.Equal(opens ? 1 : 0, provider.Opened);
    }

    /// <summary>A model without a price list or with zeros in it costs nothing, so its currency does not matter.</summary>
    [Fact]
    public async Task Free_model_in_another_currency_starts()
    {
        var provider = new ChannelProvider();
        var budget = await UsdBudgetAsync();
        await using var host = Host(provider, o => o.Models["rt"].Pricing = new ModelPricing { Currency = "PLN", AudioInputPerMillion = 0m, AudioOutputPerMillion = 0m },
            s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);

        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        Assert.Equal(1, provider.Opened);
    }

    /// <summary>The cost limit of the session adds the same two prices, also without a budget. Without any limit nothing is added up.</summary>
    [Theory, InlineData(5, false), InlineData(null, true)]
    public async Task Cost_limit_without_a_budget_needs_one_currency(int? maxCost, bool opens)
    {
        var provider = new ChannelProvider();
        await using var host = Host(provider, o =>
        {
            o.Models["stt"] = new() { Provider = "fake", Model = "stt-model", Pricing = new ModelPricing { Currency = "PLN", AudioInputPerMinute = 0.01m } };
            o.Realtime.Tasks["voice"].Transcription = new() { Model = "stt" };
            o.Realtime.Tasks["voice"].MaxSessionCost = maxCost;
        });

        var opening = host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        if (opens)
        {
            await using var session = await opening;
        }
        else
        {
            var error = await Assert.ThrowsAsync<LlmException>(() => opening);
            Assert.Equal((LlmErrorKind.InvalidRequest, "rt"), (error.Kind, error.ModelAlias));
        }

        Assert.Equal(opens ? 1 : 0, provider.Opened);
    }

    /// <summary>The conversation and its transcription make one sum.</summary>
    [Theory, InlineData("USD", true), InlineData("PLN", false)]
    public async Task Transcription_priced_in_another_currency_does_not_start(string currency, bool opens)
    {
        var provider = new ChannelProvider();
        var budget = await UsdBudgetAsync();
        await using var host = Host(provider, o =>
        {
            o.Models["stt"] = new() { Provider = "fake", Model = "stt-model", Pricing = new ModelPricing { Currency = currency, AudioInputPerMinute = 0.01m } };
            o.Realtime.Tasks["voice"].Transcription = new() { Model = "stt" };
        }, s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);

        var opening = host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        if (opens)
        {
            await using var session = await opening;
        }
        else
        {
            Assert.Contains("PLN", (await Assert.ThrowsAsync<LlmException>(() => opening)).Message, StringComparison.Ordinal);
        }

        Assert.Equal(opens ? 1 : 0, provider.Opened);
    }

    /// <summary>
    /// An open conversation keeps the counter in its currency. The counter of the next day starts empty, and another call can take it in its own
    /// currency, so the next answer could not be recorded.
    /// </summary>
    [Fact]
    public async Task Counter_taken_by_another_currency_ends_the_conversation_after_the_answer()
    {
        var provider = new ChannelProvider();
        var clock = new BudgetClock();
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m), clock);
        await using var host = Host(provider, o => o.Models["rt"].Pricing!.Currency = "PLN", s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        var chat = new BudgetRequest(Payer, "chat", "m", 1m, "USD");
        Assert.Equal(LlmErrorKind.InvalidRequest, (await Assert.ThrowsAsync<LlmException>(() => budget.ReserveAsync(chat, Ct).AsTask())).Kind);
        clock.Now = clock.Now.AddDays(1);
        await budget.SettleAsync(await budget.ReserveAsync(chat, Ct), 1m, Ct);

        provider.Emit(ResponseDone(outputTokens: 1000));
        var messages = await ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        var end = Assert.IsType<RealtimeSessionEndedMessage>(messages[^1]);
        Assert.Equal(RealtimeEndReason.BudgetExceeded, end.Reason);
        Assert.Contains("PLN", end.Detail, StringComparison.Ordinal);
        Assert.Equal(1, provider.Closed);
    }

    /// <summary>Options that do not fit the task stop the browser session before anything is reserved for it.</summary>
    [Fact]
    public async Task Browser_session_with_wrong_options_leaves_no_reservation()
    {
        var budget = new ChatUsageBudget();
        var services = new ServiceCollection();
        services.AddSingleton<ILlmBudget>(budget);
        services.AddZiarno(o =>
        {
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = "http://127.0.0.1:1/v1", ApiKey = "k" };
            o.Models["rt"] = new() { Provider = "openai", Model = "voice-model", Pricing = new ModelPricing { AudioInputPerMillion = 10m, AudioOutputPerMillion = 10m } };
            o.Realtime.Tasks["voice"] = new() { Model = "rt", MaxSessionCost = 1m };
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        using var payer = LlmBudget.For(Payer);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.GetRequiredService<IZiarno>().RealtimeBrowser("voice").CreateClientSecretAsync(
            new RealtimeSessionOptions { TranscriptionOptions = new TranscriptionOptions { ModelId = "stt" } }, cancellationToken: Ct));

        Assert.Contains("session cost limit", error.Message, StringComparison.Ordinal);
        Assert.Equal(budget.Requests.Count, budget.Settled.Count);
    }

    private static void AddFallback(ZiarnoOptions options, string primary, string fallback)
    {
        options.Models["rt"].Pricing!.Currency = primary;
        options.Models["backup"] = new() { Provider = "fake", Model = "backup-model", Pricing = new ModelPricing { Currency = fallback, OutputPerMillion = 10m } };
        options.Realtime.Tasks["voice"].Fallback = ["backup"];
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

    /// <summary>The reader comes, or comes back from its handler, while the limit is closing the session.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public async Task Reason_of_the_end_waits_for_the_provider_to_close(bool inHandler)
    {
        var provider = new ChannelProvider { Closing = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = Host(provider, o => o.Realtime.Tasks["voice"].MaxSessionSeconds = 1);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        await using var reader = session.GetStreamingResponseAsync(Ct).GetAsyncEnumerator(Ct);
        if (inHandler)
        {
            provider.Emit(new RealtimeServerMessage { Type = RealtimeServerMessageType.OutputTextDelta });
            Assert.True(await reader.MoveNextAsync());
        }

        await provider.ClosedSignal.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var next = reader.MoveNextAsync().AsTask();
        await Task.WhenAny(next, Task.Delay(200, Ct));
        var early = next.IsCompleted;
        provider.Closing.SetResult();   // before the assertion: the session waits for it when it is disposed

        Assert.False(early);
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.IsType<RealtimeSessionEndedMessage>(reader.Current);
    }

    /// <summary>The application closes the session, and the cost limit comes while the provider is still closing: both wait for the same closing.</summary>
    [Fact]
    public async Task Limit_during_closing_by_the_application_waits_for_the_same_closing()
    {
        var provider = new ChannelProvider { Closing = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = Host(provider, o => o.Realtime.Tasks["voice"].MaxSessionSeconds = 1);
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        await provider.ClosedSignal.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Task[] closing = [session.DisposeAsync().AsTask(), ReadAsync(session)];
        await Task.WhenAny([.. closing, Task.Delay(200, Ct)]);
        var early = closing.Any(c => c.IsCompleted);
        provider.Closing.SetResult();
        await Task.WhenAll(closing).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.False(early);
        Assert.Equal(1, provider.CloseCalls);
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

    /// <summary>Two paid answers wait in the provider's queue when the session ends: the usage table, the budget and the trace all get both.</summary>
    [Theory]
    [InlineData("unread")]
    [InlineData("closed while reading")]
    [InlineData("cost limit")]
    public async Task Every_cost_still_queued_when_the_session_ends_is_charged(string how)
    {
        var provider = new ChannelProvider();
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        using var stopped = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == ZiarnoTelemetry.SourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllData,
        };
        var spans = new ConcurrentQueue<System.Diagnostics.Activity>();
        stopped.ActivityStopped = spans.Enqueue;
        System.Diagnostics.ActivitySource.AddActivityListener(stopped);
        using var parent = new System.Diagnostics.Activity("test").Start();
        await using var host = Host(provider, o => o.Realtime.Tasks["voice"].MaxSessionCost = how == "cost limit" ? 0.005m : null,
            s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);
        using var usage = UsageScope.Begin();
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        provider.Emit(ResponseDone(outputTokens: 1000));
        provider.Emit(ResponseDone(outputTokens: 1000));

        if (how == "cost limit")
        {
            await ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        }
        else if (how == "closed while reading")
        {
            await foreach (var _ in session.GetStreamingResponseAsync(Ct))
            {
                await session.DisposeAsync();
            }
        }
        else
        {
            await session.DisposeAsync();
        }

        Assert.Equal([0.01m, 0.01m], usage.Records.Select(r => r.Cost));
        Assert.Equal(0.02m, budget.Spent(Payer.Tenant).Today);
        Assert.Equal(2, ((RealtimeSessionInfo)session.GetService(typeof(RealtimeSessionInfo))!).Turns);
        await session.DisposeAsync();
        var span = Assert.Single(spans, a => a.TraceId == parent.TraceId && a.OperationName == "realtime voice-model");   // next to the span of the tool loop
        Assert.Equal(0.02, (double)span.GetTagItem("ziarno.cost")!, 6);
        Assert.Equal(how == "cost limit" ? "MaxCost" : null, span.GetTagItem("ziarno.end_reason"));
        Assert.Equal(2, usage.Records.Count);
    }

    /// <summary>The budget fails after an answer was charged ahead of its tool calls: the answer is still queued, but it must not be charged again.</summary>
    [Fact]
    public async Task Answer_charged_before_the_budget_failed_is_not_charged_again_when_the_session_closes()
    {
        var provider = new ChannelProvider();
        var budget = new BrokenBudget();
        await using var host = Host(provider, services: s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);
        using var usage = UsageScope.Begin();
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        var answer = ResponseDone(outputTokens: 1000);
        provider.Emit(Announcement(answer));
        provider.Emit(answer);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct));
        await session.DisposeAsync();

        Assert.Equal(0.01m, Assert.Single(usage.Records).Cost);
        Assert.Equal([0.01m], budget.Settled);
    }

    [Fact]
    public async Task Budget_that_fails_after_the_app_closed_the_session_does_not_break_the_reader()
    {
        var provider = new ChannelProvider();
        var budget = new BrokenBudget();
        await using var host = Host(provider, services: s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);
        using var usage = UsageScope.Begin();
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        budget.BeforeFailure = () => session.DisposeAsync().AsTask();
        provider.Emit(ResponseDone(outputTokens: 1000));

        await ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal(2, budget.Requests);
        Assert.Equal(0.01m, Assert.Single(usage.Records).Cost);
        Assert.Equal([0.01m], budget.Settled);
    }

    /// <summary>One of the costs left in the queue cannot be charged: the next one still is, and the reservation does not stay open.</summary>
    [Fact]
    public async Task Cost_that_cannot_be_charged_after_the_close_does_not_hold_the_others()
    {
        var provider = new ChannelProvider();
        var budget = new ChatUsageBudget();
        var time = new HookedTime();
        await using var host = Host(provider, services: s =>
        {
            s.AddSingleton<ILlmBudget>(budget);
            s.AddSingleton<TimeProvider>(time);
        });
        using var payer = LlmBudget.For(Payer);
        using var usage = UsageScope.Begin();
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        provider.Emit(ResponseDone(outputTokens: 1000));
        provider.Emit(ResponseDone(outputTokens: 1000));

        time.OnRead = () => throw new InvalidOperationException("The clock of the first record is broken.");
        await session.DisposeAsync();

        Assert.Single(usage.Records);
        Assert.Equal([0.01m], budget.Settled);
    }

    /// <summary>A tool must not start once the conversation is over, whoever ended it.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task Tool_call_received_while_the_session_ends_is_not_given_out(bool timeLimit)
    {
        var provider = new ChannelProvider();
        var time = new HookedTime();
        await using var host = Host(provider, LongTimeLimit, s => s.AddSingleton<TimeProvider>(time));
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        provider.BeforeMessage = timeLimit ? time.PassLimitAsync : () => session.DisposeAsync().AsTask();
        provider.Emit(Call());

        var messages = await ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.DoesNotContain(messages, m => m is ResponseOutputItemRealtimeServerMessage);
        Assert.Equal(timeLimit ? 1 : 0, messages.OfType<RealtimeSessionEndedMessage>().Count());
        await session.DisposeAsync();
    }

    /// <summary>The end of a response and its call arrive in one frame, received before the time limit and settled after it or while it passes.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task Call_of_a_response_that_was_not_settled_before_the_time_limit_is_not_given_out(bool limitDuringTheSettlement)
    {
        var provider = new ChannelProvider();
        var time = new HookedTime();
        await using var host = Host(provider, LongTimeLimit, s => s.AddSingleton<TimeProvider>(time));
        using var usage = UsageScope.Begin();
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        if (limitDuringTheSettlement)
        {
            time.OnRead = () => time.PassLimitAsync();
        }
        else
        {
            provider.BeforeMessage = time.PassLimitAsync;
        }

        var answer = ResponseDone(outputTokens: 1000);
        provider.Emit(Announcement(answer));
        provider.Emit(new RealtimeServerMessage { Type = new RealtimeServerMessageType("test.text") });
        provider.Emit(Call());
        provider.Emit(answer);

        var messages = await ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal(["test.text", "ziarno.session_ended"], messages.Select(m => m.Type.Value));
        Assert.Equal(0.01m, Assert.Single(usage.Records).Cost);
        await session.DisposeAsync();
        Assert.Single(usage.Records);
    }

    /// <summary>The app stops reading exactly at the end of an answer and reads on later: that answer must not vouch for the call of the next one.</summary>
    [Fact]
    public async Task Answer_read_to_its_end_does_not_let_a_later_call_through_after_the_time_limit()
    {
        var provider = new ChannelProvider();
        var time = new HookedTime();
        await using var host = Host(provider, LongTimeLimit, s => s.AddSingleton<TimeProvider>(time));
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        var answer = ResponseDone(outputTokens: 1000);
        provider.Emit(Announcement(answer));
        provider.Emit(answer);
        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            if (message.Type == RealtimeServerMessageType.ResponseDone) break;
        }

        provider.BeforeMessage = time.PassLimitAsync;
        provider.Emit(Call());

        Assert.IsType<RealtimeSessionEndedMessage>(Assert.Single(await ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct)));
        await session.DisposeAsync();
    }

    /// <summary>The app may start another conversation while it handles the last answer, so the budget has to know its cost by then.</summary>
    [Theory, InlineData(5), InlineData(0.01)]
    public async Task Answer_that_reaches_the_cost_limit_is_charged_before_the_app_gets_it(double tenantDaily)
    {
        var provider = new ChannelProvider();
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: (decimal)tenantDaily));
        await using var host = Host(provider, o => o.Realtime.Tasks["voice"].MaxSessionCost = 0.01m, s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        provider.Emit(ResponseDone(outputTokens: 1000));
        List<(RealtimeServerMessage Message, decimal Spent)> seen = [];

        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            seen.Add((message, budget.Spent(Payer.Tenant).Today));
        }

        Assert.Equal([0.01m, 0.01m], seen.Select(s => s.Spent));
        Assert.Equal(RealtimeEndReason.MaxCost, Assert.IsType<RealtimeSessionEndedMessage>(seen[^1].Message).Reason);
        await session.DisposeAsync();
        Assert.Equal(0.01m, budget.Spent(Payer.Tenant).Today);
    }

    /// <summary>A slow or broken budget must not hold a session that has to end now.</summary>
    [Theory, InlineData(RealtimeEndReason.MaxCost), InlineData(RealtimeEndReason.MaxTurns)]
    public async Task Limit_ends_the_session_without_asking_the_budget_again(RealtimeEndReason reason)
    {
        var provider = new ChannelProvider();
        var budget = new BrokenBudget();
        await using var host = Host(provider, o =>
        {
            if (reason == RealtimeEndReason.MaxCost) o.Realtime.Tasks["voice"].MaxSessionCost = 0.01m;
            else o.Realtime.Tasks["voice"].MaxTurns = 1;
        }, s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        provider.Emit(ResponseDone(outputTokens: 1000));

        var messages = await ReadAsync(session).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.Equal(reason, Assert.IsType<RealtimeSessionEndedMessage>(messages[^1]).Reason);
        Assert.Equal([0.01m], budget.Settled);
        Assert.Equal(1, budget.Requests);
    }

    [Fact]
    public async Task Provider_that_refuses_questions_once_closed_does_not_hold_the_reservation()
    {
        var provider = new ChannelProvider { RefusesQuestionsOnceClosed = true };
        var budget = new ChatUsageBudget();
        await using var host = Host(provider, services: s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(Payer);
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        await session.DisposeAsync();

        Assert.Equal([0m], budget.Settled);
    }

    /// <summary>A response that nobody has read yet starts with its own messages, not with the end of the previous one ten minutes ago.</summary>
    [Fact]
    public async Task Unread_response_is_not_recorded_with_the_time_since_the_previous_one()
    {
        var provider = new ChannelProvider();
        var time = new HookedTime();
        await using var host = Host(provider, services: s => s.AddSingleton<TimeProvider>(time));
        using var usage = UsageScope.Begin();
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        provider.Emit(new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseCreated) { ResponseId = "r1" });
        provider.Emit(ResponseDone(outputTokens: 1000, id: "r1"));
        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            if (message.Type == RealtimeServerMessageType.ResponseDone) break;
        }

        time.Skipped = TimeSpan.FromMinutes(10);
        var answer = ResponseDone(outputTokens: 1000, id: "r2");
        provider.Emit(Announcement(answer));
        provider.Emit(new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseCreated) { ResponseId = "r2" });
        provider.Emit(answer);
        await session.DisposeAsync();

        Assert.Equal(2, usage.Records.Count);
        Assert.All(usage.Records, r => Assert.InRange(r.Duration, TimeSpan.Zero, TimeSpan.FromMinutes(1)));
    }

    /// <summary>A provider written by the app may give the whole conversation again on every read, so closing must not read it.</summary>
    [Fact]
    public async Task Session_that_reports_no_unread_messages_is_not_read_again_when_it_closes()
    {
        var provider = new ChannelProvider { ReportsUnread = false };
        await using var host = Host(provider);
        using var usage = UsageScope.Begin();
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        provider.Emit(ResponseDone(outputTokens: 1000));
        provider.Emit(ResponseDone(outputTokens: 1000));
        await foreach (var _ in session.GetStreamingResponseAsync(Ct))
        {
            break;
        }

        await session.DisposeAsync();

        Assert.Equal(1, provider.Reads);
        Assert.Single(usage.Records);
    }

    private sealed class BrokenBudget : ILlmBudget
    {
        public int Requests { get; private set; }

        public Func<Task>? BeforeFailure { get; set; }

        public List<decimal> Settled { get; } = [];

        public async ValueTask<BudgetReservation> ReserveAsync(BudgetRequest request, CancellationToken cancellationToken)
        {
            if (Requests++ == 0)
            {
                return new BudgetReservation(request);
            }

            await (BeforeFailure?.Invoke() ?? Task.CompletedTask);
            throw new InvalidOperationException("The budget database is gone.");
        }

        public ValueTask SettleAsync(BudgetReservation reservation, decimal actualCost, CancellationToken cancellationToken)
        {
            Settled.Add(actualCost);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BudgetClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 9, 10, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void LongTimeLimit(ZiarnoOptions options) => options.Realtime.Tasks["voice"].MaxSessionSeconds = (int)HookedTime.Limit.TotalSeconds;

    private sealed class HookedTime : TimeProvider
    {
        public static readonly TimeSpan Limit = TimeSpan.FromHours(1);
        private Action? _limit;

        /// <summary>The time limit of the session passes now.</summary>
        public Task PassLimitAsync()
        {
            _limit!();
            return Task.CompletedTask;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > Limit / 2)
            {
                _limit = () => callback(state);
            }

            return base.CreateTimer(callback, state, dueTime, period);
        }

        public Action? OnRead { get; set; }

        /// <summary>Time that passed without waiting for it.</summary>
        public TimeSpan Skipped { get; set; }

        public override long GetTimestamp() => base.GetTimestamp() + (long)(Skipped.TotalSeconds * TimestampFrequency);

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

    private static ResponseOutputItemRealtimeServerMessage Call() => new(RealtimeServerMessageType.ResponseOutputItemDone)
    {
        Item = new RealtimeConversationItem([new FunctionCallContent("c1", "pay", new Dictionary<string, object?>())]),
    };

    /// <summary>What a provider session of Ziarno puts in front of a batch that ends with this response.</summary>
    private static RealtimeServerMessage Announcement(RealtimeServerMessage answer) => new() { Type = new("ziarno.response_finished"), RawRepresentation = answer };

    private static ResponseCreatedRealtimeServerMessage ResponseDone(long outputTokens, string? id = null) => new(RealtimeServerMessageType.ResponseDone)
    {
        ResponseId = id,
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

        /// <summary>How many times the session was told to close.</summary>
        public int CloseCalls { get; private set; }

        /// <summary>When set, sending waits until the test completes it.</summary>
        public TaskCompletionSource? Sending { get; set; }

        /// <summary>How many sessions were opened.</summary>
        public int Opened { get; private set; }

        /// <summary>Model that cannot be reached.</summary>
        public string? Unavailable { get; init; }

        /// <summary>When set, closing the session takes until the test completes it.</summary>
        public TaskCompletionSource? Closing { get; init; }

        public TaskCompletionSource ClosedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Runs after a message was taken from the queue and before the reader gets it.</summary>
        public Func<Task>? BeforeMessage { get; set; }

        /// <summary>The session of Gemini Live hands over what nobody has read; a session written by an app does not.</summary>
        public bool ReportsUnread { get; init; } = true;

        /// <summary>A session written by an app may throw at any call after its end.</summary>
        public bool RefusesQuestionsOnceClosed { get; init; }

        /// <summary>How many times the conversation was read.</summary>
        public int Reads { get; private set; }

        IReadOnlyCollection<string> IZiarnoProvider.Types => [Type];

        public RealtimeSessionOptions? Options { get; private set; }

        public void Emit(RealtimeServerMessage message) => Assert.True(_messages.Writer.TryWrite(message));

        public IChatClient CreateChatClient(ProviderContext context) => throw new NotSupportedException();

        public bool SupportsRealtime(ProviderOptions options) => true;

        public IRealtimeClient CreateRealtimeClient(ProviderContext context) => this;

        public Task<IRealtimeClientSession> CreateSessionAsync(RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default)
        {
            Options = options;
            if (options?.Model == Unavailable && Unavailable is not null)
            {
                return Task.FromException<IRealtimeClientSession>(new LlmException(LlmErrorKind.Unavailable, "No connection."));
            }

            Opened++;
            return Task.FromResult<IRealtimeClientSession>(this);
        }

        public async Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            if (Sending is { } sending)
            {
                await sending.Task.WaitAsync(cancellationToken);
            }

            if (message is SessionUpdateRealtimeClientMessage update)
            {
                Options = update.Options;
            }

            Sent.Enqueue(message);
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Reads++;
            await foreach (var message in _messages.Reader.ReadAllAsync(cancellationToken))
            {
                if (BeforeMessage is { } before)
                {
                    await before();
                }

                yield return message;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            RefusesQuestionsOnceClosed && ClosedSignal.Task.IsCompleted ? throw new ObjectDisposedException(nameof(ChannelProvider))
            : serviceKey is "ziarno.unread_messages" && ReportsUnread ? new Func<IReadOnlyList<RealtimeServerMessage>>(TakeUnread)
            : null;

        private List<RealtimeServerMessage> TakeUnread()
        {
            List<RealtimeServerMessage> left = [];
            while (_messages.Reader.TryRead(out var message))
            {
                left.Add(message);
            }

            return left;
        }

        public ValueTask DisposeAsync()
        {
            // Ziarno closes the session on a limit and the application disposes it afterwards; like the real ones, the second call does not wait.
            CloseCalls++;
            var first = Interlocked.Exchange(ref _closed, 1) == 0;
            _messages.Writer.TryComplete();
            ClosedSignal.TrySetResult();
            return first && Closing is { } closing ? new ValueTask(closing.Task) : ValueTask.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>A change cancelled before it was sent must not reach the provider inside the next one, which was already waiting behind it.</summary>
    [Fact]
    public async Task Cancelled_session_update_is_not_sent_with_the_one_that_waited_behind_it()
    {
        using var provider = new ChannelProvider();
        await using var host = Host(provider);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(new RealtimeSessionOptions { Instructions = "Be brief." }, Ct);
        provider.Sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var cancelled = session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Instructions = "Sing." }), stop.Token);
        var next = session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { MaxOutputTokens = 77 }), Ct);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        provider.Sending.SetResult();
        await next;

        var sent = Assert.Single(provider.Sent.OfType<SessionUpdateRealtimeClientMessage>()).Options!;
        Assert.Equal(77, sent.MaxOutputTokens);
        Assert.Contains("Be brief.", sent.Instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("Sing.", sent.Instructions, StringComparison.Ordinal);
    }

    /// <summary>OpenAI and Azure refuse a whole change of the settings with an error event. The next change must not carry the refused field, or it would be lost too.</summary>
    [Fact]
    public async Task Refused_session_update_is_not_repeated_in_the_next_one()
    {
        using var provider = new ChannelProvider();
        await using var host = Host(provider);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(new RealtimeSessionOptions { Instructions = "Be brief." }, Ct);
        SessionUpdateRealtimeClientMessage Last() => provider.Sent.OfType<SessionUpdateRealtimeClientMessage>().Last();

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Voice = "marin" }), Ct);
        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Voice = "no-such-voice" }), Ct);
        provider.Emit(new ErrorRealtimeServerMessage { OriginatingMessageId = Last().MessageId, Error = new ErrorContent("Invalid voice.") });
        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            Assert.IsType<ErrorRealtimeServerMessage>(message);
            break;
        }

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Instructions = "Be polite." }), Ct);

        Assert.Equal("marin", Last().Options!.Voice);
        Assert.Contains("Be polite.", Last().Options!.Instructions, StringComparison.Ordinal);
    }
}

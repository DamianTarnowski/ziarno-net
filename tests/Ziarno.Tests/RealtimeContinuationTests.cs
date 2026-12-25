using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// A voice conversation taken over by the next model after its session failed (<see cref="RealtimeContinuation"/>): the history given to the
/// new model, the counters and limits of the whole conversation and the choice of the model. The events come from a recording of a real session.
/// </summary>
public sealed class RealtimeContinuationTests
{
    [Theory]
    [InlineData("USD", "EUR")]
    [InlineData(null, "EUR")]
    [InlineData("USD", null)]
    public void Voice_subtotals_preserve_the_currency_they_were_reported_in(string? first, string? next)
    {
        var start = DateTimeOffset.UtcNow;
        var earlier = new RealtimeSessionInfo("voice", "a", "provider", "first", first, start);
        earlier.Add(0.5m, true, 10, 20, "USD");
        earlier.Add(0.1m, false, 5, 0, "EUR");
        var carried = new RealtimeSessionInfo("voice", "b", "provider", "next", next, start);

        carried.Continue(earlier);
        carried.Add(0.2m, true, 5, 30, "EUR");

        Assert.Equal(0.50m, carried.CostByCurrency["USD"]);
        Assert.Equal(0.30m, carried.CostByCurrency["EUR"]);
        Assert.Equal(0.10m, earlier.CostByCurrency["EUR"]);
        Assert.Equal(next == "EUR" ? 0.30m : 0m, carried.Cost);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_while_the_sideband_reader_holds_a_message_counts_usage_once(bool early)
    {
        var lines = Recording();
        var created = lines.Single(line => JsonNode.Parse(line)!["type"]!.GetValue<string>() == "response.created");
        var done = lines.Single(line => JsonNode.Parse(line)!["type"]!.GetValue<string>() == "response.done");
        var updated = lines.Single(line => JsonNode.Parse(line)!["type"]!.GetValue<string>() == "session.updated");
        await using var server = new FaultyProvider(FaultyReply.WebSocket([created, done, updated], afterClientMessages: 1), FaultyReply.Status(200));
        var sink = new Sink();
        await using var host = Host([server], sink: sink);
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(
            new ZiarnoRealtimeSessionOptions { CallId = "rtc_1" }, Ct);
        await using (session)
        {
            await foreach (var message in session.GetStreamingResponseAsync(Ct))
            {
                if (message.Type != (early ? RealtimeServerMessageType.ResponseCreated : RealtimeServerMessageType.ResponseDone)) continue;
                await session.DisposeAsync();
                break;
            }
        }

        Assert.True(Assert.Single(sink.Records).Cost > 0);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("speaking")]
    [InlineData("finished")]
    public async Task The_session_deadline_leaves_a_single_unknown_cost_only_for_an_unfinished_answer(string stage)
    {
        var lines = Recording();
        var last = stage switch
        {
            "idle" => "session.updated",
            "speaking" => "response.output_audio.delta",
            _ => "response.done",
        };
        var until = lines.FindIndex(l => JsonNode.Parse(l)!["type"]!.GetValue<string>() == last);
        Assert.True(until > 0);
        await using var provider = new FaultyProvider(FaultyReply.WebSocket(lines.Take(until + 1)));
        var sink = new Sink();
        var time = new VoiceDeadline();
        await using var host = Host([provider], o => o.Realtime.Tasks["voice"].MaxSessionSeconds = 3600, sink, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: limit.Token);
        var ended = false;
        await using (session)
        {
            await foreach (var message in session.GetStreamingResponseAsync(limit.Token))
            {
                var trigger = stage switch
                {
                    "idle" => ZiarnoRealtimeMessageTypes.SessionUpdated,
                    "speaking" => RealtimeServerMessageType.OutputAudioDelta,
                    _ => RealtimeServerMessageType.ResponseDone,
                };
                if (message.Type == trigger) time.Expire();
                if (message is RealtimeSessionEndedMessage end)
                {
                    Assert.Equal(RealtimeEndReason.MaxDuration, end.Reason);
                    ended = true;
                }
            }
        }

        Assert.True(ended);
        if (stage == "idle")
        {
            Assert.Empty(sink.Records);
            return;
        }

        var record = Assert.Single(sink.Records);
        Assert.Equal("realtime", record.Operation);
        if (stage == "speaking")
        {
            Assert.False(record.Success);
            Assert.Equal(LlmErrorKind.Timeout, record.Error);
            Assert.Equal(UsageTokenSource.Unknown, record.TokenSource);
            Assert.Null(record.Cost);
        }
        else
        {
            Assert.True(record.Success);
            Assert.True(record.Cost > 0);
        }
    }

    private sealed class VoiceDeadline : TimeProvider
    {
        private Action? _expire;
        public void Expire() => _expire!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.FromMinutes(45)) _expire = () => callback(state);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Theory]
    [InlineData("PLN")]
    [InlineData("usd")]
    public async Task The_voice_total_includes_only_charges_in_its_currency(string currency)
    {
        var transcript = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "realtime-tool-call.jsonl"))
            .Single(l => l.Contains("conversation.item.input_audio_transcription.completed", StringComparison.Ordinal));
        var lines = Recording();
        lines.Insert(2, transcript);
        await using var provider = new FaultyProvider(FaultyReply.WebSocket(lines, then: StreamEnd.End));
        var sink = new Sink();
        await using var host = Host([provider], o =>
        {
            o.Models["stt"] = new() { Provider = "p1", Model = "gpt-4o-mini-transcribe", Pricing = Pricing(currency) };
            o.Realtime.Tasks["voice"].Transcription = new() { Model = "stt" };
        }, sink);
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);

        await ReadAsync(session);

        var info = session.GetService<RealtimeSessionInfo>()!;
        Assert.Equal("USD", info.Currency);
        var speech = Assert.Single(sink.Records, record => record.Operation == "realtime");
        var transcription = Assert.Single(sink.Records, record => record.Operation == "realtime-transcription");
        Assert.True(speech.Cost > 0 && transcription.Cost > 0);
        Assert.Equal(speech.Cost + (currency == "PLN" ? 0m : transcription.Cost), info.Cost);
        Assert.Equal(info.Cost, info.CostByCurrency["usd"]);
        Assert.Equal(currency == "PLN" ? 2 : 1, info.CostByCurrency.Count);
        if (currency == "PLN") Assert.Equal(transcription.Cost, info.CostByCurrency["pln"]);
        var continued = Previous();
        continued.Continue(info);
        Assert.Equal(info.CostByCurrency.OrderBy(p => p.Key), continued.CostByCurrency.OrderBy(p => p.Key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Settling_voice_uses_the_opening_payer_and_operation_even_if_both_were_absent(bool original)
    {
        await using var provider = new FaultyProvider(FaultyReply.WebSocket(Recording(), then: StreamEnd.End));
        var sink = new Sink();
        await using var host = Host([provider], sink: sink);
        IRealtimeClientSession session;
        using (original ? Budgets.LlmBudget.For(new Budgets.BudgetSubject("one", "user")) : null)
        using (original ? AiOperationScope.Begin("first", "one") : null)
        {
            session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(cancellationToken: Ct);
        }

        using (Budgets.LlmBudget.For(new Budgets.BudgetSubject("two", "other")))
        using (AiOperationScope.Begin("second", "two"))
        await using (session)
        {
            await ReadAsync(session);
        }

        var record = Assert.Single(sink.Records);
        Assert.Equal(original ? "one" : null, record.Tenant);
        Assert.Equal(original ? "user" : null, record.User);
        Assert.Equal(original ? "one" : null, record.AiOperation?.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_billed_response_before_session_updated_is_kept_on_close(bool read)
    {
        var lines = Recording();
        var done = lines.Single(line => JsonNode.Parse(line)!["type"]!.GetValue<string>() == "response.done");
        var updated = lines.Single(line => JsonNode.Parse(line)!["type"]!.GetValue<string>() == "session.updated");
        await using var server = new FaultyProvider(FaultyReply.WebSocket([done, updated], afterClientMessages: 1), FaultyReply.Status(200));
        var sink = new Sink();
        await using var host = Host([server], sink: sink);
        var client = host.GetRequiredService<IZiarno>().Realtime("voice");
        var session = await client.CreateSessionAsync(new ZiarnoRealtimeSessionOptions { CallId = "rtc_1" }, Ct);
        var info = session.GetService<RealtimeSessionInfo>()!;
        await using (session)
        {
            if (read)
            {
                await foreach (var message in session.GetStreamingResponseAsync(Ct))
                {
                    if (message.Type == RealtimeServerMessageType.ResponseDone) break;
                }
            }
        }

        Assert.Equal(1, info.Responses);
        Assert.True(info.Cost > 0);
        Assert.Equal(info.Cost, Assert.Single(sink.Records).Cost);
    }

    [Fact]
    public async Task Cancelling_at_session_updated_does_not_return_a_connection()
    {
        await using var server = new FaultyProvider(FaultyReply.WebSocket(Recording().Take(2)));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var socket = new System.Net.WebSockets.ClientWebSocket();
        var settings = new OpenAISettings("openai", false, new Uri(server.Url), "unused", false, true, true,
            TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5));
        await using var session = new OpenAIRealtimeSession(socket, settings, "gpt-realtime-2.1-mini", new(), new SetupLog(stop));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ConnectAsync(new Uri(server.WebSocketUrl), stop.Token));
        Assert.True(stop.IsCancellationRequested);
    }

    private sealed class SetupLog(CancellationTokenSource stop) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("session.updated", StringComparison.Ordinal)) stop.Cancel();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ModelPricing Pricing(string currency = "USD") => new()
    {
        Currency = currency,
        InputPerMillion = 0.6m, CachedInputPerMillion = 0.06m, OutputPerMillion = 2.4m,
        AudioInputPerMillion = 10m, CachedAudioInputPerMillion = 0.3m, AudioOutputPerMillion = 20m,
    };

    private static List<string> Recording() =>
        [.. File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "realtime-text-mini.jsonl")).Where(line => line.Length > 0)];

    /// <summary>Task "voice" with the models rt1, rt2…, each at its own provider.</summary>
    private static ServiceProvider Host(IReadOnlyList<FaultyProvider> servers, Action<ZiarnoOptions>? configure = null, ILlmUsageSink? sink = null, TimeProvider? time = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (time is not null) services.AddSingleton(time);
        if (sink is not null)
        {
            services.AddSingleton(sink);
        }

        services.AddZiarno(o =>
        {
            for (var i = 1; i <= servers.Count; i++)
            {
                o.Providers["p" + i] = new() { Type = OpenAIProvider.OpenAIType, Endpoint = servers[i - 1].Url + "v1", ApiKey = "test-key" };
                o.Models["rt" + i] = new() { Provider = "p" + i, Model = "gpt-realtime-2.1-mini", Pricing = Pricing() };
            }

            o.Realtime.Tasks["voice"] = new() { Model = "rt1", Fallback = [.. Enumerable.Range(2, servers.Count - 1).Select(i => "rt" + i)] };
            configure?.Invoke(o);
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static RealtimeSessionInfo Previous(DateTimeOffset? startedAt = null) =>
        new("voice", "rt1", "p1", "gpt-realtime-2.1-mini", "USD", startedAt ?? DateTimeOffset.UtcNow);

    private static async Task<List<RealtimeServerMessage>> ReadAsync(IRealtimeClientSession session)
    {
        var messages = new List<RealtimeServerMessage>();
        await foreach (var message in session.GetStreamingResponseAsync(Ct))
        {
            messages.Add(message);
        }

        return messages;
    }

    [Fact]
    public async Task Cost_turns_and_the_turn_limit_cover_the_whole_conversation()
    {
        await using var closing = new FaultyProvider(FaultyReply.WebSocket(Recording(), then: StreamEnd.End));
        await using var working = new FaultyProvider(FaultyReply.WebSocket(Recording()));
        var usage = new Sink();
        await using var host = Host([closing, working], o => o.Realtime.Tasks["voice"].MaxTurns = 2, usage);
        var client = host.GetRequiredService<IZiarno>().Realtime("voice");

        await using var first = await client.CreateSessionAsync(cancellationToken: Ct);
        Assert.DoesNotContain(await ReadAsync(first), m => m is RealtimeSessionEndedMessage);
        var before = first.GetService<RealtimeSessionInfo>()!;
        Assert.Equal(("rt1", 1, 1), (before.Model, before.Turns, before.Responses));

        await using var second = await client.CreateSessionAsync(
            new ZiarnoRealtimeSessionOptions { Continuation = new RealtimeContinuation(before) }, Ct);
        var after = second.GetService<RealtimeSessionInfo>()!;
        Assert.Equal((before.Cost, before.StartedAt), (after.Cost, after.StartedAt));

        var ended = Assert.IsType<RealtimeSessionEndedMessage>((await ReadAsync(second))[^1]);
        Assert.Equal(RealtimeEndReason.MaxTurns, ended.Reason);
        Assert.Equal(("rt2", 2, 2), (after.Model, after.Turns, after.Responses));
        Assert.True(before.Cost > 0 && after.Cost > before.Cost);
        Assert.Equal(["rt1", "rt2"], usage.Records.Select(r => r.Model));
        Assert.Equal(usage.Records.Sum(r => r.Cost ?? 0), after.Cost);
    }

    [Fact]
    public async Task Time_limit_counts_from_the_start_of_the_conversation()
    {
        await using var unused = new FaultyProvider(FaultyReply.Unauthorized());
        await using var working = new FaultyProvider(FaultyReply.WebSocket(Recording().Take(2)));
        await using var host = Host([unused, working], o => o.Realtime.Tasks["voice"].MaxSessionSeconds = 600);

        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(
            new ZiarnoRealtimeSessionOptions { Continuation = new RealtimeContinuation(Previous(DateTimeOffset.UtcNow.AddMinutes(-11))) }, Ct);

        var ended = Assert.IsType<RealtimeSessionEndedMessage>((await ReadAsync(session))[^1]);
        Assert.Equal(RealtimeEndReason.MaxDuration, ended.Reason);
        Assert.Equal(0, unused.Connections + working.Connections);
    }

    /// <summary>Closing the previous session can exhaust the limit before the next provider answers.</summary>
    [Theory, InlineData(RealtimeEndReason.MaxCost), InlineData(RealtimeEndReason.MaxTurns)]
    public async Task Conversation_that_has_already_reached_a_limit_ends_before_the_next_answer(RealtimeEndReason limit)
    {
        await using var unused = new FaultyProvider(FaultyReply.Unauthorized());
        await using var working = new FaultyProvider(FaultyReply.WebSocket(Recording(), then: StreamEnd.End));
        var usage = new Sink();
        await using var host = Host([unused, working], o =>
        {
            var task = o.Realtime.Tasks["voice"];
            (task.MaxSessionCost, task.MaxTurns) = limit == RealtimeEndReason.MaxCost ? (1m, null) : ((decimal?)null, (int?)1);
        }, usage);
        var before = Previous();
        before.Add(1m, response: true, input: 10, output: 10);
        before.AddTurn();

        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(
            new ZiarnoRealtimeSessionOptions { Continuation = new RealtimeContinuation(before) }, Ct);

        Assert.Equal(limit, Assert.IsType<RealtimeSessionEndedMessage>(Assert.Single(await ReadAsync(session))).Reason);
        Assert.Equal(0, unused.Connections + working.Connections);
        var info = session.GetService<RealtimeSessionInfo>()!;
        Assert.Equal((before.Model, before.StartedAt, before.Turns, before.Cost), (info.Model, info.StartedAt, info.Turns, info.Cost));
        Assert.Equal(limit, info.EndReason);
        Assert.Null(before.EndReason);
        Assert.Empty(usage.Records);
    }

    [Fact]
    public async Task OpenAI_receives_the_history_as_a_conversation_item_without_a_response_request()
    {
        await using var unused = new FaultyProvider(FaultyReply.Unauthorized());
        await using var working = new FaultyProvider(FaultyReply.WebSocket(Recording().Take(2)));
        await using var host = Host([unused, working]);

        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(
            new ZiarnoRealtimeSessionOptions { Continuation = new RealtimeContinuation(Previous()) { History = "HISTORY" } }, Ct);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (!Received().Any(m => m.Contains("conversation.item.create", StringComparison.Ordinal)))
        {
            await Task.Delay(20, limit.Token);
        }

        var item = JsonNode.Parse(Received().Single(m => m.Contains("conversation.item.create", StringComparison.Ordinal)))!["item"]!;
        Assert.Equal("user", (string?)item["role"]);
        Assert.Equal("HISTORY", (string?)item["content"]![0]!["text"]);
        Assert.DoesNotContain(Received(), m => m.Contains("response.create", StringComparison.Ordinal));
        Assert.Equal(0, unused.Connections);

        IReadOnlyList<string> Received() => [.. working.Requests.SelectMany(r => r.Messages)];
    }

    [Fact]
    public void Gemini_receives_the_history_at_the_end_of_the_instructions()
    {
        var options = new ZiarnoRealtimeSessionOptions
        {
            Instructions = "You are a hotel receptionist.", Continuation = new RealtimeContinuation(Previous()) { History = "HISTORY" },
        };

        var parts = GeminiLiveProtocol.Setup(options, "models/m", new GeminiLiveSettings(false, 24_000, 12_000), null)["setup"]!["systemInstruction"]!["parts"]!.AsArray();

        Assert.Equal(["You are a hotel receptionist.", "HISTORY"], parts.Select(p => (string)p!["text"]!));
    }

    /// <summary>The failed model, the excluded ones and models priced in another currency are skipped, also when their circuit is closed.</summary>
    [Fact]
    public async Task Conversation_goes_to_a_model_that_has_not_failed_and_has_the_same_currency()
    {
        await using var failed = new FaultyProvider(FaultyReply.Unauthorized());
        await using var excluded = new FaultyProvider(FaultyReply.Unauthorized());
        await using var otherCurrency = new FaultyProvider(FaultyReply.Unauthorized());
        await using var working = new FaultyProvider(FaultyReply.WebSocket(Recording().Take(2)));
        await using var host = Host([failed, excluded, otherCurrency, working], o => o.Models["rt3"].Pricing = Pricing("EUR"));
        var ai = host.GetRequiredService<IZiarno>();

        await using var session = await ai.Realtime("voice").CreateSessionAsync(new ZiarnoRealtimeSessionOptions
        {
            Continuation = new RealtimeContinuation(Previous())
            {
                ExcludedModels = ["rt2"],
                Failure = new LlmException(LlmErrorKind.QuotaExhausted, "no funds"),
            },
        }, Ct);

        Assert.Equal("rt4", session.GetService<RealtimeSessionInfo>()!.Model);
        Assert.Equal(0, failed.Connections + excluded.Connections + otherCurrency.Connections);
        Assert.Equal(LlmErrorKind.QuotaExhausted, ai.ModelStatuses().Single(s => s.Model == "rt1").LastErrorKind);
    }

    /// <summary>What is paid decides about the currency: here only the transcription, because the model is free.</summary>
    [Theory, InlineData("EUR", false), InlineData("USD", true)]
    public async Task Paid_transcription_of_a_free_model_has_the_currency_of_the_conversation(string transcription, bool taken)
    {
        await using var failed = new FaultyProvider(FaultyReply.Unauthorized());
        await using var free = new FaultyProvider(FaultyReply.WebSocket(Recording().Take(2)));
        await using var host = Host([failed, free], o =>
        {
            o.Models["rt2"].Pricing = new ModelPricing { Currency = "PLN" };
            o.Models["stt"] = new() { Provider = "p2", Model = "gpt-4o-mini-transcribe", Pricing = Pricing(transcription) };
            o.Models["stt1"] = new() { Provider = "p1", Model = "gpt-4o-mini-transcribe", Pricing = Pricing() };
            o.Realtime.Tasks["voice"].Transcription = new() { Model = "stt1", Fallback = ["stt"] };
        });

        var opening = host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(
            new ZiarnoRealtimeSessionOptions { Continuation = new RealtimeContinuation(Previous()) }, Ct);

        if (taken)
        {
            await using var session = await opening;
            Assert.Equal(("rt2", "USD"), (session.GetService<RealtimeSessionInfo>()!.Model, session.GetService<RealtimeSessionInfo>()!.Currency));
        }
        else
        {
            Assert.Equal(LlmErrorKind.Unavailable, (await Assert.ThrowsAsync<LlmException>(() => opening)).Kind);
        }
    }

    [Fact]
    public async Task Already_finished_conversations_need_no_fallback_model()
    {
        await using var unused = new FaultyProvider(FaultyReply.Unauthorized());
        await using var host = Host([unused], o => o.Realtime.Tasks["voice"].MaxTurns = 1);
        var before = Previous();
        before.AddTurn();

        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(
            new ZiarnoRealtimeSessionOptions { Continuation = new RealtimeContinuation(before) }, Ct);

        var ended = Assert.IsType<RealtimeSessionEndedMessage>(Assert.Single(await ReadAsync(session)));
        Assert.Equal(RealtimeEndReason.MaxTurns, ended.Reason);
        Assert.Equal(0, unused.Connections);
    }

    [Fact]
    public async Task Without_another_model_the_conversation_is_not_taken_over()
    {
        await using var failed = new FaultyProvider(FaultyReply.Unauthorized());
        await using var excluded = new FaultyProvider(FaultyReply.Unauthorized());
        await using var host = Host([failed, excluded]);

        var error = await Assert.ThrowsAsync<LlmException>(() => host.GetRequiredService<IZiarno>().Realtime("voice").CreateSessionAsync(
            new ZiarnoRealtimeSessionOptions { Continuation = new RealtimeContinuation(Previous()) { ExcludedModels = ["rt2"] } }, Ct));

        Assert.Equal((LlmErrorKind.Unavailable, "rt1"), (error.Kind, error.ModelAlias));
        Assert.Equal(0, failed.Connections + excluded.Connections);
    }

    /// <summary>The commit of an utterance names its conversation item, so that the transcriptions of two quick utterances can be put in order.</summary>
    [Fact]
    public void Committed_utterance_has_the_identifier_of_its_item()
    {
        var line = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "realtime-tool-call.jsonl"))
            .Single(l => l.StartsWith("{\"type\":\"input_audio_buffer.committed\"", StringComparison.Ordinal));
        using var document = System.Text.Json.JsonDocument.Parse(line);

        var message = Assert.IsType<SpeechActivityRealtimeServerMessage>(OpenAIRealtimeProtocol.ServerMessage(document.RootElement));

        Assert.Equal(ZiarnoRealtimeMessageTypes.InputAudioCommitted, message.Type);
        Assert.Equal("item_Eh8c5puP9WnDF2ZCs3DDN", message.ItemId);
        Assert.Null(message.AudioMs);
    }

    private sealed class Sink : ILlmUsageSink
    {
        public ConcurrentQueue<LlmUsageRecord> Records { get; } = new();

        public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
        {
            Records.Enqueue(record);
            return ValueTask.CompletedTask;
        }
    }
}

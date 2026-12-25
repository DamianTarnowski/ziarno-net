using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Gemini Live without an external network: the <c>setup</c> message built from the merged configuration, Live addresses, validation,
/// translation of events on recordings of real gemini-3.8-live sessions on Vertex and in the Gemini API (audio in <c>inlineData</c>
/// shortened to 64 base64 characters, the resumption handle replaced with "REDACTED", everything else unchanged), cost from
/// <c>usageMetadata</c>, and a real Ziarno session over a local WebSocket that replays a recording: tool loop, push-to-talk, and
/// resumption after a dropped connection and after <c>goAway</c>.
/// </summary>
public sealed class GeminiRealtimeTests
{
    [Fact]
    public async Task Grace_for_an_already_started_frame_expires_even_when_the_reader_never_returns()
    {
        var blocked = Signal();
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            connection.Hold = blocked.Task;
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, resumption: false);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        await WaitUntilAsync(() => server.Connections.Count == 1 && server.Connections[0].Hold == blocked.Task);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var audio = new DataContent(new byte[8 << 20], "audio/pcm;rate=16000");
        try
        {
            for (var i = 0; i < 30; i++)
            {
                var send = session.SendAsync(new InputAudioBufferAppendRealtimeClientMessage(audio), cancel.Token);
                if (await Task.WhenAny(send, Task.Delay(500, Ct)) == send)
                {
                    await send;
                    continue;
                }

                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
                var following = session.SendAsync(Chunk(3), Ct);
                var failure = await Assert.ThrowsAsync<LlmException>(() => following.WaitAsync(TimeSpan.FromSeconds(20), Ct));
                Assert.Equal(LlmErrorKind.Unavailable, failure.Kind);
                return;
            }

            Assert.Fail("No send waited for the reader.");
        }
        finally
        {
            blocked.TrySetResult();
        }
    }

    [Fact]
    public async Task A_cancelled_commit_during_a_settings_switch_keeps_the_following_audio()
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var log = new ResumeLog();
        using var provider = Host(server.Port, services: s => s.AddLogging(o => o.AddProvider(log)));
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos")
            .CreateSessionAsync(new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = false } }, Ct);
        await session.SendAsync(Chunk(1), Ct);
        var update = session.SendAsync(new SessionUpdateRealtimeClientMessage(
            new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = true } }), Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var commit = session.SendAsync(new InputAudioBufferCommitRealtimeClientMessage(), canceled.Token);
        var next = session.SendAsync(Chunk(2), Ct);
        log.OnResume = canceled.Cancel;
        release.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commit);
        await Task.WhenAll(update, next).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await session.SendAsync(Chunk(3), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Contains(ChunkText(3)));
        Assert.Equal([ChunkText(2), ChunkText(3)], Sent(server.Connections[1]));
    }

    [Fact]
    public async Task Settings_queued_behind_a_planned_switch_precede_later_messages()
    {
        var confirm = Signal();
        var handle = FixtureLines("gemini-live-vad.jsonl").First(line => line.Contains("sessionResumptionUpdate", StringComparison.Ordinal));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            if (connection.Index == 1) await confirm.Task.WaitAsync(ct);
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0) await connection.SendAsync([handle, """{"goAway":{"timeLeft":"30s"}}"""], ct);
            await connection.HoldAsync(ct);
        });
        using var log = new ResumeLog();
        using var provider = Host(server.Port, services: s => s.AddLogging(o => o.AddProvider(log)), vertex: true);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reading = ReadInBackground(session, new(), stop.Token);
        try
        {
            await WaitUntilAsync(() => server.Connections.Count == 2);
            var update = session.SendAsync(NewInstructions, Ct);
            await session.SendAsync(RealtimeLiveText("After the change"), Ct);
            var sending = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            log.OnResume = () => sending.TrySetResult(session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct));
            confirm.SetResult();

            await update.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await sending.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(30), Ct);

            Assert.Equal(3, server.Connections.Count);
            Assert.Empty(Sent(server.Connections[1]));
            await WaitUntilAsync(() => Sent(server.Connections[2]).Contains("After the change"));
        }
        finally
        {
            confirm.TrySetResult();
            await stop.CancelAsync();
            await reading;
        }
    }

    private sealed class ResumeLog : ILoggerProvider, ILogger
    {
        public Action? OnResume { get; set; }
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "LogResumed" && OnResume is { } send)
            {
                OnResume = null;
                send();
            }
        }
        public void Dispose() { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_old_socket_frame_received_during_a_settings_change_retains_its_usage_only_once(bool withOutput)
    {
        var lines = FixtureLines("gemini-live-vad.jsonl").ToArray();
        var received = Signal();
        using var release = new ManualResetEventSlim();
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync([lines.First(l => l.Contains("sessionResumptionUpdate", StringComparison.Ordinal))], ct);
                if (withOutput) await connection.SendAsync([lines.First(l => l.Contains("modelTurn", StringComparison.Ordinal))], ct);
                await connection.SendAsync([lines.First(l => l.Contains("usageMetadata", StringComparison.Ordinal))], ct);
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, vertex: true);
        using var usage = UsageScope.Begin();
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        session.GetService<GeminiLiveSession>()!.Observer = message =>
        {
            if (message.TryGetProperty("usageMetadata", out _))
            {
                received.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30), Ct);
            }
        };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        try
        {
            await received.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await session.SendAsync(NewInstructions, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);
            release.Set();
            await WaitUntilAsync(() => seen.Any(m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed));
        }
        finally
        {
            release.Set();
            await stop.CancelAsync();
            await reading;
        }

        Assert.Equal(111, Assert.Single(usage.Records, record => record.Operation == "realtime").InputTokens);
        Assert.Equal(1, session.GetService<RealtimeSessionInfo>()!.Turns);
    }

    [Fact]
    public async Task A_planned_switch_between_images_and_text_waits_for_the_whole_item()
    {
        var lines = FixtureLines("gemini-live-vad.jsonl").ToArray();
        var handle = lines.First(line => line.Contains("sessionResumptionUpdate", StringComparison.Ordinal));
        var answer = Signal();
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.WaitForAsync(3, ct);
                await connection.SendAsync([handle, """{"goAway":{"timeLeft":"30s"}}"""], ct);
                await answer.Task.WaitAsync(ct);
                await connection.SendAsync(lines.Skip(1), ct);
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        try
        {
            await session.SendAsync(QuestionWithImages("Read these."), Ct);
            await WaitUntilAsync(() => seen.Any(message => message.Type.Value == "goAway"));
            await Task.Delay(400, Ct);
            Assert.Single(server.Connections);

            await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
            var received = await server.Connections[0].WaitForAsync(4, Ct);
            Assert.Equal("Read these.", (string?)received[3]["realtimeInput"]?["text"]);
            answer.SetResult();

            await WaitUntilAsync(() => seen.Any(message => message.Type == ZiarnoRealtimeMessageTypes.SessionResumed));
            Assert.Equal(2, server.Connections.Count);
        }
        finally
        {
            answer.TrySetResult();
            await stop.CancelAsync();
            await reading;
        }
    }

    [Fact]
    public async Task Losing_the_first_connection_while_settings_change_does_not_end_the_new_session()
    {
        var (changing, release, closed) = (Signal(), Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release, script: async (connection, ct) =>
        {
            if (connection.Index == 0)
            {
                await changing.Task.WaitAsync(ct);
                connection.Abort();
                closed.TrySetResult();
            }
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        try
        {
            await WaitUntilAsync(() => seen.Any(m => m.Type == ZiarnoRealtimeMessageTypes.SessionCreated));
            var update = session.SendAsync(NewInstructions, Ct);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await Task.WhenAny(reading, Task.Delay(350, Ct));

            release.TrySetResult();
            await update.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await WaitUntilAsync(() => reading.IsCompleted || seen.Any(m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed));
            Assert.Contains(seen, m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed);
            Assert.Equal(2, server.Connections.Count);
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            await reading;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_also_silences_audio_already_queued_with_the_start_of_the_response(bool byId)
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.WaitForAsync(1, ct);
            await connection.SendAsync(FixtureLines("gemini-live-vad.jsonl"), ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var started = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseCreated, 1);
        var id = Assert.IsType<ResponseCreatedRealtimeServerMessage>(started[^1]).ResponseId;

        await session.SendAsync(new CancelResponseRealtimeClientMessage { ResponseId = byId ? id : null }, Ct);
        var rest = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseDone, 1);

        Assert.DoesNotContain(rest, message => message.Type == RealtimeServerMessageType.OutputAudioDelta);
        Assert.Equal("cancelled", Assert.IsType<ResponseCreatedRealtimeServerMessage>(rest[^1]).Status);
        Assert.Equal(111, session.GetService<RealtimeSessionInfo>()!.InputTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Committing_a_buffered_utterance_during_the_switch_to_detection_preserves_the_audio(bool more)
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos")
            .CreateSessionAsync(new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = false } }, Ct);
        await session.SendAsync(Chunk(1), Ct);
        var update = session.SendAsync(
            new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = true } }), Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var later = more ? session.SendAsync(Chunk(2), Ct) : Task.CompletedTask;
        var commit = session.SendAsync(new InputAudioBufferCommitRealtimeClientMessage(), Ct);
        release.SetResult();
        await Task.WhenAll(update, later, commit).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Contains("audioStreamEnd"));
        List<string> expected = more ? [ChunkText(1), ChunkText(2), "cisza", "audioStreamEnd"] : [ChunkText(1), "cisza", "audioStreamEnd"];
        Assert.Equal(expected, Sent(server.Connections[1]));
        Assert.Empty(Sent(server.Connections[0]));
    }

    [Fact]
    public async Task A_rejected_result_item_keeps_all_its_calls_pending()
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync([RecordedCall("a", "b").ToJsonString()], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        await ReadUntilAsync(session, m => m is ResponseOutputItemRealtimeServerMessage, 1);
        var rejected = new RealtimeConversationItem(
            [new FunctionResultContent("a", "discarded"), new FunctionResultContent("absent", "none")], role: ChatRole.Tool);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync(new CreateConversationItemRealtimeClientMessage(rejected), Ct));
        await session.SendAsync(Result("b", "second"), Ct);
        await session.SendAsync(Result("a", "first"), Ct);

        var sent = await Assert.Single(server.Connections).ReceiveUntilAsync(m => m["toolResponse"] is not null, Ct);
        Assert.Equal(["b", "a"], sent["toolResponse"]!["functionResponses"]!.AsArray().Select(r => (string?)r!["id"]));
    }

    [Fact]
    public void The_first_question_after_resumption_has_its_own_transcript()
    {
        var translator = new GeminiLiveTranslator();
        var previous = FixtureLines("gemini-live-tool-call.jsonl").First(line => line.Contains("inputTranscription", StringComparison.Ordinal));
        var first = translator.Translate(JsonSerializer.Deserialize<JsonElement>(previous))
            .OfType<InputAudioTranscriptionRealtimeServerMessage>().First();
        translator.ConnectionLost();

        var messages = Translate("gemini-live-vad.jsonl", translator);

        var question = messages.OfType<InputAudioTranscriptionRealtimeServerMessage>()
            .Single(m => m.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted);
        Assert.Equal("Ile to jest 2 + 2?", question.Transcription);
        Assert.NotEqual(first.ItemId, question.ItemId);
    }

    [Fact]
    public async Task Cancelling_at_setup_completion_does_not_publish_the_new_socket()
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.WaitForAsync(1, ct);
            await connection.SendAsync([FixtureLines("gemini-live-vad.jsonl").First()], ct);
            await connection.HoldAsync(ct);
        });
        var endpoint = new GeminiLiveEndpoint("test", new Uri($"ws://127.0.0.1:{server.Port}/live"),
            model => "models/" + model, (_, _) => Task.CompletedTask, NoThinking);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var session = new GeminiLiveSession(endpoint, "gemini-3.8-live", new RealtimeSessionOptions(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
        {
            Observer = root =>
            {
                if (root.TryGetProperty("setupComplete", out _)) stop.Cancel();
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ConnectAsync(stop.Token));
        Assert.True(stop.IsCancellationRequested);
    }

    private static readonly ModelPricing Live = new()
    {
        InputPerMillion = 0.75m, OutputPerMillion = 4.5m, AudioInputPerMillion = 3m, AudioOutputPerMillion = 12m, ImageInputPerMillion = 1m,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IEnumerable<string> FixtureLines(string name) =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)).Where(line => line.Length > 0);

    private static List<RealtimeServerMessage> Translate(string name, GeminiLiveTranslator? translator = null)
    {
        translator ??= new GeminiLiveTranslator();
        var result = new List<RealtimeServerMessage>();
        foreach (var line in FixtureLines(name))
        {
            using var document = JsonDocument.Parse(line);
            result.AddRange(translator.Translate(document.RootElement));
        }

        return result;
    }

    private static ZiarnoOptions Options(Action<RealtimeTaskOptions>? task = null, string location = "eu")
    {
        var options = new ZiarnoOptions();
        options.Providers["vertex"] = new()
        {
            Type = GoogleProvider.VertexType,
            Settings = { ["ProjectId"] = "projekt", ["Location"] = "global", ["LiveLocation"] = location },
        };
        options.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, ApiKey = "test" };
        options.Models["gemini-live"] = new() { Provider = "vertex", Model = "gemini-3.8-live", Pricing = Live };
        options.Models["rt"] = new() { Provider = "openai", Model = "gpt-realtime-2.1" };
        options.Models["transcribe"] = new() { Provider = "openai", Model = "gpt-4o-transcribe" };
        var settings = new RealtimeTaskOptions
        {
            Model = "gemini-live",
            Voice = "Aoede",
            Language = "pl-PL",
            MaxOutputTokens = 500,
            Instructions = "Mów po polsku.",
            TurnDetection = new() { Type = "server_vad", Threshold = 0.7, PrefixPaddingMs = 300, SilenceMs = 600, Interrupt = true, Eagerness = "high" },
        };
        task?.Invoke(settings);
        options.Realtime.Tasks["glos"] = settings;
        return options;
    }

    private static readonly GeminiLiveSettings NoThinking = new(Thinking: false, CompressionTriggerTokens: 24000, CompressionTargetTokens: 12000);

    // ------------------------------------------------------------ setup

    [Fact]
    public void Setup_from_task_configuration_and_code()
    {
        var route = RealtimeCatalog.Build(Options(), "glos");
        var tool = AIFunctionFactory.Create((string miasto) => "17 stopni", "pogoda", "Pogoda w mieście.");
        var merged = RealtimeCatalog.Merge(route, route.Primary, new RealtimeSessionOptions { Instructions = "Jesteś recepcją.", Tools = [tool] });
        var setup = GeminiLiveProtocol.Setup(merged, "projects/p/locations/eu/publishers/google/models/gemini-3.8-live", NoThinking, null)["setup"]!;

        Assert.Equal("projects/p/locations/eu/publishers/google/models/gemini-3.8-live", (string?)setup["model"]);
        var generation = setup["generationConfig"]!;
        Assert.Equal("AUDIO", (string?)generation["responseModalities"]![0]);
        Assert.Equal("Aoede", (string?)generation["speechConfig"]!["voiceConfig"]!["prebuiltVoiceConfig"]!["voiceName"]);
        Assert.Equal("pl-PL", (string?)generation["speechConfig"]!["languageCode"]);
        Assert.Equal(500, (int)generation["maxOutputTokens"]!);
        Assert.Null(generation["thinkingConfig"]); // rejected by gemini-3.8-live (Vertex and Gemini API)
        Assert.Equal("Mów po polsku.\n\nJesteś recepcją.", (string?)setup["systemInstruction"]!["parts"]![0]!["text"]);
        var declaration = setup["tools"]![0]!["functionDeclarations"]![0]!;
        Assert.Equal("pogoda", (string?)declaration["name"]);
        Assert.Equal("object", (string?)declaration["parametersJsonSchema"]!["type"]);
        var input = setup["realtimeInputConfig"]!;
        Assert.Equal("START_SENSITIVITY_LOW", (string?)input["automaticActivityDetection"]!["startOfSpeechSensitivity"]);
        Assert.Equal("END_SENSITIVITY_HIGH", (string?)input["automaticActivityDetection"]!["endOfSpeechSensitivity"]);
        Assert.Equal(600, (int)input["automaticActivityDetection"]!["silenceDurationMs"]!);
        Assert.Equal(300, (int)input["automaticActivityDetection"]!["prefixPaddingMs"]!);
        Assert.Equal("START_OF_ACTIVITY_INTERRUPTS", (string?)input["activityHandling"]);
        Assert.NotNull(setup["inputAudioTranscription"]);
        Assert.NotNull(setup["outputAudioTranscription"]);
        Assert.Equal(24000, (int)setup["contextWindowCompression"]!["triggerTokens"]!);
        Assert.Equal(12000, (int)setup["contextWindowCompression"]!["slidingWindow"]!["targetTokens"]!);
        Assert.Empty(setup["sessionResumption"]!.AsObject());

        // A new connection of the same conversation, with the handle.
        var resumed = GeminiLiveProtocol.Setup(merged, "models/gemini-3.8-live", NoThinking, "uchwyt")["setup"]!;
        Assert.Equal("uchwyt", (string?)resumed["sessionResumption"]!["handle"]);
    }

    [Fact]
    public void History_of_a_continued_conversation_goes_into_the_instructions()
    {
        var info = new RealtimeSessionInfo("voice", "rt", "p", "m", "USD", DateTimeOffset.UnixEpoch);
        var options = new ZiarnoRealtimeSessionOptions
        {
            Instructions = "You are the reception desk.", Continuation = new RealtimeContinuation(info) { History = "HISTORY" },
        };

        var parts = GeminiLiveProtocol.Setup(options, "models/m", NoThinking, null)["setup"]!["systemInstruction"]!["parts"]!.AsArray();

        Assert.Equal(["You are the reception desk.", "HISTORY"], parts.Select(p => (string)p!["text"]!));
    }

    [Fact]
    public void Per_model_response_limit_for_Gemini_and_OpenAI_truncation_is_skipped()
    {
        // Gemini counts audio at about 25 tokens/s together with thinking, so it has its own limit; the OpenAI fallback keeps the task limit.
        var route = RealtimeCatalog.Build(Options(t =>
        {
            t.Fallback = ["rt"];
            t.Voices["rt"] = "marin";
            t.MaxOutputTokensByModel["gemini-live"] = 2500;
            t.Truncation = new() { Type = "retention_ratio", RetentionRatio = 0.8 };
        }), "glos");
        var gemini = GeminiLiveProtocol.Setup(RealtimeCatalog.Merge(route, route.Candidates[0], null), "models/gemini-3.8-live", NoThinking, null)["setup"]!;
        Assert.Equal(2500, (int)gemini["generationConfig"]!["maxOutputTokens"]!);
        Assert.DoesNotContain("truncation", gemini.ToJsonString(), StringComparison.Ordinal); // Gemini: the provider's sliding window
        Assert.Equal(24000, (int)gemini["contextWindowCompression"]!["triggerTokens"]!);
        var openai = OpenAIRealtimeProtocol.Session(RealtimeCatalog.Merge(route, route.Candidates[1], null));
        Assert.Equal(500, (int?)openai["max_output_tokens"]);
        Assert.Equal("retention_ratio", (string?)openai["truncation"]!["type"]);
    }

    [Fact]
    public void Thinking_only_when_the_route_allows_a_level_or_budget()
    {
        var thinking = NoThinking with { Thinking = true };
        var options = new ZiarnoRealtimeSessionOptions { Reasoning = ReasoningEffort.Low };
        Assert.Equal("low", (string?)GeminiLiveProtocol.Setup(options, "models/gemini-3.1-flash-live-preview", thinking, null)["setup"]!["generationConfig"]!["thinkingConfig"]!["thinkingLevel"]);
        Assert.Equal(1024, (int)GeminiLiveProtocol.Setup(options, "projects/p/locations/us-central1/publishers/google/models/gemini-live-2.5-flash-native-audio", thinking, null)
            ["setup"]!["generationConfig"]!["thinkingConfig"]!["thinkingBudget"]!);
        Assert.Null(GeminiLiveProtocol.Setup(options, "models/gemini-3.8-live", NoThinking, null)["setup"]!["generationConfig"]!["thinkingConfig"]);
    }

    [Fact]
    public void Push_to_talk_without_interruption_and_raw_setup()
    {
        var manual = new ZiarnoRealtimeSessionOptions { TurnDetection = new() { Type = "none", Interrupt = false } };
        var input = GeminiLiveProtocol.Setup(manual, "models/m", NoThinking, null)["setup"]!["realtimeInputConfig"]!;
        Assert.True((bool)input["automaticActivityDetection"]!["disabled"]!);
        Assert.Equal("NO_INTERRUPTION", (string?)input["activityHandling"]);
        Assert.True(GeminiLiveProtocol.IsManual(null, new VoiceActivityDetectionOptions { Enabled = false }));

        // The raw setup object from code takes precedence; the model always comes from the route.
        var raw = new RealtimeSessionOptions
        {
            Voice = "Puck",
            RawRepresentationFactory = () => new JsonObject { ["model"] = "inny", ["generationConfig"] = new JsonObject { ["temperature"] = 0.2 }, ["proactivity"] = new JsonObject() },
        };
        var setup = GeminiLiveProtocol.Setup(raw, "models/gemini-3.8-live", NoThinking with { CompressionTriggerTokens = 0 }, null)["setup"]!;
        Assert.Equal("models/gemini-3.8-live", (string?)setup["model"]);
        Assert.Equal(0.2, (double)setup["generationConfig"]!["temperature"]!);
        Assert.Equal("Puck", (string?)setup["generationConfig"]!["speechConfig"]!["voiceConfig"]!["prebuiltVoiceConfig"]!["voiceName"]);
        Assert.NotNull(setup["proactivity"]);
        Assert.Null(setup["contextWindowCompression"]);
    }

    [Fact]
    public void Live_address_from_location_and_audio_sample_rate()
    {
        Assert.Equal("wss://aiplatform.eu.rep.googleapis.com/ws/google.cloud.aiplatform.v1.LlmBidiService/BidiGenerateContent", GoogleProvider.LiveUri("eu").ToString());
        Assert.Equal("aiplatform.us.rep.googleapis.com", GoogleProvider.LiveUri("us").Host);
        Assert.Equal("us-central1-aiplatform.googleapis.com", GoogleProvider.LiveUri("us-central1").Host);
        Assert.Equal("europe-west4-aiplatform.googleapis.com", GoogleProvider.LiveUri("europe-west4").Host);
        Assert.Equal("eu", GoogleProvider.LiveLocation(new ProviderOptions { Settings = { ["Location"] = "global", ["LiveLocation"] = "eu" } }));
        Assert.Equal("europe-west4", GoogleProvider.LiveLocation(new ProviderOptions { Settings = { ["Location"] = "europe-west4" } }));

        Assert.Equal(16000, GeminiLiveProtocol.InputRate("audio/pcm;rate=16000", null));
        Assert.Equal(24000, GeminiLiveProtocol.InputRate("audio/pcm", null));
        Assert.Equal(8000, GeminiLiveProtocol.InputRate("audio/pcm", new RealtimeAudioFormat("audio/pcm", 8000)));
        Assert.Equal("audio/pcm;rate=24000", (string?)GeminiLiveProtocol.Audio(new byte[4], 24000)["realtimeInput"]!["audio"]!["mimeType"]);
    }

    // ------------------------------------------------------------ validation and merging

    private static List<string> Validate(ZiarnoOptions options)
    {
        var google = new GoogleProvider(new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>());
        var openai = new OpenAIProvider();
        IZiarnoProvider For(string name) => options.Providers[name].Type == OpenAIProvider.OpenAIType ? openai : google;
        return RealtimeCatalog.Validate(
            options,
            name => For(name).SupportsRealtime(options.Providers[name]),
            name => For(name).HasBuiltInRealtimeTranscription(options.Providers[name]),
            name => For(name).ValidateRealtime(name, options.Providers[name]));
    }

    [Fact]
    public void OpenAI_task_with_Gemini_fallback_has_no_transcription_model_for_Gemini()
    {
        var options = Options(t =>
        {
            t.Model = "rt";
            t.Fallback = ["gemini-live"];
            t.Voice = "marin";
            t.Voices["gemini-live"] = "Aoede";
            t.Transcription = new() { Model = "transcribe" };
        });
        Assert.Empty(Validate(options));

        var route = RealtimeCatalog.Build(options, "glos");
        var openai = RealtimeCatalog.Merge(route, route.Candidates[0], null);
        var gemini = RealtimeCatalog.Merge(route, route.Candidates[1], null);
        Assert.Equal("marin", openai.Voice);
        Assert.Equal("gpt-4o-transcribe", openai.TranscriptionOptions!.ModelId);
        Assert.Equal("pl", openai.TranscriptionOptions.SpeechLanguage); // from Language: pl-PL
        Assert.Equal("Aoede", gemini.Voice);
        Assert.Null(gemini.TranscriptionOptions!.ModelId); // Gemini transcribes by itself
        Assert.Equal("pl-PL", gemini.Language);
    }

    /// <summary>
    /// A task that combines Gemini Live and OpenAI warns about what breaks a switch: a voice without an entry in <c>Voices</c> and an
    /// OpenAI model without input transcription. A correct configuration (voice per model, transcription) gives no warnings, and neither
    /// does a single provider.
    /// </summary>
    [Fact]
    public void Provider_switch_warns_about_voice_and_transcription()
    {
        RealtimeCatalog.Build(Options(t => t.Fallback = ["rt"]), "glos", out var mixed);
        Assert.Equal(3, mixed.Count);
        Assert.Contains(mixed, w => w.Contains("'rt' has no voice in Voices", StringComparison.Ordinal));
        Assert.Contains(mixed, w => w.Contains("'gemini-live' has no voice in Voices", StringComparison.Ordinal));
        Assert.Contains(mixed, w => w.Contains("'rt' (OpenAI/Azure) has no Transcription", StringComparison.Ordinal));

        RealtimeCatalog.Build(Options(t =>
        {
            t.Fallback = ["rt"];
            t.Voices["gemini-live"] = "Aoede";
            t.Voices["rt"] = "marin";
            t.Transcription = new() { Model = "transcribe" };
        }), "glos", out var ok);
        Assert.Empty(ok);
        RealtimeCatalog.Build(Options(), "glos", out var single);
        Assert.Empty(single);

        // Settings without a Gemini Live equivalent give a warning instead of being skipped silently.
        RealtimeCatalog.Build(Options(t =>
        {
            t.NoiseReduction = "near_field";
            t.TurnDetection!.Type = "semantic_vad";
        }), "glos", out var skipped);
        var warning = Assert.Single(skipped);
        Assert.Contains("'gemini-live' (Gemini Live) ignores: NoiseReduction, TurnDetection:Type semantic_vad", warning, StringComparison.Ordinal);

        // A voice and a limit for a model outside the task are allowed (switching by changing Model alone); a typo is a startup error.
        Assert.Empty(Validate(Options(t =>
        {
            t.Voices["rt"] = "marin";
            t.MaxOutputTokensByModel["rt"] = 600;
        })));
        Assert.Contains(Validate(Options(t => t.Voices["rt-literowka"] = "marin")),
            e => e.Contains("Voices: 'rt-literowka' is not a model of this task and does not exist in Models", StringComparison.Ordinal));
    }

    [Fact]
    public void Gemini_Live_configuration_errors()
    {
        var global = Validate(Options(location: "global"));
        Assert.Contains(global, e => e.Contains("Providers:vertex") && e.Contains("global") && e.Contains("LiveLocation"));

        var voices = Validate(Options(t => t.Voices["nieznany"] = "Puck"));
        Assert.Contains(voices, e => e.Contains("Voices") && e.Contains("nieznany"));

        var options = Options(t => t.MaxSessionCost = 1m);
        options.Models["gemini-live"].Pricing = new() { InputPerMillion = 0.75m, OutputPerMillion = 4.5m };
        Assert.Contains(Validate(options), e => e.Contains("MaxSessionCost"));

        var api = new ZiarnoOptions();
        api.Providers["gemini"] = new() { Type = GoogleProvider.GeminiApiType, Settings = { ["LiveEndpoint"] = "https://zly" } };
        var google = new GoogleProvider(new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>());
        Assert.Contains(google.Validate("gemini", api.Providers["gemini"]), e => e.Contains("LiveEndpoint"));
        Assert.Contains(google.ValidateCredentials("gemini", api.Providers["gemini"]), e => e.Contains("ApiKey"));
        // The Gemini API also has chat, not only realtime voice.
        var context = new ProviderContext("gemini", api.Providers["gemini"], new ServiceCollection().AddHttpClient().BuildServiceProvider());
        Assert.Equal("gcp.gemini", google.CreateChatClient(context).GetService<ChatClientMetadata>()?.ProviderName);
    }

    // ------------------------------------------------------------ recordings

    [Fact]
    public void Recording_VAD_transcription_audio_and_usage()
    {
        var messages = Translate("gemini-live-vad.jsonl");
        var types = messages.Select(m => m.Type).ToList();

        Assert.Equal(ZiarnoRealtimeMessageTypes.SessionCreated, types[0]);
        Assert.Equal(ZiarnoRealtimeMessageTypes.SessionUpdated, types[1]);
        var started = Assert.IsType<SpeechActivityRealtimeServerMessage>(messages[2]);
        Assert.Equal(ZiarnoRealtimeMessageTypes.SpeechStarted, started.Type);
        Assert.Equal(200, started.AudioMs);
        Assert.Equal(3800, messages.OfType<SpeechActivityRealtimeServerMessage>().Single(m => m.Type == ZiarnoRealtimeMessageTypes.SpeechStopped).AudioMs);

        // The whole utterance is committed before the response starts (Gemini does not send an end of transcription).
        var completed = types.IndexOf(RealtimeServerMessageType.InputAudioTranscriptionCompleted);
        Assert.True(completed >= 0 && completed < types.IndexOf(RealtimeServerMessageType.ResponseCreated));
        Assert.Equal("Ile to jest 2 + 2?", messages.OfType<InputAudioTranscriptionRealtimeServerMessage>().Single(m => m.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted).Transcription);
        Assert.Equal(8, types.Count(t => t == RealtimeServerMessageType.OutputAudioDelta));
        Assert.Matches("(?i)cztery", messages.OfType<OutputTextAudioRealtimeServerMessage>().Single(m => m.Type == RealtimeServerMessageType.OutputAudioTranscriptionDone).Text);

        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Single(m => m.Type == RealtimeServerMessageType.ResponseDone);
        Assert.Equal("completed", done.Status);
        var usage = done.Usage!;
        Assert.Equal(111, usage.InputTokenCount);
        Assert.Equal(79, usage.InputAudioTokenCount);
        Assert.Equal(32, usage.InputTextTokenCount);
        Assert.Equal(46 + 48, usage.OutputTokenCount); // response + thoughts
        Assert.Equal(48, usage.ReasoningTokenCount);
        Assert.Equal(33, usage.OutputAudioTokenCount);

        // Cost: text 32 × 0.75, audio 79 × 3, text output (13 + 48 thoughts) × 4.5, audio 33 × 12, per million.
        Assert.Equal(((32 * 0.75m) + (79 * 3m) + (61 * 4.5m) + (33 * 12m)) / 1_000_000m, Live.Calculate(usage));
        Assert.Equal(messages.Last().Type, RealtimeServerMessageType.ResponseDone);
    }

    [Fact]
    public void Recording_tool_call_and_two_turns()
    {
        var translator = new GeminiLiveTranslator();
        var messages = Translate("gemini-live-tool-call.jsonl", translator);

        var item = messages.OfType<ResponseOutputItemRealtimeServerMessage>().First(m => m.Item!.Contents.OfType<FunctionCallContent>().Any());
        var call = item.Item!.Contents.OfType<FunctionCallContent>().Single();
        Assert.Equal("pogoda", call.Name);
        Assert.Equal("Kraków", call.Arguments!["miasto"]?.ToString());
        Assert.True(translator.TryGetCallName(call.CallId, out var name, out var cancelled));
        Assert.Equal("pogoda", name);
        Assert.False(cancelled);
        Assert.True(translator.HasOutstandingCalls);
        translator.ResultsReady([call.CallId]);
        Assert.False(translator.HasOutstandingCalls);

        // The turn with the call ends without speech (with usage); the response with the result is the second turn.
        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone).ToList();
        Assert.Equal(2, done.Count);
        Assert.All(done, d => Assert.NotNull(d.Usage));
        Assert.Contains(done[0].Items!, i => i.Contents.OfType<FunctionCallContent>().Any());
        Assert.Equal(0, done[0].Usage!.OutputAudioTokenCount);
        Assert.True(done[1].Usage!.OutputAudioTokenCount > 0);
        Assert.Matches("(?i)17", string.Concat(messages.OfType<OutputTextAudioRealtimeServerMessage>()
            .Where(m => m.Type == RealtimeServerMessageType.OutputAudioTranscriptionDelta).Select(m => m.Text)));
        Assert.Equal("Jaka jest teraz pogoda w Krakowie?", messages.OfType<InputAudioTranscriptionRealtimeServerMessage>()
            .Single(m => m.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted).Transcription);
    }

    [Fact]
    public void Recording_barge_in_turn_cancelled_with_usage()
    {
        var messages = Translate("gemini-live-barge-in.jsonl");
        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone).ToList();

        Assert.Equal("cancelled", done[0].Status);
        Assert.Equal("turn_detected", done[0].AdditionalProperties!["status_reason"]);
        Assert.NotNull(done[0].Usage); // an interrupted turn is billed too
        Assert.Equal("completed", done[1].Status);

        // The speech signal precedes the interruption; the user's sentence closes the start of the next turn, not the interrupted one.
        var types = messages.Select(m => m.Type).ToList();
        Assert.True(types.IndexOf(ZiarnoRealtimeMessageTypes.SpeechStarted) < types.IndexOf(RealtimeServerMessageType.ResponseDone));
        var heard = types.IndexOf(RealtimeServerMessageType.InputAudioTranscriptionCompleted);
        Assert.True(heard > types.IndexOf(RealtimeServerMessageType.ResponseDone) && heard < types.LastIndexOf(RealtimeServerMessageType.ResponseCreated));
    }

    [Fact]
    public void Recording_resumption_and_Gemini_API()
    {
        var messages = Translate("gemini-live-resumption.jsonl");
        Assert.Single(messages, m => m.Type == ZiarnoRealtimeMessageTypes.SessionCreated);
        Assert.Single(messages, m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed);
        Assert.Equal(2, messages.Count(m => m.Type == RealtimeServerMessageType.ResponseDone));

        // Gemini API: output as responseTokenCount, prompt larger than the sum of modalities; the rest is counted as text.
        var api = Translate("gemini-live-api.jsonl").OfType<ResponseCreatedRealtimeServerMessage>().Single(m => m.Type == RealtimeServerMessageType.ResponseDone).Usage!;
        Assert.Equal(655, api.InputTokenCount);
        Assert.Equal(297, api.InputAudioTokenCount);
        Assert.Equal(655 - 297, api.InputTextTokenCount);
        Assert.Equal(28 + 50, api.OutputTokenCount);
        Assert.Equal(28, api.OutputAudioTokenCount);
        Assert.Equal(((358 * 0.75m) + (297 * 3m) + (50 * 4.5m) + (28 * 12m)) / 1_000_000m, Live.Calculate(api));
    }

    [Fact]
    public void Interruption_by_the_application_skips_the_rest_of_the_turn()
    {
        var translator = new GeminiLiveTranslator();
        var lines = FixtureLines("gemini-live-vad.jsonl").ToList();
        var messages = new List<RealtimeServerMessage>();
        var cancelled = false;
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line);
            messages.AddRange(translator.Translate(document.RootElement));
            if (!cancelled && messages.Any(m => m.Type == RealtimeServerMessageType.OutputAudioDelta))
            {
                cancelled = translator.CancelResponse(null);
            }
        }

        Assert.True(cancelled);
        Assert.Equal(1, messages.Count(m => m.Type == RealtimeServerMessageType.OutputAudioDelta));
        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Single(m => m.Type == RealtimeServerMessageType.ResponseDone);
        Assert.Equal("cancelled", done.Status);
        Assert.Equal("client_cancelled", done.AdditionalProperties!["status_reason"]);
        Assert.NotNull(done.Usage);
    }

    /// <summary>"Stop" while the model thinks: Gemini does not announce a response, so the one still to come is cancelled, and the next one plays.</summary>
    [Fact]
    public void Response_stopped_before_its_first_fragment_stays_silent_and_the_next_one_plays()
    {
        var translator = new GeminiLiveTranslator();
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        List<RealtimeServerMessage> Turn(IEnumerable<string> turn) => [.. turn.SelectMany(line =>
        {
            using var document = JsonDocument.Parse(line);
            return translator.Translate(document.RootElement);
        })];

        Assert.False(translator.CancelResponse(null));   // nobody has asked anything, so there is nothing to cancel
        translator.OpenUserTurn();
        Assert.True(translator.CancelResponse(null));
        var stopped = Turn(lines.Skip(1).Take(second - 1));
        translator.OpenUserTurn();
        var next = Turn(lines.Skip(second + 1));

        Assert.DoesNotContain(stopped, m => m.Type == RealtimeServerMessageType.OutputAudioDelta);
        var done = stopped.OfType<ResponseCreatedRealtimeServerMessage>().Single(m => m.Type == RealtimeServerMessageType.ResponseDone);
        Assert.Equal("cancelled", done.Status);
        Assert.Equal("client_cancelled", done.AdditionalProperties!["status_reason"]);
        Assert.NotNull(done.Usage);
        Assert.Contains(next, m => m.Type == RealtimeServerMessageType.OutputAudioDelta);
    }

    /// <summary>A question stopped on the old connection will not be answered any more, so its stop does not silence the first response on the new one.</summary>
    [Fact]
    public void Stop_does_not_outlive_the_connection()
    {
        var translator = new GeminiLiveTranslator();
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        translator.Translate(JsonDocument.Parse(lines[0]).RootElement);
        translator.OpenUserTurn();
        Assert.True(translator.CancelResponse(null));

        Assert.Empty(translator.ConnectionLost());
        translator.Translate(JsonDocument.Parse(lines[second]).RootElement);
        Assert.False(translator.CancelResponse(null));   // nobody has asked anything on the new connection yet
        var messages = lines.Skip(second + 1).SelectMany(line => translator.Translate(JsonDocument.Parse(line).RootElement)).ToList();

        Assert.Contains(messages, m => m.Type == RealtimeServerMessageType.OutputAudioDelta);
        Assert.Equal("completed", messages.OfType<ResponseCreatedRealtimeServerMessage>().Last(m => m.Type == RealtimeServerMessageType.ResponseDone).Status);
    }

    /// <summary>A new question after "stop" lifts it, and with speech detection alone a "stop" without a response does not silence what the user is just asking about.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stop_does_not_silence_the_answer_to_what_the_user_says_after_it(bool asked)
    {
        var translator = new GeminiLiveTranslator();
        if (asked)
        {
            translator.OpenUserTurn();
            Assert.True(translator.CancelResponse(null));
        }

        var messages = new List<RealtimeServerMessage>();
        foreach (var line in FixtureLines("gemini-live-vad.jsonl"))
        {
            using var document = JsonDocument.Parse(line);
            messages.AddRange(translator.Translate(document.RootElement));
            if (!asked && line.Contains("ACTIVITY_START", StringComparison.Ordinal))
            {
                Assert.False(translator.CancelResponse(null));
            }
        }

        Assert.Contains(messages, m => m.Type == RealtimeServerMessageType.OutputAudioDelta);
        Assert.Equal("completed", messages.OfType<ResponseCreatedRealtimeServerMessage>().Last(m => m.Type == RealtimeServerMessageType.ResponseDone).Status);
    }

    /// <summary>An application that passes raw frames to a browser stops playback on <c>interrupted</c>, also when the start of speech has been reported already.</summary>
    [Fact]
    public void Interruption_after_the_reported_start_of_speech_still_reaches_the_application()
    {
        var messages = Translate("gemini-live-barge-in.jsonl");

        var interruption = Assert.Single(messages, m => m.RawRepresentation is JsonElement raw
            && raw.TryGetProperty("serverContent", out var content) && content.TryGetProperty("interrupted", out _));
        Assert.Equal(RealtimeServerMessageType.RawContentOnly, interruption.Type);
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Tool_call_of_a_turn_that_the_user_interrupted_is_not_published(bool sameMessage)
    {
        // The recording of a turn with a tool call, preceded by an output fragment; the interruption comes before the call or with it.
        var translator = new GeminiLiveTranslator();
        var messages = new List<RealtimeServerMessage>();
        void Translate(string json)
        {
            using var document = JsonDocument.Parse(json);
            messages.AddRange(translator.Translate(document.RootElement));
        }

        var turns = 0;
        foreach (var line in FixtureLines("gemini-live-tool-call.jsonl"))
        {
            var next = line;
            if (line.Contains("\"toolCall\"", StringComparison.Ordinal))
            {
                Translate("""{"serverContent":{"outputTranscription":{"text":"W Krakowie jest "}}}""");
                if (sameMessage)
                {
                    var data = JsonNode.Parse(line)!;
                    data["serverContent"] = new JsonObject { ["interrupted"] = true };
                    next = data.ToJsonString();
                }
                else
                {
                    Translate("""{"serverContent":{"interrupted":true}}""");
                }
            }

            Translate(next);
            if (line.Contains("turnComplete", StringComparison.Ordinal) && ++turns == 1)
            {
                Assert.Empty(messages.OfType<ResponseOutputItemRealtimeServerMessage>().SelectMany(m => m.Item?.Contents ?? []).OfType<FunctionCallContent>());
                Assert.False(translator.HasOutstandingCalls);
                Assert.False(translator.TryGetCallName("call_122739", out _, out _));
            }
        }

        // The usage of the interrupted turn is reported, and the next turn is a normal one.
        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone).ToList();
        Assert.Equal(["cancelled", "completed"], done.Select(d => d.Status));
        Assert.All(done, d => Assert.NotNull(d.Usage));
        Assert.DoesNotContain(done[0].Items ?? [], i => i.Contents.OfType<FunctionCallContent>().Any());
    }

    private static List<RealtimeServerMessage> Translate(IEnumerable<string> lines, GeminiLiveTranslator translator)
    {
        var messages = new List<RealtimeServerMessage>();
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line);
            messages.AddRange(translator.Translate(document.RootElement));
        }

        return messages;
    }

    private static List<FunctionCallContent> Calls(IEnumerable<RealtimeServerMessage> messages) =>
        [.. messages.OfType<ResponseOutputItemRealtimeServerMessage>().SelectMany(m => m.Item?.Contents ?? []).OfType<FunctionCallContent>()];

    private static List<string?> Statuses(IEnumerable<RealtimeServerMessage> messages) =>
        [.. messages.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone).Select(m => m.Status)];

    private const string InterruptedOnly = """{"serverContent":{"interrupted":true}}""";

    [Theory]
    [InlineData(InterruptedOnly, true)]
    [InlineData("""{"usageMetadata":{"thoughtsTokenCount":10},"serverContent":{"interrupted":true}}""", true)]
    [InlineData("""{"usageMetadata":{"thoughtsTokenCount":10},"serverContent":{"interrupted":true}}""", false)]
    public void Interruption_before_the_first_output_also_applies_to_the_calls_of_the_turn(string interruption, bool afterQuestion)
    {
        // The recorded turn with a tool call; the user interrupts while the model is still thinking.
        var lines = FixtureLines("gemini-live-tool-call.jsonl").ToList();
        var call = lines.FindIndex(l => l.Contains("\"toolCall\"", StringComparison.Ordinal));
        var end = lines.FindIndex(l => l.Contains("\"turnComplete\"", StringComparison.Ordinal)) + 1;
        var translator = new GeminiLiveTranslator();

        var first = Translate([.. afterQuestion ? lines.Take(call) : lines.Take(1), interruption, .. lines.Take(end).Skip(call)], translator);

        Assert.Empty(Calls(first));
        Assert.False(translator.HasOutstandingCalls);
        Assert.Equal(["cancelled"], Statuses(first));
        Assert.NotNull(first.OfType<ResponseCreatedRealtimeServerMessage>().Last().Usage);
        Assert.True(translator.UserTurnOpen);   // the user still waits for an answer

        // The next real turn of the same recording is an ordinary one.
        var next = Translate(lines.Take(end).Skip(1), translator);
        Assert.Single(Calls(next));
        Assert.Equal(["completed"], Statuses(next));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Late_transcription_of_the_earlier_question_does_not_undo_the_interruption(bool finished)
    {
        // The recorded turn with a tool call, interrupted while the model is thinking; the transcription of the question comes only after that.
        var lines = FixtureLines("gemini-live-tool-call.jsonl").ToList();
        lines = lines.GetRange(0, lines.FindIndex(l => l.Contains("\"turnComplete\"", StringComparison.Ordinal)) + 1);
        var heard = JsonNode.Parse(lines.Single(l => l.Contains("inputTranscription", StringComparison.Ordinal)))!;
        if (finished)
        {
            heard["serverContent"]!["inputTranscription"]!["finished"] = true;
        }

        var late = lines.FindAll(l => !l.Contains("inputTranscription", StringComparison.Ordinal));
        late.InsertRange(late.FindIndex(l => l.Contains("\"toolCall\"", StringComparison.Ordinal)), [InterruptedOnly, heard.ToJsonString()]);
        var translator = new GeminiLiveTranslator();

        var first = Translate(late, translator);

        Assert.Empty(Calls(first));
        Assert.False(translator.HasOutstandingCalls);
        Assert.Equal(["cancelled"], Statuses(first));

        var next = Translate(lines.Skip(1), translator);
        Assert.Single(Calls(next));
        Assert.Equal(["completed"], Statuses(next));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Call_that_the_provider_has_already_cancelled_is_not_published(bool sameMessage)
    {
        // The recorded call with a second one next to it; the cancellation of the recorded one comes before them or in the same message.
        var lines = FixtureLines("gemini-live-tool-call.jsonl").ToList();
        lines = lines.GetRange(0, lines.FindIndex(l => l.Contains("\"turnComplete\"", StringComparison.Ordinal)) + 1);
        var at = lines.FindIndex(l => l.Contains("\"toolCall\"", StringComparison.Ordinal));
        var message = JsonNode.Parse(lines[at])!;
        var calls = message["toolCall"]!["functionCalls"]!.AsArray();
        var other = calls[0]!.DeepClone();
        other["id"] = "call_other";
        calls.Add(other);
        var cancellation = new JsonObject { ["ids"] = new JsonArray("call_122739") };
        if (sameMessage)
        {
            message["toolCallCancellation"] = cancellation;
        }
        else
        {
            lines.Insert(at++, new JsonObject { ["toolCallCancellation"] = cancellation }.ToJsonString());
        }

        lines[at] = message.ToJsonString();
        var translator = new GeminiLiveTranslator();

        var messages = Translate(lines, translator);

        Assert.Equal(["call_other"], Calls(messages).Select(c => c.CallId));
        Assert.Single(messages.OfType<ToolCallsCancelledRealtimeServerMessage>());
        Assert.False(translator.TryGetCallName("call_122739", out _, out _));
        Assert.True(translator.TryGetCallName("call_other", out _, out _));
        translator.ResultsReady(["call_other"]);
        Assert.False(translator.HasOutstandingCalls);
    }

    [Theory]
    [InlineData("voice activity", true)]
    [InlineData("voice activity", false)]
    [InlineData("transcription", false)]
    [InlineData("client input", false)]
    [InlineData("nothing", false)]
    public void Late_interruption_without_a_turn_does_not_cancel_the_next_turn(string input, bool speechFirst)
    {
        // A whole recorded turn, an interruption that comes when it is already over, and the recorded turn with a tool call.
        var translator = new GeminiLiveTranslator();
        Translate(FixtureLines("gemini-live-vad.jsonl"), translator);
        var lines = FixtureLines("gemini-live-tool-call.jsonl").Skip(1).ToList();
        lines = lines.GetRange(0, lines.FindIndex(l => l.Contains("\"turnComplete\"", StringComparison.Ordinal)) + 1);
        var start = lines.FindIndex(l => l.Contains("ACTIVITY_START", StringComparison.Ordinal));
        if (input != "voice activity")
        {
            lines.RemoveAll(l => l.Contains("voiceActivity", StringComparison.Ordinal));
        }

        if (input != "transcription")
        {
            lines.RemoveAll(l => l.Contains("inputTranscription", StringComparison.Ordinal));
        }

        lines.Insert(speechFirst ? start + 1 : 0, InterruptedOnly);
        if (input == "client input")
        {
            translator.OpenUserTurn();
            Translate(lines.Take(1), translator);
            translator.OpenUserTurn();
            lines.RemoveAt(0);
        }

        var messages = Translate(lines, translator);

        Assert.Single(Calls(messages));
        Assert.Equal(["completed"], Statuses(messages));
    }

    [Theory]
    [InlineData("gemini-live-vad.jsonl", false)]
    [InlineData("gemini-live-tool-call.jsonl", true)]
    public async Task Finished_turn_is_billed_before_its_last_events_reach_the_application(string recording, bool thoughtsOnly)
    {
        // The whole end of the turn arrives in one provider message; the application stops reading at the first event of it.
        var lines = FixtureLines(recording).Skip(1).ToList();
        lines = lines.GetRange(0, lines.FindIndex(l => l.Contains("\"turnComplete\"", StringComparison.Ordinal)) + 1);
        if (thoughtsOnly)
        {
            lines.RemoveAll(l => l.Contains("\"toolCall\"", StringComparison.Ordinal));
        }

        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync(lines, ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        using var usage = UsageScope.Begin();
        await using (var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct))
        {
            var last = thoughtsOnly ? RealtimeServerMessageType.ResponseCreated : RealtimeServerMessageType.OutputAudioDone;
            var messages = await ReadUntilAsync(session, m => m.Type == last, 1);
            Assert.DoesNotContain(messages, m => m.Type == RealtimeServerMessageType.ResponseDone);
        }

        var record = Assert.Single(usage.Records, r => r.Operation == "realtime");
        Assert.True(record.InputTokens > 0);
        Assert.True(record.Cost > 0);
    }

    [Fact]
    public async Task Turn_lost_with_the_connection_is_billed_before_its_last_events_reach_the_application()
    {
        // The recorded turn up to its last fragment, the recorded usage on its own, and then the connection drops.
        var lines = FixtureLines("gemini-live-vad.jsonl").Skip(1).ToList();
        var end = lines.FindIndex(l => l.Contains("\"turnComplete\"", StringComparison.Ordinal));
        var billed = new JsonObject { ["usageMetadata"] = JsonNode.Parse(lines[end])!["usageMetadata"]!.DeepClone() }.ToJsonString();
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync([lines.First(l => l.Contains("sessionResumptionUpdate")), .. lines.Take(end), billed], ct);
                await Task.Delay(300, ct);
                connection.Abort();
                return;
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        using var usage = UsageScope.Begin();
        await using (var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct))
        {
            await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.OutputAudioDone, 1);
        }

        Assert.True(Assert.Single(usage.Records, r => r.Operation == "realtime").InputTokens > 0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]   // only thoughts so far: usage without any output
    [InlineData(true, true)]
    public async Task Turn_lost_with_a_connection_that_cannot_be_resumed_is_billed(bool output, bool closed)
    {
        // The recorded turn without its end and the recorded usage on its own; there is no resumption handle.
        var lines = FixtureLines("gemini-live-vad.jsonl").Skip(1).ToList();
        var end = lines.FindIndex(l => l.Contains("\"turnComplete\"", StringComparison.Ordinal));
        var billed = new JsonObject { ["usageMetadata"] = JsonNode.Parse(lines[end])!["usageMetadata"]!.DeepClone() }.ToJsonString();
        var sent = output ? end : lines.FindIndex(l => l.Contains("\"modelTurn\"", StringComparison.Ordinal));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync([.. lines.Take(sent), billed], ct);
            if (closed)
            {
                await connection.CloseAsync(ct);
                await connection.HoldAsync(ct);
            }

            await Task.Delay(300, ct);
            connection.Abort();
        });
        using var provider = Host(server.Port);
        using var usage = UsageScope.Begin();
        List<RealtimeServerMessage> messages = [];
        await using (var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct))
        {
            var error = await Record.ExceptionAsync(async () =>
            {
                await foreach (var message in session.GetStreamingResponseAsync(Ct))
                {
                    messages.Add(message);
                }
            });
            Assert.Equal(closed ? null : LlmErrorKind.Unavailable, (error as LlmException)?.Kind);
        }

        Assert.Equal(["cancelled"], Statuses(messages));
        var record = Assert.Single(usage.Records, r => r.Operation == "realtime");
        Assert.True(record.InputTokens > 0);
        Assert.True(record.Cost > 0);
    }

    [Fact]
    public void Tool_call_that_arrives_after_an_interruption_is_not_published()
    {
        // The recording of a turn with a tool call, preceded by an output fragment of the same turn, so that the application can interrupt it.
        var translator = new GeminiLiveTranslator();
        var messages = new List<RealtimeServerMessage>();
        foreach (var line in FixtureLines("gemini-live-tool-call.jsonl"))
        {
            if (line.Contains("\"toolCall\"", StringComparison.Ordinal))
            {
                using var fragment = JsonDocument.Parse("{\"serverContent\":{\"outputTranscription\":{\"text\":\"W Krakowie jest \"}}}");
                messages.AddRange(translator.Translate(fragment.RootElement));
                Assert.True(translator.CancelResponse(null));
            }

            using var document = JsonDocument.Parse(line);
            messages.AddRange(translator.Translate(document.RootElement));
            if (line.Contains("turnComplete", StringComparison.Ordinal))
            {
                break;
            }
        }

        Assert.Empty(messages.OfType<ResponseOutputItemRealtimeServerMessage>().SelectMany(m => m.Item?.Contents ?? []).OfType<FunctionCallContent>());
        Assert.False(translator.TryGetCallName("call_122739", out _, out _));
        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Single(m => m.Type == RealtimeServerMessageType.ResponseDone);
        Assert.Equal("cancelled", done.Status);
        Assert.NotNull(done.Usage);
    }

    [Fact]
    public void Setup_without_tools_when_the_tool_mode_is_None()
    {
        var route = RealtimeCatalog.Build(Options(), "glos");
        var tool = AIFunctionFactory.Create((string city) => "17 degrees", "weather", "Weather in a city.");
        JsonNode Setup(ChatToolMode? mode) => GeminiLiveProtocol.Setup(
            RealtimeCatalog.Merge(route, route.Primary, new RealtimeSessionOptions { Tools = [tool], ToolMode = mode }), "models/gemini-3.8-live", NoThinking, null)["setup"]!;

        Assert.NotNull(Setup(null)["tools"]);
        Assert.Null(Setup(ChatToolMode.None)["tools"]);
    }

    [Fact]
    public void Setup_declares_only_the_required_function()
    {
        var route = RealtimeCatalog.Build(Options(), "glos");
        AITool[] tools = [AIFunctionFactory.Create((string city) => "17 degrees", "weather", "Weather."), AIFunctionFactory.Create(() => "12:00", "time", "Time.")];
        string[] Declared(ChatToolMode? mode) => [.. GeminiLiveProtocol.Setup(
            RealtimeCatalog.Merge(route, route.Primary, new RealtimeSessionOptions { Tools = tools, ToolMode = mode }), "models/gemini-3.8-live", NoThinking, null)
            ["setup"]!["tools"]!.AsArray().SelectMany(t => t!["functionDeclarations"]!.AsArray()).Select(d => (string)d!["name"]!)];

        Assert.Equal(["weather", "time"], Declared(null));
        Assert.Equal(["weather", "time"], Declared(ChatToolMode.RequireAny));
        Assert.Equal(["time"], Declared(ChatToolMode.RequireSpecific("time")));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Required_tool_is_logged_as_something_Gemini_Live_cannot_be_forced_to_call(bool required)
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.HoldAsync(ct);
        });
        var log = new WarningLog();
        using var provider = Host(server.Port, services: s => s.AddLogging(b => b.AddProvider(log)));

        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(new RealtimeSessionOptions
        {
            Tools = [AIFunctionFactory.Create(() => "12:00", "time", "Time.")], ToolMode = required ? ChatToolMode.RequireAny : ChatToolMode.Auto,
        }, Ct);

        Assert.Equal(required ? 1 : 0, log.Messages.Count(m => m.Contains("cannot be forced to call a tool", StringComparison.Ordinal)));
    }

    private sealed class WarningLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Messages.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }

    // ------------------------------------------------------------ Ziarno session over a local socket that replays a recording

    private static ServiceProvider Host(
        int port, Action<RealtimeTaskOptions>? task = null, bool resumption = true, Action<IServiceCollection>? services = null, bool vertex = false)
    {
        var collection = new ServiceCollection();
        services?.Invoke(collection);
        if (vertex)
        {
            collection.AddSingleton<IGoogleAccessTokenSource>(new StaticToken());
        }

        collection.AddZiarno(o =>
        {
            o.Providers["gemini"] = new()
            {
                Type = GoogleProvider.GeminiApiType, ApiKey = "klucz-testowy", Settings = { ["LiveEndpoint"] = $"ws://127.0.0.1:{port}/live" },
            };
            if (vertex)
            {
                o.Providers["gemini"] = new()
                {
                    Type = GoogleProvider.VertexType,
                    Settings = { ["LiveEndpoint"] = $"ws://127.0.0.1:{port}/live", ["TokenSource"] = "Application", ["ProjectId"] = "projekt-testowy" },
                };
            }

            o.Providers["gemini"].Settings["LiveResumption"] = resumption.ToString();
            o.Models["gemini-live"] = new() { Provider = "gemini", Model = "gemini-3.8-live", Pricing = Live };
            var settings = new RealtimeTaskOptions { Model = "gemini-live", Voice = "Aoede", Language = "pl-PL", MaxSessionCost = 1m };
            task?.Invoke(settings);
            o.Realtime.Tasks["glos"] = settings;
        }).AddGoogle();
        return collection.BuildServiceProvider();
    }

    /// <summary>Vertex without an ADC file: the token goes only to the local socket that replays the recording.</summary>
    private sealed class StaticToken : IGoogleAccessTokenSource
    {
        public ValueTask<string> GetAccessTokenAsync(string providerName, CancellationToken cancellationToken) => new("token-testowy");
    }

    [Fact]
    public async Task Session_over_socket_tool_loop_function_name_and_cost()
    {
        var lines = FixtureLines("gemini-live-tool-call.jsonl").Skip(1).ToList(); // the server sends setupComplete
        var firstTurnEnd = lines.FindIndex(l => l.Contains("\"turnComplete\""));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync(lines.Take(firstTurnEnd + 1), ct);
            await connection.ReceiveUntilAsync(m => m["toolResponse"] is not null, ct);
            await connection.SendAsync(lines.Skip(firstTurnEnd + 1), ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        var ai = provider.GetRequiredService<IZiarno>();
        using var usage = UsageScope.Begin();
        var calls = new List<string>();
        var pogoda = AIFunctionFactory.Create((string miasto) => { calls.Add(miasto); return "Kraków: 17 stopni."; }, "pogoda", "Pogoda.");

        await using var session = await ai.Realtime("glos").CreateSessionAsync(new RealtimeSessionOptions { Tools = [pogoda] }, Ct);
        var messages = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseDone, count: 2);

        Assert.Equal(["Kraków"], calls);
        var connection = Assert.Single(server.Connections);
        Assert.Equal("klucz-testowy", connection.Headers["x-goog-api-key"]);
        var setup = connection.Received[0]["setup"]!;
        Assert.Equal("models/gemini-3.8-live", (string?)setup["model"]);
        Assert.Equal("pogoda", (string?)setup["tools"]![0]!["functionDeclarations"]![0]!["name"]);
        var functionResponse = connection.Received.Single(m => m["toolResponse"] is not null)["toolResponse"]!["functionResponses"]![0]!;
        Assert.Equal("pogoda", (string?)functionResponse["name"]); // MEAI does not pass the name; Ziarno remembers it from toolCall
        Assert.StartsWith("call_", (string?)functionResponse["id"]);
        Assert.Equal("Kraków: 17 stopni.", (string?)functionResponse["response"]!["output"]);

        // Two turns = two records priced from the price list; transcription is part of the model, so it has no separate record.
        Assert.Equal(["realtime", "realtime"], usage.Records.Select(r => r.Operation));
        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone).ToList();
        Assert.Equal(Live.Calculate(done[0].Usage), usage.Records[0].Cost);
        Assert.Equal(Live.Calculate(done[1].Usage), usage.Records[1].Cost);
        Assert.Equal(usage.TotalCost, session.GetService<RealtimeSessionInfo>()!.Cost);
    }

    [Fact]
    public async Task Push_to_talk_and_text_over_socket()
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, t => t.TurnDetection = new() { Type = "none" });
        var ai = provider.GetRequiredService<IZiarno>();
        await using var session = await ai.Realtime("glos").CreateSessionAsync(cancellationToken: Ct);

        await session.SendAsync(new InputAudioBufferAppendRealtimeClientMessage(new DataContent(new byte[] { 9, 9 }, "audio/pcm")), Ct);
        await session.SendAsync(new ClearInputAudioBufferRealtimeClientMessage(), Ct); // empty push: nothing is sent
        await session.SendAsync(new InputAudioBufferAppendRealtimeClientMessage(new DataContent(new byte[] { 1, 2 }, "audio/pcm")), Ct);
        await session.SendAsync(new InputAudioBufferAppendRealtimeClientMessage(new DataContent(new byte[] { 3, 4 }, "audio/pcm;rate=16000")), Ct);
        await session.SendAsync(new InputAudioBufferCommitRealtimeClientMessage(), Ct);
        await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct); // Gemini responds by itself: nothing is sent
        await session.SendAsync(RealtimeLiveText("Przywitaj gościa."), Ct);
        await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);

        var connection = Assert.Single(server.Connections);
        var received = await connection.WaitForAsync(6, Ct);
        Assert.True((bool)received[0]["setup"]!["realtimeInputConfig"]!["automaticActivityDetection"]!["disabled"]!);
        Assert.NotNull(received[1]["realtimeInput"]!["activityStart"]);
        Assert.Equal(Convert.ToBase64String([1, 2]), (string?)received[2]["realtimeInput"]!["audio"]!["data"]);
        Assert.Equal("audio/pcm;rate=24000", (string?)received[2]["realtimeInput"]!["audio"]!["mimeType"]);
        Assert.Equal(Convert.ToBase64String([3, 4]), (string?)received[3]["realtimeInput"]!["audio"]!["data"]);
        Assert.Equal("audio/pcm;rate=16000", (string?)received[3]["realtimeInput"]!["audio"]!["mimeType"]); // the sample rate of the chunk is kept
        Assert.NotNull(received[4]["realtimeInput"]!["activityEnd"]);
        Assert.Equal("Przywitaj gościa.", (string?)received[5]["realtimeInput"]!["text"]);
        Assert.DoesNotContain(received, m => m.ToJsonString().Contains(Convert.ToBase64String([9, 9]), StringComparison.Ordinal));
    }

    /// <summary>
    /// Dropped connection (the server aborts TCP after the first turn): the session reconnects with the handle from
    /// <c>sessionResumptionUpdate</c>, and the application receives <c>SessionResumed</c> and the second turn from the new connection.
    /// </summary>
    [Fact]
    public async Task Resumption_with_handle_after_dropped_connection_over_socket()
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync(lines.Skip(1).Take(second - 1), ct);
                await Task.Delay(100, ct);
                connection.Abort();
                return;
            }

            await connection.SendAsync(lines.Skip(second + 1), ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        var ai = provider.GetRequiredService<IZiarno>();
        using var usage = UsageScope.Begin();

        await using var session = await ai.Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var messages = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseDone, count: 2);

        Assert.Equal(2, server.Connections.Count);
        Assert.Empty(server.Connections[0].Received[0]["setup"]!["sessionResumption"]!.AsObject());
        Assert.Equal("REDACTED", (string?)server.Connections[1].Received[0]["setup"]!["sessionResumption"]!["handle"]);
        Assert.Single(messages, m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed);
        Assert.Equal(1, session.GetService<RealtimeSessionInfo>()!.Resumptions);
        Assert.Equal(2, usage.Records.Count); // limits and cost are counted across both connections
    }

    /// <summary>
    /// Announced end of the connection (<c>goAway</c>, a control message inserted into the recording before the end of the turn): the
    /// session switches after <c>turnComplete</c>, not in the middle of an utterance; messages sent after the switch use the new connection.
    /// </summary>
    [Fact]
    public async Task GoAway_switches_after_the_turn_ends()
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        // First connection: the handle (in a real session it arrives after every turn), then a turn with goAway before turnComplete.
        var firstTurn = lines.Skip(1).Take(second - 1).ToList();
        var turnEnd = firstTurn.FindIndex(l => l.Contains("\"turnComplete\""));
        firstTurn.Insert(turnEnd, "{\"goAway\":{\"timeLeft\":\"5s\"}}");
        firstTurn.Insert(0, lines.First(l => l.Contains("sessionResumptionUpdate")));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync(firstTurn, ct);
                await connection.HoldAsync(ct);
                return;
            }

            await connection.ReceiveUntilAsync(m => m["realtimeInput"]?["text"] is not null, ct);
            await connection.SendAsync(lines.Skip(second + 1), ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        var ai = provider.GetRequiredService<IZiarno>();

        await using var session = await ai.Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var reading = ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseDone, count: 2);
        // Wait for the switch on the client side (SessionResumed read), not only for the server to accept the second connection:
        // between the accept and setupComplete the client still writes to the old socket, so the text went to connection 0
        // and the test hung for 20 s (about once in 14 runs under load).
        await WaitUntilAsync(() => server.Connections.Count == 2 && session.GetService<RealtimeSessionInfo>()!.Resumptions == 1);
        await session.SendAsync(RealtimeLiveText("Jakie jest moje ulubione miasto?"), Ct);
        await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        var messages = await reading;

        var types = messages.Select(m => m.Type).ToList();
        Assert.True(types.IndexOf(ZiarnoRealtimeMessageTypes.SessionResumed) > types.IndexOf(RealtimeServerMessageType.ResponseDone));
        Assert.Equal("completed", messages.OfType<ResponseCreatedRealtimeServerMessage>().First(m => m.Type == RealtimeServerMessageType.ResponseDone).Status);
        Assert.Equal("REDACTED", (string?)server.Connections[1].Received[0]["setup"]!["sessionResumption"]!["handle"]);
        Assert.DoesNotContain(server.Connections[0].Received, m => m["realtimeInput"]?["text"] is not null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_resumption_does_not_open_a_second_connection_after_failure_or_goAway(bool goAway)
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, line => line.Contains("\"setupComplete\""));
        var first = lines.Skip(1).Take(second - 1).ToList();
        if (goAway)
            first.Insert(first.FindIndex(line => line.Contains("\"turnComplete\"")), "{\"goAway\":{\"timeLeft\":\"5s\"}}");
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync(first, ct);
            await Task.Delay(100, ct);
            connection.Abort();
        });
        using var services = Host(server.Port, task => task.InvokeTools = false, resumption: false);
        await using var session = await services.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var messages = new List<RealtimeServerMessage>();
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var message in session.GetStreamingResponseAsync(Ct)) messages.Add(message);
        });
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.Single(server.Connections);
        Assert.False(server.Connections[0].Received[0]["setup"]!.AsObject().ContainsKey("sessionResumption"));
        Assert.DoesNotContain(messages, message => message.Type == ZiarnoRealtimeMessageTypes.SessionResumed);
        Assert.Equal(0, session.GetService<RealtimeSessionInfo>()!.Resumptions);
    }

    /// <summary>
    /// The Gemini API refuses a resumption while the previous connection of the conversation is open (refusal from a live run of 2026-12-24, code 1008):
    /// after the announced end Ziarno closes the old one and resumes the conversation at the second attempt.
    /// </summary>
    [Fact]
    public async Task Session_held_by_the_old_connection_is_released_and_resumed()
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.WaitForAsync(1, ct);
            if (connection.Index == 1 && !first.Task.IsCompleted)
            {
                await connection.CloseAsync(ct, WebSocketCloseStatus.PolicyViolation, "BidiGenerateContent session is already connected to an existing client");
                return;
            }

            if (connection.Index > 1) await first.Task.WaitAsync(ct);   // the client has closed the old connection; this server may notice it later
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync([.. lines.Skip(1).Take(second - 1), "{\"goAway\":{\"timeLeft\":\"30s\"}}"], ct);
                await connection.Ended;
                first.SetResult();
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);

        await WaitUntilAsync(() => seen.Any(m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed));
        Assert.Equal(1, session.GetService<RealtimeSessionInfo>()!.Resumptions);
        Assert.Equal(3, server.Connections.Count);
        Assert.Equal("REDACTED", (string?)server.Connections[2].Received[0]["setup"]!["sessionResumption"]!["handle"]);
        await stop.CancelAsync();
        await reading;
    }

    /// <summary>
    /// The Gemini API ignores the new <c>setup</c> of a resumed conversation (live run of 2026-12-24). Before the first turn a change starts a new conversation,
    /// and later the application gets a refusal and the conversation goes on over the old connection.
    /// </summary>
    [Fact]
    public async Task Gemini_API_takes_new_settings_only_before_the_first_turn()
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync([lines.First(l => l.Contains("sessionResumptionUpdate"))], ct);
            }
            else
            {
                await connection.ReceiveUntilAsync(m => m["realtimeInput"]?["text"] is not null, ct);
                await answer.Task.WaitAsync(ct);
                await connection.SendAsync(lines.Skip(1).Take(second - 1), ct);
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        await Task.Delay(100, Ct);   // a handle from before the first turn

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Instructions = "New" }), Ct);
        var setup = server.Connections[1].Received[0]["setup"]!;
        Assert.Contains("New", setup["systemInstruction"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Null(setup["sessionResumption"]!["handle"]);

        await session.SendAsync(RealtimeLiveText("Zapamiętaj: Kraków."), Ct);
        await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        await Assert.ThrowsAsync<NotSupportedException>(   // the question that waits for its answer would be lost
            () => session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Instructions = "Later" }), Ct));
        answer.SetResult();
        await WaitUntilAsync(() => seen.Any(m => m.Type == RealtimeServerMessageType.ResponseDone));
        var error = await Assert.ThrowsAsync<NotSupportedException>(
            () => session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Instructions = "Later" }), Ct));
        Assert.Contains("Gemini API", error.Message, StringComparison.Ordinal);

        await session.SendAsync(RealtimeLiveText("Jakie jest moje ulubione miasto?"), Ct);
        await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        await WaitUntilAsync(() => server.Connections[1].Received.Count(m => m["realtimeInput"]?["text"] is not null) == 2);
        Assert.Equal(2, server.Connections.Count);
        Assert.DoesNotContain("Later", session.Options!.Instructions ?? "", StringComparison.Ordinal);
        await stop.CancelAsync();
        await reading;
    }

    /// <summary>
    /// A settings change before the first question starts a new conversation. A question sent in the meantime waits for the new connection instead of
    /// staying on the one that is being closed.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_question_reaches_the_conversation_with_the_new_settings(bool duringUpdate)
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        if (!duringUpdate)
        {
            release.SetResult();
            await update;
        }

        await session.SendAsync(RealtimeLiveText("Pierwsze pytanie"), Ct);
        var asking = session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        if (duringUpdate)
        {
            await Task.Delay(300, Ct);
            Assert.False(asking.IsCompleted);
            release.SetResult();
        }

        await update.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await asking.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await WaitUntilAsync(() => Sent(server.Connections[1]).Count == 1);
        Assert.Equal(["Pierwsze pytanie"], Sent(server.Connections[1]));
        Assert.Empty(Sent(server.Connections[0]));
        Assert.Equal(2, server.Connections.Count);
        Assert.Null(server.Connections[1].Received[0]["setup"]!["sessionResumption"]?["handle"]);
    }

    /// <summary>The provider refused the new settings: the change gets the error, and a question from that time goes over the old connection and is answered.</summary>
    [Fact]
    public async Task Question_waiting_for_refused_settings_is_answered_on_the_old_connection()
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release, refused: true, async (connection, ct) =>
        {
            await connection.ReceiveUntilAsync(m => m["realtimeInput"]?["text"] is not null, ct);
            await connection.SendAsync(lines.Skip(1).Take(second - 1), ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await session.SendAsync(RealtimeLiveText("Pierwsze pytanie"), Ct);
        var asking = session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);

        release.SetResult();
        await Assert.ThrowsAsync<LlmException>(() => update.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await asking.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => seen.Any(m => m.Type == RealtimeServerMessageType.ResponseDone));
        Assert.Equal(["Pierwsze pytanie"], Sent(server.Connections[0]));
        Assert.DoesNotContain("Nowe", session.Options!.Instructions ?? "", StringComparison.Ordinal);
        Assert.Equal(0, session.GetService<RealtimeSessionInfo>()!.Resumptions);
        await stop.CancelAsync();
        await reading;
    }

    /// <summary>A cancelled message stops waiting for the new connection and sends nothing, and the next one goes on.</summary>
    [Fact]
    public async Task Cancelling_a_question_that_waits_for_the_new_settings_leaves_the_next_one()
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await session.SendAsync(RealtimeLiveText("Anulowane"), Ct);
        var cancelled = session.SendAsync(new CreateResponseRealtimeClientMessage(), cancel.Token);
        await session.SendAsync(RealtimeLiveText("Zostaje"), Ct);
        var kept = session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.False(kept.IsCompleted);
        release.SetResult();
        await update.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await kept.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Count > 0);
        Assert.Equal(["Zostaje"], Sent(server.Connections[1]));
        Assert.Empty(Sent(server.Connections[0]));
    }

    /// <summary>Microphone audio, a question and the end of an utterance from the time of the change go over the new connection in the order of the calls.</summary>
    [Fact]
    public async Task Messages_that_wait_for_the_new_settings_keep_their_order()
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        List<Task> sends = [.. Enumerable.Range(0, 10).Select(i => session.SendAsync(Chunk(i), Ct))];
        sends.Add(session.SendAsync(RealtimeLiveText("Pytanie"), Ct));
        sends.Add(session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct));
        sends.AddRange(Enumerable.Range(10, 10).Select(i => session.SendAsync(Chunk(i), Ct)));
        sends.Add(session.SendAsync(new InputAudioBufferCommitRealtimeClientMessage(), Ct));
        release.SetResult();
        await update.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Task.WhenAll(sends).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Count == 23);
        List<string> expected = [.. Enumerable.Range(0, 10).Select(ChunkText), "Pytanie", .. Enumerable.Range(10, 10).Select(ChunkText), "cisza", "audioStreamEnd"];
        Assert.Equal(expected, Sent(server.Connections[1]));
        Assert.Empty(Sent(server.Connections[0]));
    }

    /// <summary>
    /// Speech sent before the change, which the provider reports only during the connecting: the conversation has already started, so the change is refused
    /// and the waiting question goes over the old connection.
    /// </summary>
    [Fact]
    public async Task Speech_reported_while_the_settings_change_keeps_the_conversation()
    {
        var speech = FixtureLines("gemini-live-vad.jsonl").First(l => l.Contains("ACTIVITY_START"));
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release, script: async (connection, ct) =>
        {
            if (connection.Index == 0)
            {
                await changing.Task.WaitAsync(ct);
                await connection.SendAsync([speech], ct);
            }
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        var update = session.SendAsync(NewInstructions, Ct);
        await WaitUntilAsync(() => seen.Any(m => m.Type == ZiarnoRealtimeMessageTypes.SpeechStarted));
        await session.SendAsync(RealtimeLiveText("Pytanie"), Ct);
        var asking = session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);

        release.SetResult();
        await Assert.ThrowsAsync<NotSupportedException>(() => update.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await asking.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[0]).Count == 1);
        Assert.Equal(["Pytanie"], Sent(server.Connections[0]));
        Assert.Empty(Sent(server.Connections[1]));
        await stop.CancelAsync();
        await reading;
    }

    /// <summary>An utterance that waited for a change of the mode is sent the way the new mode takes it: turn boundaries only in push-to-talk.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Utterance_that_waits_for_another_turn_detection_is_sent_in_the_new_mode(bool toManual)
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos")
            .CreateSessionAsync(new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = toManual } }, Ct);
        var update = session.SendAsync(
            new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = !toManual } }), Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var audio = session.SendAsync(Chunk(1), Ct);
        var commit = session.SendAsync(new InputAudioBufferCommitRealtimeClientMessage(), Ct);
        release.SetResult();
        await Task.WhenAll(update, audio, commit).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Count == 3);
        List<string> expected = toManual ? ["activityStart", ChunkText(1), "activityEnd"] : [ChunkText(1), "cisza", "audioStreamEnd"];
        Assert.Equal(expected, Sent(server.Connections[1]));
    }

    /// <summary>After a switch to speech detection nobody commits an utterance any more, so the chunks from the time of the change go at once.</summary>
    [Fact]
    public async Task Audio_sent_while_push_to_talk_is_being_turned_off_reaches_the_new_connection()
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos")
            .CreateSessionAsync(new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = false } }, Ct);
        await session.SendAsync(Chunk(1), Ct);   // an utterance that was not committed before the change is lost together with the mode
        var update = session.SendAsync(
            new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = true } }), Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Task[] sends = [session.SendAsync(Chunk(2), Ct), session.SendAsync(Chunk(3), Ct)];

        release.SetResult();
        await Task.WhenAll([update, .. sends]).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await session.SendAsync(Chunk(4), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Count == 3);
        Assert.Equal([ChunkText(2), ChunkText(3), ChunkText(4)], Sent(server.Connections[1]));
        Assert.Empty(Sent(server.Connections[0]));
    }

    /// <summary>Clearing the buffer during a settings change removes the chunks sent before it and not the later ones.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // push-to-talk already before the change
    public async Task Clearing_the_audio_during_a_settings_change_keeps_its_place(bool manualBefore)
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos")
            .CreateSessionAsync(new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = !manualBefore } }, Ct);
        var update = session.SendAsync(
            new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Instructions = "Nowe", VoiceActivityDetection = new() { Enabled = false } }), Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Task[] sends =
        [
            session.SendAsync(Chunk(1), Ct),
            session.SendAsync(new ClearInputAudioBufferRealtimeClientMessage(), Ct),
            session.SendAsync(Chunk(2), Ct),
            session.SendAsync(new InputAudioBufferCommitRealtimeClientMessage(), Ct),
        ];

        release.SetResult();
        await Task.WhenAll([update, .. sends]).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Count == 3);
        Assert.Equal(["activityStart", ChunkText(2), "activityEnd"], Sent(server.Connections[1]));
        Assert.Empty(Sent(server.Connections[0]));
    }

    /// <summary>
    /// A settings change started in the middle of an answer does not wait for its end, so a question from that time waits for the new connection,
    /// whether or not that answer has ended in the meantime.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]   // a stop during that answer concerns only that answer, as without a settings change
    public async Task Question_sent_while_the_settings_change_in_the_middle_of_a_turn_reaches_the_new_connection(bool turnEnds, bool stopped)
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        var end = lines.FindIndex(second, l => l.Contains("\"generationComplete\""));
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release, script: async (connection, ct) =>
        {
            if (connection.Index == 0)
            {
                await connection.ReceiveUntilAsync(m => m["realtimeInput"]?["text"] is not null, ct);
                await connection.SendAsync(lines.Skip(1).Take(second - 1), ct);   // the first turn and the resumption handle
                await connection.ReceiveUntilAsync(m => (string?)m["realtimeInput"]?["text"] == "Drugie", ct);
                await connection.SendAsync(lines.Skip(second + 1).Take(end - second - 1), ct);
                await changing.Task.WaitAsync(ct);
                await connection.SendAsync(turnEnds ? lines.Skip(end) : [], ct);
            }
            else
            {
                await connection.ReceiveUntilAsync(m => m["realtimeInput"]?["text"] is not null, ct);
                await connection.SendAsync(lines.Skip(second + 1), ct);
            }
        });
        using var provider = Host(server.Port, vertex: true);   // the Gemini API does not change the settings after the first question
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        int Count(RealtimeServerMessageType type) => seen.Count(m => m.Type == type);
        await AskAsync("Pierwsze");
        await WaitUntilAsync(() => Count(RealtimeServerMessageType.ResponseDone) == 1);
        await Task.Delay(100, Ct);   // the resumption handle comes right after the turn
        await AskAsync("Drugie");
        await WaitUntilAsync(() => Count(RealtimeServerMessageType.ResponseCreated) == 2);

        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await WaitUntilAsync(() => Count(RealtimeServerMessageType.ResponseDone) == (turnEnds ? 2 : 1));
        var asking = AskAsync("Trzecie");
        await Task.Delay(300, Ct);
        Assert.False(asking.IsCompleted);
        if (stopped)
        {
            await session.SendAsync(new CancelResponseRealtimeClientMessage(), Ct);
        }

        release.SetResult();
        await update.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await asking.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Count == 1);
        Assert.Equal(["Trzecie"], Sent(server.Connections[1]));
        Assert.Equal(["Pierwsze", "Drugie"], Sent(server.Connections[0]));
        Assert.Equal("REDACTED", (string?)server.Connections[1].Received[0]["setup"]!["sessionResumption"]!["handle"]);
        await WaitUntilAsync(() => Count(RealtimeServerMessageType.ResponseDone) == 3);
        Assert.Equal(["completed", turnEnds ? "completed" : "cancelled", "completed"],
            seen.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone).Select(m => m.Status!));
        await stop.CancelAsync();
        await reading;

        async Task AskAsync(string text)
        {
            await session.SendAsync(RealtimeLiveText(text), Ct);
            await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        }
    }

    /// <summary>A stop pressed while a question waits for the new connection does not wait with it, and it stops the response to that question but not to the next one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // the settings were refused: the question goes over the old connection
    public async Task Stop_reaches_the_question_that_waits_for_the_new_settings(bool refused)
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release, refused, async (connection, ct) =>
        {
            if (connection.Index == (refused ? 0 : 1))
            {
                await connection.ReceiveUntilAsync(m => (string?)m["realtimeInput"]?["text"] == "Pierwsze", ct);
                await connection.SendAsync(lines.Skip(1).Take(second - 1), ct);
                await connection.ReceiveUntilAsync(m => (string?)m["realtimeInput"]?["text"] == "Drugie", ct);
                await connection.SendAsync(lines.Skip(second + 1), ct);
            }
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        List<ResponseCreatedRealtimeServerMessage> Done() =>
            [.. seen.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone)];
        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await session.SendAsync(RealtimeLiveText("Pierwsze"), Ct);
        var asking = session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);

        await session.SendAsync(new CancelResponseRealtimeClientMessage(), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(asking.IsCompleted);
        release.SetResult();
        var error = await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(refused, error is LlmException);
        await asking.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await WaitUntilAsync(() => Done().Count == 1);
        await session.SendAsync(RealtimeLiveText("Drugie"), Ct);
        await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        await WaitUntilAsync(() => Done().Count == 2);

        Assert.Equal(["cancelled", "completed"], Done().Select(m => m.Status!));
        Assert.Equal("client_cancelled", Done()[0].AdditionalProperties!["status_reason"]);
        Assert.DoesNotContain(seen.TakeWhile(m => m != Done()[0]), m => m.Type == RealtimeServerMessageType.OutputAudioDelta);
        Assert.Contains(seen, m => m.Type == RealtimeServerMessageType.OutputAudioDelta);
        await stop.CancelAsync();
        await reading;
    }

    /// <summary>
    /// The settings change interrupted a response, and the application has not received its end yet. A stop after the next question stops the response
    /// to that question, not the earlier one, which is gone.
    /// </summary>
    [Fact]
    public async Task Stop_after_the_change_reaches_the_new_question_even_when_the_old_turn_was_not_read_to_its_end()
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        var end = lines.FindIndex(second, l => l.Contains("\"generationComplete\""));
        var stopped = Signal();
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.WaitForAsync(1, ct);
            await connection.SendAsync([lines[0]], ct);
            await connection.ReceiveUntilAsync(m => m["realtimeInput"]?["text"] is not null, ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync(lines.Skip(1).Take(second - 1), ct);
                await connection.ReceiveUntilAsync(m => (string?)m["realtimeInput"]?["text"] == "Drugie", ct);
                await connection.SendAsync(lines.Skip(second + 1).Take(end - second - 1), ct);
            }
            else
            {
                await stopped.Task.WaitAsync(ct);
                await connection.SendAsync(lines.Skip(second + 1), ct);
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, vertex: true);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        await AskAsync("Pierwsze", RealtimeServerMessageType.ResponseDone);
        await AskAsync("Drugie", RealtimeServerMessageType.ResponseCreated);   // the receiving stops in the middle of the second response

        await session.SendAsync(NewInstructions, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await SendAsync("Trzecie");
        await session.SendAsync(new CancelResponseRealtimeClientMessage(), Ct);
        stopped.SetResult();
        var rest = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseDone, 2);

        Assert.Equal(["connection_lost", "client_cancelled"], rest.OfType<ResponseCreatedRealtimeServerMessage>()
            .Where(m => m.Type == RealtimeServerMessageType.ResponseDone).Select(m => (string?)m.AdditionalProperties?["status_reason"]));

        async Task SendAsync(string text)
        {
            await session.SendAsync(RealtimeLiveText(text), Ct);
            await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        }

        async Task AskAsync(string text, RealtimeServerMessageType until)
        {
            await SendAsync(text);
            await ReadUntilAsync(session, m => m.Type == until, 1);
        }
    }

    /// <summary>A question with images and the request for a response, sent without waiting for each other, stay one question.</summary>
    [Fact]
    public async Task Question_with_images_stays_whole_when_nobody_waits_for_it()
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Task[] sends = [session.SendAsync(QuestionWithImages("Co to?"), Ct), session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct)];

        release.SetResult();
        await Task.WhenAll([update, .. sends]).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Count == 3);
        Assert.Equal(["video", "video", "Co to?"], Sent(server.Connections[1]));
    }

    /// <summary>A cancelled question with an image leaves no text: neither for the next question nor in a request for a response that has already taken it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_question_with_images_leaves_no_text_behind(bool asked)
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelled = session.SendAsync(QuestionWithImages("Anulowane"), cancel.Token);
        var early = asked ? session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct) : Task.CompletedTask;
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        await session.SendAsync(RealtimeLiveText("Zostaje"), Ct);
        var kept = session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        release.SetResult();
        await Task.WhenAll(update, early, kept).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Count > 0);
        Assert.Equal(["Zostaje"], Sent(server.Connections[1]));
    }

    /// <summary>An item with an image and a tool result is one whole: cancelled and sent again, it gives the result once; a stop silences the answer to it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Item_with_an_image_and_a_tool_result_is_cancelled_or_stopped_as_a_whole(bool stopped)
    {
        var lines = FixtureLines("gemini-live-tool-call.jsonl").Skip(1).ToList();
        var firstTurn = lines.FindIndex(l => l.Contains("\"sessionResumptionUpdate\"")) + 1;
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release, script: async (connection, ct) =>
        {
            if (connection.Index == 0)
            {
                await connection.SendAsync(lines.Take(firstTurn), ct);
            }
            else
            {
                await connection.ReceiveUntilAsync(m => m["toolResponse"] is not null, ct);
                await connection.SendAsync(lines.Skip(firstTurn), ct);
            }
        });
        using var provider = Host(server.Port, vertex: true);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        List<string?> Done() => [.. seen.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone).Select(m => m.Status)];
        await WaitUntilAsync(() => Done().Count == 1);
        await Task.Delay(100, Ct);   // the resumption handle comes right after the turn
        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        CreateConversationItemRealtimeClientMessage Item() => new(new RealtimeConversationItem(
            [new DataContent(new byte[] { 1 }, "image/png"), new FunctionResultContent("call_122739", "17 stopni")], role: ChatRole.User));

        var sending = session.SendAsync(Item(), cancel.Token);
        if (stopped)
        {
            await session.SendAsync(new CancelResponseRealtimeClientMessage(), Ct);
        }
        else
        {
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5), Ct));
            sending = session.SendAsync(Item(), Ct);
        }

        release.SetResult();
        await Task.WhenAll(update, sending).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Done().Count == 2);
        Assert.Equal(["completed", stopped ? "cancelled" : "completed"], Done());
        lock (server.Connections[1].Received)
        {
            Assert.Single(server.Connections[1].Received.Where(m => m["toolResponse"] is not null).SelectMany(m => m["toolResponse"]!["functionResponses"]!.AsArray()));
        }

        await stop.CancelAsync();
        await reading;
    }

    /// <summary>Audio without a sample rate gets the one from the settings it reaches the provider with, not the one from before the change.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Audio_sent_while_the_input_format_changes_has_the_new_rate(bool asItem)
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos")
            .CreateSessionAsync(new RealtimeSessionOptions { InputAudioFormat = new RealtimeAudioFormat("audio/pcm", 24000) }, Ct);
        var update = session.SendAsync(
            new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { InputAudioFormat = new RealtimeAudioFormat("audio/pcm", 16000) }), Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var sound = new DataContent(new byte[] { 1, 0 }, "audio/pcm");
        var sending = session.SendAsync(asItem
            ? new CreateConversationItemRealtimeClientMessage(new RealtimeConversationItem([sound], role: ChatRole.User))
            : new InputAudioBufferAppendRealtimeClientMessage(sound), Ct);

        release.SetResult();
        await Task.WhenAll(update, sending).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await WaitUntilAsync(() => Sent(server.Connections[1]).Count == 1);
        Assert.Equal("audio/pcm;rate=16000", (string?)server.Connections[1].Received[1]["realtimeInput"]!["audio"]!["mimeType"]);
    }

    private static CreateConversationItemRealtimeClientMessage QuestionWithImages(string text) => new(new RealtimeConversationItem(
        [new DataContent(new byte[] { 1 }, "image/png"), new DataContent(new byte[] { 2 }, "image/png"), new TextContent(text)], role: ChatRole.User));

    /// <summary>The end of a conversation during a settings change releases both the change and the waiting question.</summary>
    [Fact]
    public async Task Closing_the_session_releases_the_question_that_waits_for_the_new_settings()
    {
        var (changing, release) = (Signal(), Signal());
        await using var server = ServerWithHeldChange(changing, release);
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var update = session.SendAsync(NewInstructions, Ct);
        await changing.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await session.SendAsync(RealtimeLiveText("Pytanie"), Ct);
        var asking = session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);

        await session.DisposeAsync();

        await Assert.ThrowsAsync<LlmException>(() => asking.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        await update.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(2, server.Connections.Count);
    }

    private static SessionUpdateRealtimeClientMessage NewInstructions => new(new RealtimeSessionOptions { Instructions = "Nowe" });

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The connections of a settings change (from the second on) wait for <paramref name="release"/> before they are confirmed, and with
    /// <paramref name="refused"/> the provider refuses them then. <paramref name="script"/> is what follows on a confirmed connection.
    /// </summary>
    private static ReplayServer ServerWithHeldChange(
        TaskCompletionSource changing, TaskCompletionSource release, bool refused = false, Func<Connection, CancellationToken, Task>? script = null) =>
        new(async (connection, ct) =>
        {
            await connection.WaitForAsync(1, ct);
            if (connection.Index > 0)
            {
                changing.TrySetResult();
                await release.Task.WaitAsync(ct);
                if (refused)
                {
                    await connection.CloseAsync(ct, WebSocketCloseStatus.InvalidPayloadData, "Request contains an invalid argument");
                    return;
                }
            }

            await connection.SendAsync([FixtureLines("gemini-live-resumption.jsonl").First()], ct);
            if (script is not null)
            {
                await script(connection, ct);
            }

            await connection.HoldAsync(ct);
        });

    private static InputAudioBufferAppendRealtimeClientMessage Chunk(int number) =>
        new(new DataContent(new byte[] { (byte)number, 0 }, "audio/pcm;rate=16000"));

    private static string ChunkText(int number) => Convert.ToBase64String([(byte)number, 0]);

    /// <summary>What the client sent after <c>setup</c>, in order: a text, audio (base64), "cisza" (2 s at the end of an utterance) or the name of a signal.</summary>
    private static List<string> Sent(Connection connection)
    {
        lock (connection.Received)
        {
            return [.. connection.Received.Skip(1).Select(m => m["realtimeInput"]!.AsObject().Single()).Select(p => p.Key switch
            {
                "text" => p.Value!.GetValue<string>(),
                "audio" => p.Value!["data"]!.GetValue<string>() is { Length: < 100 } data ? data : "cisza",
                _ => p.Key,
            })];
        }
    }

    /// <summary>Settings refused by the provider do not come back in the next change or in the resumption after a drop; otherwise the conversation would never recover.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refused_settings_do_not_come_back_in_the_next_connection(bool dropped)
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            var setup = (await connection.WaitForAsync(1, ct))[0].ToJsonString();
            if (setup.Contains("Refused", StringComparison.Ordinal))
            {
                await connection.CloseAsync(ct, WebSocketCloseStatus.InvalidPayloadData, "Request contains an invalid argument");
                return;
            }

            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync(lines.Skip(1).Take(second - 1), ct);
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, vertex: true);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        await WaitUntilAsync(() => seen.Any(m => m.Type == RealtimeServerMessageType.ResponseDone));
        await Task.Delay(100, Ct);   // the resumption handle comes right after the turn

        await Assert.ThrowsAsync<LlmException>(() => session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Instructions = "Refused" }), Ct));
        if (dropped)
        {
            server.Connections[0].Abort();
        }
        else
        {
            await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { MaxOutputTokens = 77 }), Ct);
        }

        await WaitUntilAsync(() => seen.Any(m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed));
        var last = server.Connections[^1].Received[0].ToJsonString();
        Assert.Contains("Aoede", last, StringComparison.Ordinal);
        Assert.DoesNotContain("Refused", last, StringComparison.Ordinal);
        await stop.CancelAsync();
        await reading;
    }

    /// <summary>The connection drops while a tool is still working: the receive loop sends its result, so the send has to resume the conversation, because nobody else will.</summary>
    [Fact]
    public async Task Connection_lost_during_a_tool_is_resumed_and_the_result_goes_through()
    {
        var lines = FixtureLines("gemini-live-tool-call.jsonl").Skip(1).ToList();
        var call = lines.FindIndex(l => l.Contains("\"toolCall\"", StringComparison.Ordinal));
        var turnEnd = lines.FindIndex(l => l.Contains("\"turnComplete\"", StringComparison.Ordinal));
        var (started, broken) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync([lines.First(l => l.Contains("sessionResumptionUpdate", StringComparison.Ordinal)), .. lines.Take(call + 1)], ct);
                await started.Task.WaitAsync(ct);
                connection.Abort(reset: true);
                await Task.Delay(200, ct);
                broken.SetResult();
                return;
            }

            await connection.ReceiveUntilAsync(m => m["toolResponse"] is not null, ct);
            await connection.SendAsync(lines.Skip(turnEnd + 1), ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        var pogoda = AIFunctionFactory.Create(async (string miasto) => { started.TrySetResult(); await broken.Task; return "Kraków: 17 stopni."; }, "pogoda", "Pogoda.");
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(new RealtimeSessionOptions { Tools = [pogoda] }, Ct);

        var clock = Stopwatch.StartNew();
        var messages = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.OutputAudioDelta, count: 1);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"the conversation was silent for {clock.Elapsed.TotalSeconds:0} s");
        Assert.Single(messages, m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed);
        Assert.Equal(2, server.Connections.Count);
    }

    /// <summary>The conversation ends during a resumption: reading ends at once and not after three attempts of 15 s.</summary>
    [Fact]
    public async Task Closing_the_session_stops_the_resumption()
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            if (connection.Index == 0)
            {
                await connection.ReplyToSetupAsync(ct);
                await connection.SendAsync(lines.Skip(1).Take(second - 1), ct);
                await Task.Delay(100, ct);
                connection.Abort();
                return;
            }

            await connection.HoldAsync(ct);   // the new connection is accepted but never answered
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var reading = ReadInBackground(session, new(), Ct);
        await WaitUntilAsync(() => server.Connections.Count == 2);

        await session.DisposeAsync();

        await reading.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(2, server.Connections.Count);
    }

    /// <summary>Cancelling one send ends the wait for it and not the whole conversation.</summary>
    [Fact]
    public async Task Cancelling_one_send_keeps_the_connection()
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            connection.Hold = read.Task;
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        await WaitUntilAsync(() => server.Connections.Count == 1 && server.Connections[0].Hold == read.Task);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // Windows accepts even a large send at once while the socket buffer is empty, so only one of the next sends waits.
        var audio = new DataContent(new byte[8 << 20], "audio/pcm;rate=16000");
        Task send;
        do
        {
            send = session.SendAsync(new InputAudioBufferAppendRealtimeClientMessage(audio), cancel.Token);
        }
        while (await Task.WhenAny(send, Task.Delay(500, Ct)) == send);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        read.SetResult();
        await session.SendAsync(RealtimeLiveText("Jesteś tam?"), Ct);
        await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);

        await server.Connections[0].ReceiveUntilAsync(m => (string?)m["realtimeInput"]?["text"] == "Jesteś tam?", Ct);
        Assert.Single(server.Connections);
    }

    /// <summary>A message that has been started is finished even after a cancellation, but a server that takes nothing cannot hold the session forever.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connection_that_takes_nothing_does_not_hold_the_next_message_or_the_closing(bool close)
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            connection.Hold = never.Task;
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, resumption: false);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        await WaitUntilAsync(() => server.Connections.Count == 1 && server.Connections[0].Hold == never.Task);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var audio = new DataContent(new byte[8 << 20], "audio/pcm;rate=16000");
        Task send;
        do
        {
            send = session.SendAsync(new InputAudioBufferAppendRealtimeClientMessage(audio), cancel.Token);
        }
        while (await Task.WhenAny(send, Task.Delay(500, Ct)) == send);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);

        Task next = close ? session.DisposeAsync().AsTask() : Record.ExceptionAsync(() => session.SendAsync(RealtimeLiveText("Jesteś tam?"), Ct)).AsTask();
        await next.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        never.SetResult();
    }

    /// <summary>The caller gives no token, so only the time limit of a frame can free the messages that wait behind it.</summary>
    [Fact]
    public async Task Connection_that_takes_nothing_is_given_up_without_a_cancellation()
    {
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            connection.Hold = never.Task;
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, resumption: false);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        ((GeminiLiveSession)session.GetService(typeof(GeminiLiveSession))!).FrameTimeout = TimeSpan.FromSeconds(1);
        await WaitUntilAsync(() => server.Connections.Count == 1 && server.Connections[0].Hold == never.Task);

        var audio = new DataContent(new byte[8 << 20], "audio/pcm;rate=16000");
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                await session.SendAsync(new InputAudioBufferAppendRealtimeClientMessage(audio), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15), Ct);
            }
        });

        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        never.SetResult();
    }

    /// <summary>Reads session events in the background into <paramref name="seen"/> until the test stops reading.</summary>
    private static Task ReadInBackground(IRealtimeClientSession session, ConcurrentQueue<RealtimeServerMessage> seen, CancellationToken stop) => Task.Run(async () =>
    {
        try
        {
            await foreach (var message in session.GetStreamingResponseAsync(stop))
            {
                seen.Enqueue(message);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }, Ct);

    /// <summary>
    /// <c>goAway</c> during an open user turn (the user is speaking, has interrupted the model, or has sent text or a tool result, and the
    /// model is not responding yet): switching now would leave the question on the old connection, so the session waits for the end of the response.
    /// </summary>
    [Theory]
    [InlineData("speech")]
    [InlineData("barge-in")]
    [InlineData("text")]
    [InlineData("tool")]
    public async Task GoAway_during_an_open_user_turn_waits_for_the_model_response(string kind)
    {
        var lines = FixtureLines(kind switch
        {
            "barge-in" => "gemini-live-barge-in.jsonl",
            "tool" => "gemini-live-tool-call.jsonl",
            _ => "gemini-live-vad.jsonl",
        }).ToList();
        var handle = lines.First(l => l.Contains("sessionResumptionUpdate"));
        var answer = lines.FindLastIndex(l => l.Contains("\"turnComplete\"")) + 1;
        // How much of the recording comes before goAway: the start of speech; the interrupted model turn; nothing; the turn with the tool call.
        var before = kind switch
        {
            "speech" => lines.FindIndex(l => l.Contains("ACTIVITY_START")) + 1,
            "text" => lines.FindIndex(l => l.Contains("ACTIVITY_END")) + 1,
            _ => lines.FindIndex(l => l.Contains("\"turnComplete\"")) + 1,
        };
        var first = kind == "text" ? [] : lines.Take(before).Where(l => !l.Contains("\"setupComplete\"")).ToList();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync([handle, .. first], ct);
                if (kind is "text" or "tool")
                {
                    await connection.ReceiveUntilAsync(m => m["toolResponse"] is not null || m["realtimeInput"]?["text"] is not null, ct);
                }

                await connection.SendAsync(["{\"goAway\":{\"timeLeft\":\"30s\"}}"], ct);
                await finish.Task.WaitAsync(ct);
                await connection.SendAsync(lines.Skip(before).Take(answer - before), ct);
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        var pogoda = AIFunctionFactory.Create((string miasto) => $"{miasto}: 17 stopni.", "pogoda", "Pogoda.");
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [pogoda] }, Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        if (kind == "text")
        {
            await session.SendAsync(RealtimeLiveText("Ile to jest 2 + 2?"), Ct);
            await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        }

        await WaitUntilAsync(() => seen.Any(m => m.Type.Value == "goAway"));
        await Task.Delay(400, Ct);
        Assert.Single(server.Connections);

        finish.SetResult();
        await WaitUntilAsync(() => session.GetService<RealtimeSessionInfo>()!.Resumptions == 1);
        Assert.Equal(2, server.Connections.Count);
        var types = seen.Select(m => m.Type).ToList();
        Assert.Equal("completed", seen.OfType<ResponseCreatedRealtimeServerMessage>().Last(m => m.Type == RealtimeServerMessageType.ResponseDone).Status);
        Assert.True(types.IndexOf(ZiarnoRealtimeMessageTypes.SessionResumed) > types.LastIndexOf(RealtimeServerMessageType.ResponseDone));
        await stop.CancelAsync();
        await reading;
    }

    /// <summary>
    /// Final deadline: the user keeps speaking and the server sends nothing more after <c>goAway</c>. The session switches by itself before
    /// <c>timeLeft</c> runs out instead of waiting for the provider to close the connection.
    /// </summary>
    [Fact]
    public async Task GoAway_switches_just_before_timeLeft_despite_an_open_turn()
    {
        var lines = FixtureLines("gemini-live-vad.jsonl").ToList();
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync(
                    [lines.First(l => l.Contains("sessionResumptionUpdate")), lines.First(l => l.Contains("ACTIVITY_START")), "{\"goAway\":{\"timeLeft\":\"2.5s\"}}"], ct);
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);

        await WaitUntilAsync(() => seen.Any(m => m.Type.Value == "goAway"));
        await Task.Delay(400, Ct);
        Assert.Single(server.Connections);
        await WaitUntilAsync(() => seen.Any(m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed));
        Assert.Equal("REDACTED", (string?)server.Connections[1].Received[0]["setup"]!["sessionResumption"]!["handle"]);

        await session.SendAsync(RealtimeLiveText("Dalej rozmawiamy."), Ct);
        await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        await server.Connections[1].ReceiveUntilAsync(m => m["realtimeInput"]?["text"] is not null, Ct);
        await stop.CancelAsync();
        await reading;
    }

    /// <summary>
    /// During a planned switch (the new connection is not confirmed yet) nobody reads the old socket any more, so a send waits for the new
    /// one instead of getting lost on the old one.
    /// </summary>
    [Fact]
    public async Task A_send_during_the_switch_after_goAway_uses_the_new_connection()
    {
        var handle = FixtureLines("gemini-live-vad.jsonl").First(l => l.Contains("sessionResumptionUpdate"));
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            if (connection.Index == 1)
            {
                await confirm.Task.WaitAsync(ct);
            }

            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync([handle, "{\"goAway\":{\"timeLeft\":\"30s\"}}"], ct);
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reading = ReadInBackground(session, new(), stop.Token);
        await WaitUntilAsync(() => server.Connections.Count == 2);

        await session.SendAsync(RealtimeLiveText("Jaka jest pogoda?"), Ct);
        var sending = session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        await Task.Delay(200, Ct);
        confirm.SetResult();
        await sending;

        await server.Connections[1].ReceiveUntilAsync(m => m["realtimeInput"]?["text"] is not null, Ct);
        Assert.DoesNotContain(server.Connections[0].Received, m => m["realtimeInput"]?["text"] is not null);
        await stop.CancelAsync();
        await reading;
    }

    /// <summary>
    /// Half of a character (a cut-off emoji, <c>\ud83d</c> without its pair) in tool arguments and in a transcription does not break the
    /// conversation. The events come from a recording of a real session; the test inserts the half.
    /// </summary>
    [Fact]
    public async Task Unpaired_surrogate_from_the_provider_does_not_break_the_conversation()
    {
        const string Half = "\\ud83d";
        List<string> lines = [.. FixtureLines("gemini-live-tool-call.jsonl").Skip(1)
            .Select(l => l.Replace("\"miasto\":\"Kraków\"", $"\"miasto\":\"Kraków{Half}\"", StringComparison.Ordinal)
                .Replace("pogoda w Krakowie?", $"pogoda w Krakowie?{Half}", StringComparison.Ordinal))];
        Assert.Equal(2, lines.Count(l => l.Contains(Half, StringComparison.Ordinal)));
        var firstTurnEnd = lines.FindIndex(l => l.Contains("\"turnComplete\""));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync(lines.Take(firstTurnEnd + 1), ct);
            await connection.ReceiveUntilAsync(m => m["toolResponse"] is not null, ct);
            await connection.SendAsync(lines.Skip(firstTurnEnd + 1), ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        var calls = new List<string>();
        var pogoda = AIFunctionFactory.Create((string miasto) => { calls.Add(miasto); return "17 stopni."; }, "pogoda", "Pogoda.");

        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [pogoda] }, Ct);
        var messages = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseDone, count: 2);

        Assert.Equal(["Kraków\uFFFD"], calls);
        Assert.Contains(messages.OfType<InputAudioTranscriptionRealtimeServerMessage>(), m => m.Transcription?.Contains('\uFFFD') == true);
    }

    [Fact]
    public async Task Turn_that_ends_in_the_message_with_its_call_is_billed_before_the_application_gets_the_call()
    {
        // The recorded tool call and the recorded end of its turn (with usage) joined into one message.
        var lines = FixtureLines("gemini-live-tool-call.jsonl").Skip(1).ToList();
        var call = JsonNode.Parse(lines.Single(l => l.Contains("\"toolCall\"", StringComparison.Ordinal)))!.AsObject();
        foreach (var (name, value) in JsonNode.Parse(lines.First(l => l.Contains("\"turnComplete\"", StringComparison.Ordinal)))!.AsObject())
        {
            call[name] = value?.DeepClone();
        }

        Assert.NotNull(call["usageMetadata"]);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync([call.ToJsonString()], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        using var usage = UsageScope.Begin();
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);

        await ReadUntilAsync(session, m => m is ResponseOutputItemRealtimeServerMessage { Item: { } item } && item.Contents.Any(c => c is FunctionCallContent), count: 1);

        Assert.True(Assert.Single(usage.Records).OutputTokens > 0);
    }

    private static CreateConversationItemRealtimeClientMessage Result(string callId, string text) =>
        new(new RealtimeConversationItem([new FunctionResultContent(callId, text)], role: ChatRole.Tool));

    /// <summary>The recorded message with the call; <paramref name="ids"/> replace its call by copies with these ids.</summary>
    private static JsonObject RecordedCall(params string[] ids)
    {
        var call = JsonNode.Parse(FixtureLines("gemini-live-tool-call.jsonl").Single(l => l.Contains("\"toolCall\"", StringComparison.Ordinal)))!.AsObject();
        if (ids.Length > 0)
        {
            var calls = call["toolCall"]!["functionCalls"]!.AsArray();
            var first = calls[0]!.DeepClone();
            calls.Clear();
            foreach (var id in ids)
            {
                var copy = first.DeepClone();
                copy["id"] = id;
                calls.Add(copy);
            }
        }

        return call;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]   // the end of the turn came in the message with the call
    [InlineData(true, true)]
    public async Task Queued_call_is_not_given_out_after_the_application_cancelled_the_response(bool anotherReader, bool ended)
    {
        var message = RecordedCall();
        if (ended)
        {
            message["serverContent"] = new JsonObject { ["turnComplete"] = true };
        }

        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync(ended ? [message.ToJsonString()] : [message.ToJsonString(), """{"serverContent":{"turnComplete":true}}"""], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        List<RealtimeServerMessage> messages = [];
        if (anotherReader)
        {
            messages.AddRange(await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseCreated, 1));
            await session.SendAsync(new CancelResponseRealtimeClientMessage(), Ct);
            messages.AddRange(await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseDone, 1));
        }
        else
        {
            await foreach (var next in session.GetStreamingResponseAsync(Ct))
            {
                messages.Add(next);
                if (next.Type == RealtimeServerMessageType.ResponseCreated)
                {
                    await session.SendAsync(new CancelResponseRealtimeClientMessage(), Ct);
                }

                if (next.Type == RealtimeServerMessageType.ResponseDone)
                {
                    break;
                }
            }
        }

        Assert.Empty(Calls(messages));
        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Single(m => m.Type == RealtimeServerMessageType.ResponseDone);
        Assert.DoesNotContain(done.Items ?? [], i => i.Contents.OfType<FunctionCallContent>().Any());
    }

    [Fact]
    public async Task Call_of_the_next_response_is_given_out_after_a_cancelled_one()
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync([
                RecordedCall("a").ToJsonString(), """{"serverContent":{"turnComplete":true}}""",
                RecordedCall("b").ToJsonString(), """{"serverContent":{"turnComplete":true}}"""], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);

        var messages = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseCreated, 1);
        await session.SendAsync(new CancelResponseRealtimeClientMessage(), Ct);
        messages.AddRange(await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseDone, 2));

        Assert.Equal(["b"], Calls(messages).Select(c => c.CallId));
    }

    /// <summary>A cancellation that names a response leaves the queued calls of another one alone.</summary>
    [Fact]
    public async Task Cancelling_an_earlier_response_keeps_the_queued_call_of_the_current_one()
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync([
                RecordedCall("a").ToJsonString(), """{"serverContent":{"turnComplete":true}}""",
                RecordedCall("b").ToJsonString(), """{"serverContent":{"turnComplete":true}}"""], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);

        var messages = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseCreated, 2);
        var created = messages.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseCreated).Select(m => m.ResponseId).ToList();
        await session.SendAsync(new CancelResponseRealtimeClientMessage { ResponseId = created[0] }, Ct);
        messages.AddRange(await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.ResponseDone, 1));

        Assert.Equal(["a", "b"], Calls(messages).Select(c => c.CallId));
        Assert.Equal("completed", messages.OfType<ResponseCreatedRealtimeServerMessage>().Last().Status);
    }

    /// <summary>The provider takes the call back while its result waits behind audio that the connection has not accepted yet.</summary>
    [Fact]
    public async Task Result_waiting_to_be_sent_is_dropped_when_its_call_is_cancelled()
    {
        var cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            connection.Hold = read.Task;
            await connection.SendAsync([RecordedCall("a").ToJsonString()], ct);
            await cancel.Task.WaitAsync(ct);
            await connection.SendAsync(["""{"toolCallCancellation":{"ids":["a"]}}""", RecordedCall("b").ToJsonString()], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        await ReadUntilAsync(session, m => m is ResponseOutputItemRealtimeServerMessage, 1);

        var audio = new DataContent(new byte[8 << 20], "audio/pcm;rate=16000");
        var sends = Enumerable.Range(0, 4).Select(_ => session.SendAsync(new InputAudioBufferAppendRealtimeClientMessage(audio), Ct)).ToList();
        sends.Add(session.SendAsync(Result("a", "first"), Ct));
        Assert.False(sends[^1].IsCompleted);
        cancel.SetResult();
        await ReadUntilAsync(session, m => m is ToolCallsCancelledRealtimeServerMessage, 1);
        await ReadUntilAsync(session, m => m is ResponseOutputItemRealtimeServerMessage, 1);
        read.SetResult();
        await Task.WhenAll(sends);
        await session.SendAsync(Result("b", "second"), Ct);

        var sent = await Assert.Single(server.Connections).ReceiveUntilAsync(m => m["toolResponse"] is not null, Ct);
        Assert.Equal(["b"], sent["toolResponse"]!["functionResponses"]!.AsArray().Select(r => (string?)r!["id"]));
    }

    [Fact]
    public async Task Waiting_result_of_a_call_that_the_provider_cancelled_is_not_sent()
    {
        var cancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync([RecordedCall("a", "b").ToJsonString()], ct);
            await cancel.Task.WaitAsync(ct);
            await connection.SendAsync(["""{"toolCallCancellation":{"ids":["a"]}}"""], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        await ReadUntilAsync(session, m => m is ResponseOutputItemRealtimeServerMessage, 1);

        await session.SendAsync(Result("a", "first"), Ct);
        cancel.SetResult();
        await ReadUntilAsync(session, m => m is ToolCallsCancelledRealtimeServerMessage, 1);
        await session.SendAsync(Result("b", "second"), Ct);

        var sent = await Assert.Single(server.Connections).ReceiveUntilAsync(m => m["toolResponse"] is not null, Ct);
        Assert.Equal(["b"], sent["toolResponse"]!["functionResponses"]!.AsArray().Select(r => (string?)r!["id"]));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Usage_received_before_the_session_is_closed_during_a_receive_is_billed_once(bool output)
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            var content = output ? "\"serverContent\":{\"modelTurn\":{\"parts\":[{\"text\":\"ok\"}]}}," : "";
            await connection.SendAsync(["{" + content + "\"usageMetadata\":{\"promptTokenCount\":100,\"totalTokenCount\":100}}"], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, resumption: false);
        using var usage = UsageScope.Begin();
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.GetService<GeminiLiveSession>()!.Observer = message =>
        {
            if (message.TryGetProperty("usageMetadata", out _)) received.TrySetResult();
        };
        var reading = Task.Run(async () =>
        {
            await foreach (var _ in session.GetStreamingResponseAsync(Ct))
            {
            }
        }, Ct);

        await received.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        await session.DisposeAsync();
        await reading.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(100, Assert.Single(usage.Records, r => r.Operation == "realtime").InputTokens);
    }

    /// <summary>The app closes the session after a message was received and before it was read: its usage is paid for, but its call must not run any more.</summary>
    [Fact]
    public async Task Message_received_just_before_closing_is_billed_and_its_call_is_not_given_out()
    {
        var message = RecordedCall();
        message["usageMetadata"] = new JsonObject { ["promptTokenCount"] = 100, ["totalTokenCount"] = 100 };
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync([message.ToJsonString()], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, resumption: false);
        using var usage = UsageScope.Begin();
        var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        var closed = false;
        session.GetService<GeminiLiveSession>()!.Observer = received =>
        {
            if (received.TryGetProperty("toolCall", out _))
            {
                session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                closed = true;
            }
        };
        var seen = new ConcurrentQueue<RealtimeServerMessage>();

        await ReadInBackground(session, seen, Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        Assert.True(closed);
        Assert.Equal(100, Assert.Single(usage.Records, r => r.Operation == "realtime").InputTokens);
        Assert.DoesNotContain(seen, m => m is ResponseOutputItemRealtimeServerMessage);
    }

    /// <summary>The app stops reading in the middle of a paid answer and closes the session: the usage already received must reach the budget too.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Usage_received_before_the_reader_stopped_is_billed_once_when_the_session_closes(bool closeWhileReading)
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            await connection.SendAsync(["{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"text\":\"ok\"}]}},\"usageMetadata\":{\"promptTokenCount\":1000,\"totalTokenCount\":1000}}"], ct);
            await connection.HoldAsync(ct);
        });
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 5m));
        using var provider = Host(server.Port, resumption: false, services: s => s.AddSingleton<ILlmBudget>(budget));
        using var payer = LlmBudget.For(new BudgetSubject("firma", "osoba"));
        using var usage = UsageScope.Begin();
        var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        await foreach (var update in session.GetStreamingResponseAsync(Ct))
        {
            if (update.Type == RealtimeServerMessageType.OutputTextDelta)
            {
                if (closeWhileReading) await session.DisposeAsync();
                break;
            }
        }

        await session.DisposeAsync();

        var record = Assert.Single(usage.Records, r => r.Operation == "realtime");
        Assert.Equal(1000, record.InputTokens);
        Assert.True(record.Cost > 0);
        Assert.Equal(record.Cost, budget.Spent("firma").Today);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]   // only thoughts so far: usage without any output
    [InlineData(true, false)]
    public async Task Usage_received_before_a_cancelled_or_unreadable_receive_is_billed_once(bool unreadable, bool output)
    {
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            var content = output ? "\"serverContent\":{\"modelTurn\":{\"parts\":[{\"text\":\"ok\"}]}}," : "";
            await connection.SendAsync(["{" + content + "\"usageMetadata\":{\"promptTokenCount\":100,\"totalTokenCount\":100}}"], ct);
            if (unreadable)
            {
                await Task.Delay(300, ct);
                await connection.SendAsync(["{\"serverContent\":"], ct);
            }

            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, resumption: false);
        using var usage = UsageScope.Begin();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using (var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct))
        {
            if (!unreadable)
            {
                stop.CancelAfter(TimeSpan.FromSeconds(1));
            }

            var error = await Record.ExceptionAsync(async () =>
            {
                await foreach (var _ in session.GetStreamingResponseAsync(stop.Token))
                {
                }
            });

            if (unreadable)
            {
                Assert.IsType<System.Text.Json.JsonException>(Assert.IsType<LlmException>(error).InnerException, exactMatch: false);
            }
            else
            {
                Assert.IsAssignableFrom<OperationCanceledException>(error);
            }

            Assert.Equal(100, Assert.Single(usage.Records, r => r.Operation == "realtime").InputTokens);
        }

        Assert.Single(usage.Records, r => r.Operation == "realtime");
    }

    /// <summary>
    /// The app cancels reading just after the socket broke. Nothing is resumed for a reader that has left; the next one finds the broken
    /// connection and resumes the conversation. The usage received before the cancellation is billed once.
    /// </summary>
    [Fact]
    public async Task Reader_cancelled_on_a_broken_connection_leaves_the_resumption_to_the_next_one()
    {
        var handle = FixtureLines("gemini-live-vad.jsonl").First(l => l.Contains("sessionResumptionUpdate", StringComparison.Ordinal));
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            var usage = connection.Index == 0 ? ",\"usageMetadata\":{\"promptTokenCount\":100,\"totalTokenCount\":100}" : "";
            await connection.SendAsync([handle, "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"text\":\"ok\"}]}}" + usage + "}"], ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port);
        using var usage = UsageScope.Begin();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using (var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var message in session.GetStreamingResponseAsync(stop.Token))
                {
                    if (message.Type == RealtimeServerMessageType.OutputTextDelta)
                    {
                        ((GeminiLiveSession)session.GetService(typeof(GeminiLiveSession))!).DropConnectionForTest();
                        await stop.CancelAsync();
                    }
                }
            });

            Assert.Single(server.Connections);
            Assert.Equal(100, Assert.Single(usage.Records, r => r.Operation == "realtime").InputTokens);

            var next = await ReadUntilAsync(session, m => m.Type == RealtimeServerMessageType.OutputTextDelta, count: 1);

            Assert.Single(next, m => m.Type == ZiarnoRealtimeMessageTypes.SessionResumed);
            Assert.Equal(2, server.Connections.Count);
        }

        Assert.Equal(100, usage.Records.Where(r => r.Operation == "realtime").Sum(r => r.InputTokens));
    }

    private static CreateConversationItemRealtimeClientMessage RealtimeLiveText(string text) =>
        new(new RealtimeConversationItem([new TextContent(text)], role: ChatRole.User));

    private static async Task<List<RealtimeServerMessage>> ReadUntilAsync(IRealtimeClientSession session, Func<RealtimeServerMessage, bool> condition, int count)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var messages = new List<RealtimeServerMessage>();
        var seen = 0;
        await foreach (var message in session.GetStreamingResponseAsync(timeout.Token))
        {
            messages.Add(message);
            if (condition(message) && ++seen == count)
            {
                break;
            }
        }

        return messages;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var started = DateTime.UtcNow;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10), "condition not met within 10 s");
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>
    /// Local WebSocket server (a TCP socket with a manual handshake) that replays a recorded Gemini Live session and records what the
    /// client sent: a real connection instead of a substituted client.
    /// </summary>
    private sealed class ReplayServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public ReplayServer(Func<Connection, CancellationToken, Task> script)
        {
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                var handlers = new List<Task>();
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                        var connection = await Connection.AcceptAsync(client, Connections.Count, _stop.Token);
                        lock (Connections)
                        {
                            Connections.Add(connection);
                        }

                        handlers.Add(Task.Run(async () =>
                        {
                            try
                            {
                                await script(connection, _stop.Token);
                            }
                            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                            {
                            }
                        }));
                    }
                }
                // InvalidOperationException: Stop() before the loop enters Accept, the same race as in RealtimeBrowserTests.
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or InvalidOperationException)
                {
                }

                await Task.WhenAll(handlers);
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public List<Connection> Connections { get; } = [];

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var connection in Connections)
            {
                connection.Abort();
            }
        }
    }

    private sealed class Connection
    {
        private readonly TcpClient _client;
        private readonly WebSocket _socket;
        private readonly SemaphoreSlim _received = new(0);

        private Connection(TcpClient client, WebSocket socket, int index, Dictionary<string, string> headers)
        {
            _client = client;
            _socket = socket;
            Index = index;
            Headers = headers;
        }

        public int Index { get; }

        public Dictionary<string, string> Headers { get; }

        public List<JsonNode> Received { get; } = [];

        /// <summary>Ends when the client closes or drops this connection.</summary>
        public Task Ended { get; private set; } = Task.CompletedTask;

        /// <summary>The server reads nothing more until this ends.</summary>
        public Task Hold { get; set; } = Task.CompletedTask;

        public static async Task<Connection> AcceptAsync(TcpClient client, int index, CancellationToken ct)
        {
            var stream = client.GetStream();
            var request = new StringBuilder();
            var buffer = new byte[1];
            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(buffer, ct) == 0)
                {
                    throw new IOException("the client closed the connection before the handshake");
                }

                request.Append((char)buffer[0]);
            }

            var headers = request.ToString().Split("\r\n").Skip(1).Where(l => l.Contains(':'))
                .Select(l => l.Split(':', 2)).ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), ct);
            var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
            var connection = new Connection(client, socket, index, headers);
            connection.Ended = connection.PumpAsync(ct);
            return connection;
        }

        private async Task PumpAsync(CancellationToken ct)
        {
            var buffer = new byte[1 << 16];
            try
            {
                while (true)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _socket.ReceiveAsync(buffer, ct);
                        await Hold.WaitAsync(ct);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            return;
                        }

                        message.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    lock (Received)
                    {
                        Received.Add(JsonNode.Parse(message.ToArray())!);
                    }

                    _received.Release();
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
            {
            }
        }

        public async Task ReplyToSetupAsync(CancellationToken ct)
        {
            await WaitForAsync(1, ct);
            await SendAsync(["{\"setupComplete\":{}}"], ct);
        }

        public async Task SendAsync(IEnumerable<string> lines, CancellationToken ct)
        {
            foreach (var line in lines)
            {
                await _socket.SendAsync(Encoding.UTF8.GetBytes(line), WebSocketMessageType.Text, true, ct);
            }
        }

        public async Task<List<JsonNode>> WaitForAsync(int count, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (true)
            {
                lock (Received)
                {
                    if (Received.Count >= count)
                    {
                        return [.. Received];
                    }
                }

                await _received.WaitAsync(timeout.Token);
            }
        }

        public async Task<JsonNode> ReceiveUntilAsync(Func<JsonNode, bool> condition, CancellationToken ct)
        {
            for (var count = 1; ; count++)
            {
                var all = await WaitForAsync(count, ct);
                if (all.FirstOrDefault(condition) is { } found)
                {
                    return found;
                }
            }
        }

        public Task HoldAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

        public Task CloseAsync(CancellationToken ct, WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure, string? reason = null) =>
            _socket.CloseOutputAsync(status, reason, ct);

        /// <param name="reset">A drop that the client sees already when it sends (RST instead of an ordinary end of the connection).</param>
        public void Abort(bool reset = false)
        {
            if (reset)
            {
                _client.LingerState = new LingerOption(true, 0);
                _client.Client.Close();
            }

            _socket.Abort();
            _client.Dispose();
        }
    }

    /// <summary>Reconfiguration in the middle of a response closes the old turn, and the next response is separate and audible (also after an interruption).</summary>
    [Theory]
    [InlineData(false, "connection_lost")]
    [InlineData(true, "client_cancelled")]
    public async Task Reconfiguration_during_a_response_closes_the_old_turn(bool cancelFirst, string reason)
    {
        var lines = FixtureLines("gemini-live-resumption.jsonl").ToList();
        var second = lines.FindIndex(1, l => l.Contains("\"setupComplete\""));
        var vad = FixtureLines("gemini-live-vad.jsonl").ToList();
        // The whole first turn with the handle and the beginning of the second one (up to the first audio), without its end.
        var unfinished = vad.Skip(1).Take(vad.FindIndex(l => l.Contains("\"inlineData\""))).ToList();
        await using var server = new ReplayServer(async (connection, ct) =>
        {
            await connection.ReplyToSetupAsync(ct);
            if (connection.Index == 0)
            {
                await connection.SendAsync([.. lines.Skip(1).Take(second - 1), .. unfinished], ct);
                await connection.HoldAsync(ct);
                return;
            }

            await connection.ReceiveUntilAsync(m => m["realtimeInput"]?["text"] is not null, ct);
            await connection.SendAsync(lines.Skip(second + 1), ct);
            await connection.HoldAsync(ct);
        });
        using var provider = Host(server.Port, vertex: true);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(cancellationToken: Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new ConcurrentQueue<RealtimeServerMessage>();
        var reading = ReadInBackground(session, seen, stop.Token);
        List<ResponseCreatedRealtimeServerMessage> Of(RealtimeServerMessageType type) =>
            [.. seen.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == type)];
        bool Audio(string? id) => seen.OfType<OutputTextAudioRealtimeServerMessage>()
            .Any(m => m.Type == RealtimeServerMessageType.OutputAudioDelta && m.ResponseId == id);
        await WaitUntilAsync(() => Of(RealtimeServerMessageType.ResponseCreated) is { Count: 2 } created && Audio(created[1].ResponseId));

        if (cancelFirst)
        {
            await session.SendAsync(new CancelResponseRealtimeClientMessage(), Ct);
        }

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Instructions = "Mów krócej." }), Ct);
        await session.SendAsync(RealtimeLiveText("Jakie jest moje ulubione miasto?"), Ct);
        await session.SendAsync(new CreateResponseRealtimeClientMessage(), Ct);
        await WaitUntilAsync(() => Of(RealtimeServerMessageType.ResponseDone).Count == 3);

        var done = Of(RealtimeServerMessageType.ResponseDone);
        Assert.Equal(3, done.Select(d => d.ResponseId).Distinct().Count());
        Assert.Equal("cancelled", done[1].Status);
        Assert.Equal(reason, done[1].AdditionalProperties!["status_reason"]);
        Assert.Equal("completed", done[2].Status);
        Assert.True(Audio(done[2].ResponseId));
        await stop.CancelAsync();
        await reading;
    }
}

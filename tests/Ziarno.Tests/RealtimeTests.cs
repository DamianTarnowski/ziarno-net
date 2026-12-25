using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Budgets;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Realtime voice without a network: building <c>session.update</c> from the task configuration, mapping events on recordings of
/// real gpt-realtime-2.1 sessions (6 November 2026: a tool called by voice, a response interrupted by speech, text on
/// gpt-realtime-2.1-mini with reasoning; audio in the deltas is cut to 64 base64 characters), pricing with audio, validation
/// and session limits on a replayed recording.
/// </summary>
public sealed class RealtimeTests
{
    private static readonly ModelPricing Realtime = new()
    {
        InputPerMillion = 4.0m, CachedInputPerMillion = 0.4m, OutputPerMillion = 24m,
        AudioInputPerMillion = 32m, CachedAudioInputPerMillion = 0.4m, AudioOutputPerMillion = 64m,
    };

    private static readonly ModelPricing Transcribe = new() { InputPerMillion = 2.5m, OutputPerMillion = 10m, AudioInputPerMillion = 6m };

    private static List<RealtimeServerMessage> Fixture(string name) =>
        [.. File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", name))
            .Where(line => line.Length > 0)
            .Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                return OpenAIRealtimeProtocol.ServerMessage(document.RootElement);
            })];

    private static ZiarnoOptions Options(Action<RealtimeTaskOptions>? task = null)
    {
        var options = new ZiarnoOptions();
        options.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, ApiKey = "test" };
        options.Providers["azure"] = new() { Type = OpenAIProvider.AzureType, Endpoint = "https://x.cognitiveservices.azure.com", ApiKey = "test" };
        options.Models["rt"] = new() { Provider = "openai", Model = "gpt-realtime-2.1", Pricing = Realtime };
        options.Models["rt-eu"] = new() { Provider = "azure", Model = "gpt-realtime-2.1-eu", Pricing = Realtime };
        options.Models["transcribe"] = new() { Provider = "openai", Model = "gpt-4o-transcribe", Pricing = Transcribe };
        options.Models["transcribe-eu"] = new() { Provider = "azure", Model = "gpt-4o-transcribe", Pricing = Transcribe };
        var settings = new RealtimeTaskOptions
        {
            Model = "rt",
            Fallback = ["rt-eu"],
            Voice = "marin",
            Reasoning = "low",
            MaxOutputTokens = 500,
            NoiseReduction = "near_field",
            Instructions = "Mów po polsku.",
            Transcription = new() { Model = "transcribe", Fallback = ["transcribe-eu"], Language = "pl", Prompt = "Northwind" },
            TurnDetection = new() { Type = "server_vad", Threshold = 0.5, PrefixPaddingMs = 300, SilenceMs = 650, Interrupt = true },
        };
        task?.Invoke(settings);
        options.Realtime.Tasks["glos"] = settings;
        return options;
    }

    // ------------------------------------------------------------ session.update

    [Fact]
    public void Session_update_from_task_configuration_and_code()
    {
        var route = RealtimeCatalog.Build(Options(), "glos");
        var tool = AIFunctionFactory.Create((string miasto) => "17 stopni", "pogoda", "Pogoda w mieście.");
        var merged = RealtimeCatalog.Merge(route, route.Primary, new RealtimeSessionOptions
        {
            Instructions = "Jesteś recepcją hotelu.",
            Voice = "ash", // the configuration wins
            Tools = [tool],
            ToolMode = ChatToolMode.Auto,
            Model = "inny-model", // the model always comes from the route
        });

        var session = OpenAIRealtimeProtocol.Session(merged);

        Assert.Equal("realtime", (string?)session["type"]);
        Assert.Equal("Mów po polsku.\n\nJesteś recepcją hotelu.", (string?)session["instructions"]);
        Assert.Equal("low", (string?)session["reasoning"]!["effort"]);
        Assert.Equal(500, (int?)session["max_output_tokens"]);
        Assert.Equal("auto", (string?)session["tool_choice"]);
        var function = session["tools"]![0]!;
        Assert.Equal("function", (string?)function["type"]);
        Assert.Equal("pogoda", (string?)function["name"]);
        Assert.Equal("string", (string?)function["parameters"]!["properties"]!["miasto"]!["type"]);
        var input = session["audio"]!["input"]!;
        Assert.Equal("gpt-4o-transcribe", (string?)input["transcription"]!["model"]);
        Assert.Equal("pl", (string?)input["transcription"]!["language"]);
        Assert.Equal("Northwind", (string?)input["transcription"]!["prompt"]);
        Assert.Equal("near_field", (string?)input["noise_reduction"]!["type"]);
        var turn = input["turn_detection"]!;
        Assert.Equal("server_vad", (string?)turn["type"]);
        Assert.Equal(0.5, (double?)turn["threshold"]);
        Assert.Equal(300, (int?)turn["prefix_padding_ms"]);
        Assert.Equal(650, (int?)turn["silence_duration_ms"]);
        Assert.True((bool?)turn["interrupt_response"]);
        Assert.Equal("marin", (string?)session["audio"]!["output"]!["voice"]);
        Assert.Null(session["model"]); // the model goes in the WebSocket address
        Assert.Equal("gpt-realtime-2.1", merged.Model);
    }

    [Fact]
    public void Response_limit_per_model_and_context_truncation()
    {
        var route = RealtimeCatalog.Build(Options(t =>
        {
            t.MaxOutputTokensByModel["RT-EU"] = 2500; // the key is case-insensitive, like Voices
            t.Truncation = new() { Type = "retention_ratio", RetentionRatio = 0.8, PostInstructionsTokens = 12000 };
        }), "glos");

        // A model with an entry uses the entry (it takes precedence over code); without an entry the code applies, and without code the task.
        Assert.Equal(500, RealtimeCatalog.Merge(route, route.Candidates[0], null).MaxOutputTokens);
        Assert.Equal(700, RealtimeCatalog.Merge(route, route.Candidates[0], new RealtimeSessionOptions { MaxOutputTokens = 700 }).MaxOutputTokens);
        Assert.Equal(2500, RealtimeCatalog.Merge(route, route.Candidates[1], new RealtimeSessionOptions { MaxOutputTokens = 700 }).MaxOutputTokens);

        // The shape of the GA session field (retention_ratio 0.8 and post_instructions 12,000).
        var session = OpenAIRealtimeProtocol.Session(RealtimeCatalog.Merge(route, route.Primary, null));
        Assert.Equal("retention_ratio", (string?)session["truncation"]!["type"]);
        Assert.Equal(0.8, (double?)session["truncation"]!["retention_ratio"]);
        Assert.Equal(12000, (int?)session["truncation"]!["token_limits"]!["post_instructions"]);

        // Code takes precedence over the task; the raw field from RawRepresentationFactory takes precedence over both.
        var code = OpenAIRealtimeProtocol.Session(RealtimeCatalog.Merge(route, route.Primary,
            new ZiarnoRealtimeSessionOptions { Truncation = new() { Type = "disabled" } }));
        Assert.Equal("disabled", (string?)code["truncation"]);
        var raw = OpenAIRealtimeProtocol.Session(RealtimeCatalog.Merge(route, route.Primary,
            new ZiarnoRealtimeSessionOptions { RawRepresentationFactory = () => new JsonObject { ["truncation"] = "auto" } }));
        Assert.Equal("auto", (string?)raw["truncation"]);

        // Without a setting the field is not sent (provider default).
        Assert.Null(OpenAIRealtimeProtocol.Session(RealtimeCatalog.Merge(RealtimeCatalog.Build(Options(), "glos"), route.Primary, null))["truncation"]);

        // The sideband channel (WithCall) carries over the truncation set in code.
        var call = RealtimeCatalog.WithCall(new ZiarnoRealtimeSessionOptions { Truncation = new() { Type = "auto" } }, "rtc_1", null);
        Assert.Equal("auto", call.Truncation!.Type);

        // Invalid truncation set in code fails when the session is created instead of sending a malformed field to the provider.
        Assert.Throws<InvalidOperationException>(() => RealtimeCatalog.Merge(route, route.Primary,
            new ZiarnoRealtimeSessionOptions { Truncation = new() { Type = "retention_ratio" } }));
    }

    /// <summary>Match aliases case-insensitively even with a dictionary supplied by application code.</summary>
    [Fact]
    public void Model_voice_and_limit_lookup_ignores_alias_case_in_user_dictionaries()
    {
        var route = RealtimeCatalog.Build(Options(t =>
        {
            t.Voices = new() { ["RT-EU"] = "cedar" };
            t.MaxOutputTokensByModel = new() { ["RT-EU"] = 2500 };
        }), "glos");

        var merged = RealtimeCatalog.Merge(route, route.Candidates[1], null);

        Assert.Equal(("cedar", 2500), (merged.Voice, merged.MaxOutputTokens));
    }

    [Fact]
    public void Validation_of_the_per_model_limit_and_truncation()
    {
        var errors = RealtimeCatalog.Validate(Options(t =>
        {
            t.MaxOutputTokensByModel["obcy"] = 100;
            t.MaxOutputTokensByModel["rt-eu"] = 0;
            t.Truncation = new() { Type = "retention_ratio", RetentionRatio = 1.5, PostInstructionsTokens = -1 };
        }), _ => true);
        Assert.Contains(errors, e => e.Contains("MaxOutputTokensByModel: 'obcy' is not a model of this task", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("MaxOutputTokensByModel:rt-eu must be ≥ 1", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Truncation:RetentionRatio", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Truncation:PostInstructionsTokens", StringComparison.Ordinal));

        Assert.Contains(RealtimeCatalog.Validate(Options(t => t.Truncation = new() { Type = "sliding" }), _ => true),
            e => e.Contains("Truncation:Type", StringComparison.Ordinal));
        Assert.Contains(RealtimeCatalog.Validate(Options(t => t.Truncation = new() { Type = "auto", RetentionRatio = 0.5 }), _ => true),
            e => e.Contains("only with Type retention_ratio", StringComparison.Ordinal));
        Assert.Empty(RealtimeCatalog.Validate(Options(t =>
        {
            t.MaxOutputTokensByModel["rt-eu"] = 2500;
            t.Truncation = new() { Type = "retention_ratio", RetentionRatio = 0.5 };
        }), _ => true));
    }

    [Fact]
    public void Fallback_model_gets_the_transcription_of_its_own_provider()
    {
        var route = RealtimeCatalog.Build(Options(), "glos");

        Assert.Equal(["rt", "rt-eu"], route.Candidates.Select(c => c.ModelAlias));
        Assert.Equal("transcribe", route.Candidates[0].TranscriptionAlias);
        Assert.Equal("transcribe-eu", route.Candidates[1].TranscriptionAlias);
        Assert.Equal(1800, route.MaxSessionSeconds); // 30 min by default
        Assert.Null(route.MaxSessionCost);
    }

    [Fact]
    public void Push_to_talk_and_semantic_vad()
    {
        var route = RealtimeCatalog.Build(Options(), "glos");
        var pushToTalk = OpenAIRealtimeProtocol.Session(RealtimeCatalog.Merge(route, route.Primary,
            new RealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = false } }));
        Assert.True(((JsonObject)pushToTalk["audio"]!["input"]!).ContainsKey("turn_detection"));
        Assert.Null(pushToTalk["audio"]!["input"]!["turn_detection"]);

        var semantic = OpenAIRealtimeProtocol.Session(RealtimeCatalog.Merge(route, route.Primary,
            new ZiarnoRealtimeSessionOptions { TurnDetection = new() { Type = "semantic_vad", Eagerness = "High" }, NoiseReduction = "none" }));
        var turn = semantic["audio"]!["input"]!["turn_detection"]!;
        Assert.Equal("semantic_vad", (string?)turn["type"]);
        Assert.Equal("high", (string?)turn["eagerness"]);
        Assert.Null(turn["threshold"]);
        Assert.Null(semantic["audio"]!["input"]!["noise_reduction"]);
    }

    [Fact]
    public void Raw_session_from_code_takes_precedence()
    {
        var options = new RealtimeSessionOptions
        {
            Model = "gpt-realtime-2.1",
            Voice = "marin",
            Instructions = "Z opcji.",
            RawRepresentationFactory = () => new JsonObject { ["instructions"] = "Surowe.", ["truncation"] = "auto" },
        };

        var session = OpenAIRealtimeProtocol.Session(options);

        Assert.Equal("Surowe.", (string?)session["instructions"]);
        Assert.Equal("auto", (string?)session["truncation"]);
        Assert.Equal("marin", (string?)session["audio"]!["output"]!["voice"]);
    }

    [Fact]
    public void Session_update_without_tools_keeps_the_tools_set_at_creation()
    {
        var route = RealtimeCatalog.Build(Options(), "glos");
        var tool = AIFunctionFactory.Create(() => "ok", "test", "Test.");
        var created = RealtimeCatalog.Merge(route, route.Primary, new RealtimeSessionOptions { Tools = [tool] });

        var updated = RealtimeCatalog.Merge(route, route.Primary, new RealtimeSessionOptions { Instructions = "Nowe." }, previous: created);

        Assert.Equal("test", Assert.Single(updated.Tools!).Name);
        Assert.Equal("Mów po polsku.\n\nNowe.", updated.Instructions);
        Assert.Equal("marin", updated.Voice);
    }

    [Fact]
    public void Transcription_from_code_with_a_cost_limit_stops_the_session()
    {
        var route = RealtimeCatalog.Build(Options(t => { t.Transcription = null; t.MaxSessionCost = 1m; }), "glos");

        var error = Assert.Throws<InvalidOperationException>(() => RealtimeCatalog.Merge(route, route.Primary,
            new RealtimeSessionOptions { TranscriptionOptions = new() { ModelId = "whisper-1" } }));
        Assert.Contains("cost limit", error.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------ client events

    [Fact]
    public void Client_events()
    {
        var append = Assert.Single(OpenAIRealtimeProtocol.ClientEvents(
            new InputAudioBufferAppendRealtimeClientMessage(new DataContent(new byte[] { 1, 2, 3 }, "audio/pcm"))));
        Assert.Equal("input_audio_buffer.append", (string?)append["type"]);
        Assert.Equal("AQID", (string?)append["audio"]);

        var result = Assert.Single(OpenAIRealtimeProtocol.ClientEvents(new CreateConversationItemRealtimeClientMessage(
            new RealtimeConversationItem([new FunctionResultContent("call_1", "17 stopni")]))));
        Assert.Equal("conversation.item.create", (string?)result["type"]);
        Assert.Equal("function_call_output", (string?)result["item"]!["type"]);
        Assert.Equal("call_1", (string?)result["item"]!["call_id"]);
        Assert.Equal("17 stopni", (string?)result["item"]!["output"]);

        var text = Assert.Single(OpenAIRealtimeProtocol.ClientEvents(new CreateConversationItemRealtimeClientMessage(
            new RealtimeConversationItem([new TextContent("Cześć")], "item_1", ChatRole.User))));
        Assert.Equal("message", (string?)text["item"]!["type"]);
        Assert.Equal("item_1", (string?)text["item"]!["id"]);
        Assert.Equal("input_text", (string?)text["item"]!["content"]![0]!["type"]);

        var response = Assert.Single(OpenAIRealtimeProtocol.ClientEvents(new CreateResponseRealtimeClientMessage
        {
            Instructions = "Podsumuj.", ExcludeFromConversation = true, OutputModalities = ["text"], MaxOutputTokens = 100,
        }));
        Assert.Equal("response.create", (string?)response["type"]);
        Assert.Equal("none", (string?)response["response"]!["conversation"]);
        Assert.Equal("text", (string?)response["response"]!["output_modalities"]![0]);
        Assert.Null(Assert.Single(OpenAIRealtimeProtocol.ClientEvents(new CreateResponseRealtimeClientMessage()))["response"]);

        var truncate = Assert.Single(OpenAIRealtimeProtocol.ClientEvents(new TruncateConversationItemRealtimeClientMessage("item_9", 1500)));
        Assert.Equal("conversation.item.truncate", (string?)truncate["type"]);
        Assert.Equal(1500, (int?)truncate["audio_end_ms"]);
        Assert.Equal("response.cancel", (string?)Assert.Single(OpenAIRealtimeProtocol.ClientEvents(new CancelResponseRealtimeClientMessage()))["type"]);
        Assert.Equal("input_audio_buffer.clear", (string?)Assert.Single(OpenAIRealtimeProtocol.ClientEvents(new ClearInputAudioBufferRealtimeClientMessage()))["type"]);
        Assert.Equal("output_audio_buffer.clear", (string?)Assert.Single(OpenAIRealtimeProtocol.ClientEvents(
            new RealtimeClientMessage { RawRepresentation = new JsonObject { ["type"] = "output_audio_buffer.clear" } }))["type"]);
    }

    [Fact]
    public void WebSocket_address_for_openai_and_azure()
    {
        var openai = OpenAISettings.From(new ProviderContext("openai", new ProviderOptions { Type = OpenAIProvider.OpenAIType, ApiKey = "k" }, null!));
        var azure = OpenAISettings.From(new ProviderContext("azure", new ProviderOptions
        {
            Type = OpenAIProvider.AzureType, Endpoint = "https://my-resource.cognitiveservices.azure.com/", ApiKey = "k",
        }, null!));

        Assert.Equal("wss://api.openai.com/v1/realtime?model=gpt-realtime-2.1", OpenAIRealtimeClient.RealtimeUri(openai, "gpt-realtime-2.1").ToString());
        Assert.Equal(
            "wss://my-resource.cognitiveservices.azure.com/openai/v1/realtime?model=gpt-realtime-2.1-eu",
            OpenAIRealtimeClient.RealtimeUri(azure, "gpt-realtime-2.1-eu").ToString());
    }

    // ------------------------------------------------------------ provider events (recordings)

    [Fact]
    public void Tool_recording_function_call_transcription_and_usage()
    {
        var messages = Fixture("realtime-tool-call.jsonl");

        var call = messages.OfType<ResponseOutputItemRealtimeServerMessage>()
            .Where(m => m.Type == RealtimeServerMessageType.ResponseOutputItemDone)
            .SelectMany(m => m.Item!.Contents.OfType<FunctionCallContent>()).Single();
        Assert.Equal("pogoda", call.Name);
        Assert.Equal("Kraków", ((JsonElement)call.Arguments!["miasto"]!).GetString());
        Assert.StartsWith("call_", call.CallId);

        var speech = messages.OfType<SpeechActivityRealtimeServerMessage>().First();
        Assert.Equal(ZiarnoRealtimeMessageTypes.SpeechStarted, speech.Type);
        Assert.NotNull(speech.AudioMs);
        Assert.StartsWith("item_", speech.ItemId);

        var heard = messages.OfType<InputAudioTranscriptionRealtimeServerMessage>()
            .Single(m => m.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted);
        Assert.Equal("Jaka jest teraz pogoda w Krakowie?", heard.Transcription);
        Assert.Equal(34, heard.Usage!.InputAudioTokenCount);
        Assert.Equal(1, heard.Usage.InputTextTokenCount);
        Assert.Equal(12, heard.Usage.OutputTokenCount);

        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone).ToList();
        Assert.Equal(2, done.Count);
        Assert.All(done, d => Assert.Equal("completed", d.Status));
        Assert.Contains(done[0].Items!, i => i.Contents.OfType<FunctionCallContent>().Any());
        var second = done[1].Usage!;
        Assert.Equal(476, second.InputTokenCount);
        Assert.Equal(384, second.CachedInputTokenCount);
        Assert.Equal(34, second.InputAudioTokenCount);
        Assert.Equal(442, second.InputTextTokenCount);
        Assert.Equal(147, second.OutputTokenCount);
        Assert.Contains("17 stopni", Assert.Single(done[1].Items!).Contents.OfType<TextContent>().Single().Text);

        var audio = messages.OfType<OutputTextAudioRealtimeServerMessage>().First(m => m.Type == RealtimeServerMessageType.OutputAudioDelta);
        Assert.NotEmpty(Convert.FromBase64String(audio.Audio!));
        Assert.StartsWith("resp_", audio.ResponseId);

        // Every event has its raw content and a type; events unknown to MEAI carry the event name.
        Assert.All(messages, m => Assert.IsType<JsonElement>(m.RawRepresentation));
        Assert.Contains(messages, m => m.Type.Value == "response.function_call_arguments.done");
        Assert.Contains(messages, m => m.Type == ZiarnoRealtimeMessageTypes.SessionUpdated);
    }

    [Fact]
    public void Barge_in_recording_response_cancelled_after_user_speech()
    {
        var messages = Fixture("realtime-barge-in.jsonl");

        var types = messages.Select(m => m.Type).ToList();
        var speech = types.IndexOf(ZiarnoRealtimeMessageTypes.SpeechStarted);
        var cancelled = messages.OfType<ResponseCreatedRealtimeServerMessage>().First(m => m.Type == RealtimeServerMessageType.ResponseDone);
        Assert.True(speech > 0 && speech < messages.IndexOf(cancelled), "speech_started comes before the end of the interrupted response");
        Assert.Equal("cancelled", cancelled.Status);
        Assert.Equal("turn_detected", cancelled.AdditionalProperties!["status_reason"]);
        Assert.Contains(messages.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone),
            m => m.Status == "completed" && m.Items!.Any(i => i.Contents.OfType<TextContent>().Any(t => t.Text.Contains("Paryż", StringComparison.Ordinal))));
    }

    [Fact]
    public void Mini_recording_reasoning_counted_in_text_tokens()
    {
        var done = Fixture("realtime-text-mini.jsonl").OfType<ResponseCreatedRealtimeServerMessage>()
            .Single(m => m.Type == RealtimeServerMessageType.ResponseDone);

        var usage = done.Usage!;
        Assert.Equal(74, usage.OutputTokenCount);
        Assert.Equal(35, usage.OutputAudioTokenCount);
        Assert.Equal(39, usage.OutputTextTokenCount);
        Assert.Equal(19, usage.ReasoningTokenCount);
    }

    // ------------------------------------------------------------ pricing

    [Fact]
    public void Cost_split_into_text_audio_and_cache()
    {
        var usage = Fixture("realtime-tool-call.jsonl").OfType<ResponseCreatedRealtimeServerMessage>()
            .Where(m => m.Type == RealtimeServerMessageType.ResponseDone).Last().Usage!;

        // 476 input: 442 text (384 from cache) + 34 audio; 147 output: audio as recorded, the rest is text.
        var audioOut = usage.OutputAudioTokenCount!.Value;
        var expected = ((58 * 4.0m) + (384 * 0.4m) + (34 * 32m) + ((147 - audioOut) * 24m) + (audioOut * 64m)) / 1_000_000m;
        Assert.Equal(expected, Realtime.Calculate(usage));

        // Without audio prices the chat formula is unchanged (everything at text prices).
        var chat = new ModelPricing { InputPerMillion = 4.0m, CachedInputPerMillion = 0.4m, OutputPerMillion = 24m };
        Assert.Equal(chat.Calculate(476, 384, 147), chat.Calculate(usage));
    }

    [Fact]
    public void Cached_audio_without_its_own_rate_is_priced_as_audio()
    {
        var usage = new UsageDetails
        {
            InputTokenCount = 100, InputTextTokenCount = 0, InputAudioTokenCount = 100, CachedInputTokenCount = 100, OutputTokenCount = 0,
            AdditionalCounts = new() { [ZiarnoKeys.CachedAudioInputTokens] = 100 },
        };
        var pricing = new ModelPricing { InputPerMillion = 4m, CachedInputPerMillion = 0.4m, OutputPerMillion = 24m, AudioInputPerMillion = 32m, AudioOutputPerMillion = 64m };

        // Conservative: without CachedAudioInputPerMillion the cost is overstated (audio price), not understated (cached text price).
        Assert.Equal(100 * 32m / 1_000_000m, pricing.Calculate(usage));
    }

    [Fact]
    public void Transcription_cost_by_tokens_and_by_time()
    {
        var heard = Fixture("realtime-tool-call.jsonl").OfType<InputAudioTranscriptionRealtimeServerMessage>()
            .Single(m => m.Type == RealtimeServerMessageType.InputAudioTranscriptionCompleted).Usage!;
        Assert.Equal(((1 * 2.5m) + (34 * 6m) + (12 * 10m)) / 1_000_000m, Transcribe.Calculate(heard));

        // gpt-live-transcribe (recording of 6 November 2026): usage in seconds of audio, price per minute.
        var byTime = Fixture("realtime-transcription-duration.jsonl").OfType<InputAudioTranscriptionRealtimeServerMessage>().Single();
        Assert.Equal("Ile to jest dwa plus dwa?", byTime.Transcription);
        var live = new ModelPricing { AudioInputPerMinute = 0.017m };
        Assert.Equal(4000, byTime.Usage!.AdditionalCounts![ZiarnoKeys.AudioDurationMs]);
        Assert.Equal(4m / 60m * 0.017m, live.Calculate(byTime.Usage));
    }

    // ------------------------------------------------------------ validation

    [Fact]
    public void Valid_configuration_passes()
    {
        Assert.Empty(RealtimeCatalog.Validate(Options(t => t.MaxSessionCost = 1m), _ => true));
    }

    [Fact]
    public void Voice_configuration_errors()
    {
        var errors = RealtimeCatalog.Validate(Options(t =>
        {
            t.Fallback = ["brak"];
            t.TurnDetection!.Type = "vad";
            t.TurnDetection.Threshold = 2;
            t.NoiseReduction = "studio";
            t.Reasoning = "duzo";
            t.OutputModalities = ["video"];
        }), _ => true);

        Assert.Contains(errors, e => e.Contains("'brak' does not exist", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("TurnDetection:Type", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Threshold", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("NoiseReduction", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Reasoning", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("OutputModalities", StringComparison.Ordinal));
    }

    [Fact]
    public void Cost_limit_requires_audio_prices_and_transcription_requires_a_model_of_the_same_provider()
    {
        var options = Options(t =>
        {
            t.MaxSessionCost = 1m;
            t.Transcription!.Fallback = [];
        });
        options.Models["rt-eu"].Pricing = new ModelPricing { InputPerMillion = 4m, OutputPerMillion = 24m };

        var errors = RealtimeCatalog.Validate(options, _ => true);

        Assert.Contains(errors, e => e.Contains("'rt-eu' has no pricing with audio prices", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("no transcription model at provider 'azure'", StringComparison.Ordinal));
    }

    [Fact]
    public void Provider_without_realtime_stops_startup()
    {
        var services = new ServiceCollection();
        services.AddZiarno(options =>
        {
            options.Providers["mac"] = new() { Type = "Ollama", Endpoint = "http://localhost:11434" };
            options.Models["gemma"] = new() { Provider = "mac", Model = "gemma4:26b" };
            options.Realtime.Tasks["glos"] = new() { Model = "gemma" };
        }).AddOpenAI().AddOllama();
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<ZiarnoOptions>>().Value);
        Assert.Contains("does not support realtime voice", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tool_that_requires_approval_is_not_executed_in_voice()
    {
        var executed = false;
        var write = new ApprovalRequiredAIFunction(AIFunctionFactory.Create(() => executed = true, "wystaw_fakture", "Wystawia fakturę."));
        var route = RealtimeCatalog.Build(Options(), "glos");

        var merged = RealtimeCatalog.Merge(route, route.Primary, new RealtimeSessionOptions { Tools = [write] });
        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(merged.Tools!));
        var result = await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.IsNotType<ApprovalRequiredAIFunction>(tool);
        Assert.Equal("wystaw_fakture", tool.Name);
        Assert.False(executed);
        Assert.Contains("requires the user's confirmation", result?.ToString(), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------ a Ziarno session on a replayed recording

    [Fact]
    public async Task Session_on_a_recording_usage_records_tool_loop_and_cost()
    {
        var calls = new List<string>();
        var pogoda = AIFunctionFactory.Create((string miasto) => { calls.Add(miasto); return "Kraków: 17 stopni."; }, "pogoda", "Pogoda.");
        using var provider = ReplayHost("realtime-tool-call.jsonl", Options(), out var replay);
        var ai = provider.GetRequiredService<IZiarno>();
        using var usage = UsageScope.Begin();

        await using var session = await ai.Realtime("glos").CreateSessionAsync(new RealtimeSessionOptions { Tools = [pogoda] }, TestContext.Current.CancellationToken);
        var messages = new List<RealtimeServerMessage>();
        await foreach (var message in session.GetStreamingResponseAsync(TestContext.Current.CancellationToken))
        {
            messages.Add(message);
        }

        // The MEAI tool loop executed the function from the recorded call and sent the result back with a request for a response.
        Assert.Equal(["Kraków"], calls);
        var output = replay.Sent.OfType<CreateConversationItemRealtimeClientMessage>().Single();
        Assert.Equal("Kraków: 17 stopni.", output.Item.Contents.OfType<FunctionResultContent>().Single().Result?.ToString());
        Assert.Single(replay.Sent.OfType<CreateResponseRealtimeClientMessage>());

        // Records: the input transcription (transcription model) and two responses, each priced from the price list.
        Assert.Equal(["realtime-transcription", "realtime", "realtime"], usage.Records.Select(r => r.Operation));
        Assert.Equal("transcribe", usage.Records[0].Model);
        var done = messages.OfType<ResponseCreatedRealtimeServerMessage>().Where(m => m.Type == RealtimeServerMessageType.ResponseDone).ToList();
        Assert.Equal(Realtime.Calculate(done[1].Usage), usage.Records[2].Cost);
        Assert.Equal(usage.Records[2].Cost, (decimal)done[1].AdditionalProperties![ZiarnoKeys.Cost]!);
        Assert.Equal(34, usage.Records[2].InputAudioTokens);
        var info = session.GetService<RealtimeSessionInfo>()!;
        Assert.Equal(usage.TotalCost, info.Cost);
        Assert.Equal(2, info.Responses);
        Assert.Equal("rt", info.Model);

        // The merged configuration reached the provider (voice, transcription, tool).
        var options = Assert.IsType<ZiarnoRealtimeSessionOptions>(replay.Options);
        Assert.Equal("marin", options.Voice);
        Assert.Equal("gpt-4o-transcribe", options.TranscriptionOptions!.ModelId);
        Assert.Equal("pogoda", Assert.Single(options.Tools!).Name);
    }

    [Fact]
    public async Task Session_trace_with_task_model_and_cost()
    {
        var stopped = new List<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == ZiarnoTelemetry.SourceName,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (stopped) { stopped.Add(activity); } },
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        using var provider = ReplayHost("realtime-tool-call.jsonl", Options(), out _);
        var ai = provider.GetRequiredService<IZiarno>();

        // The listener is global to the process, and other test classes replay voice sessions with the same model in parallel, so the trace of
        // this session is identified by the trace ID of the parent activity created in this test.
        using var root = new System.Diagnostics.Activity("test-slad-sesji").Start();
        await using (var session = await ai.Realtime("glos").CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken))
        {
            await foreach (var _ in session.GetStreamingResponseAsync(TestContext.Current.CancellationToken))
            {
            }
        }

        System.Diagnostics.Activity span;
        lock (stopped)
        {
            span = stopped.Single(a => a.OperationName == "realtime gpt-realtime-2.1" && a.TraceId == root.TraceId);
        }

        Assert.Equal("glos", span.GetTagItem("ziarno.task"));
        Assert.Equal("rt", span.GetTagItem("ziarno.model"));
        Assert.Equal(2, span.GetTagItem("ziarno.responses"));
        Assert.True((double)span.GetTagItem("ziarno.cost")! > 0);
    }

    [Fact]
    public async Task Cost_limit_ends_the_session_on_a_recording()
    {
        using var provider = ReplayHost("realtime-tool-call.jsonl", Options(t => t.MaxSessionCost = 0.001m), out var replay);
        var ai = provider.GetRequiredService<IZiarno>();

        await using var session = await ai.Realtime("glos").CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);
        var messages = new List<RealtimeServerMessage>();
        await foreach (var message in session.GetStreamingResponseAsync(TestContext.Current.CancellationToken))
        {
            messages.Add(message);
        }

        var ended = Assert.IsType<RealtimeSessionEndedMessage>(messages[^1]);
        Assert.Equal(RealtimeEndReason.MaxCost, ended.Reason);
        Assert.Equal(RealtimeServerMessageType.ResponseDone, messages[^2].Type); // the first response exceeded the limit
        Assert.True(replay.Disposed, "the connection to the provider is closed");
        Assert.Equal(RealtimeEndReason.MaxCost, session.GetService<RealtimeSessionInfo>()!.EndReason);
    }

    [Fact]
    public async Task Tenant_budget_ends_the_session_on_a_recording()
    {
        var budget = new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.005m));
        using var provider = ReplayHost("realtime-tool-call.jsonl", Options(), out _, services =>
        {
            services.AddSingleton<ILlmBudget>(budget);
            services.AddSingleton(new BudgetOptions { DefaultSubject = new BudgetSubject("firma-a") });
        });
        var ai = provider.GetRequiredService<IZiarno>();

        await using var session = await ai.Realtime("glos").CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);
        var messages = new List<RealtimeServerMessage>();
        await foreach (var message in session.GetStreamingResponseAsync(TestContext.Current.CancellationToken))
        {
            messages.Add(message);
        }

        Assert.Equal(RealtimeEndReason.BudgetExceeded, Assert.IsType<RealtimeSessionEndedMessage>(messages[^1]).Reason);
        Assert.Equal(BudgetCounter.TenantDaily, ((RealtimeSessionEndedMessage)messages[^1]).Budget!.Counter);   // the exhausted counter is reported in the message
        Assert.Equal(session.GetService<RealtimeSessionInfo>()!.Cost, budget.Spent("firma-a").Today);

        // A tenant over the limit cannot open another conversation.
        var error = await Assert.ThrowsAsync<LlmException>(() => ai.Realtime("glos").CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        Assert.Equal(("rt", "gpt-realtime-2.1", "openai"), (error.ModelAlias, error.ProviderModel, error.Provider));   // the model fields are filled in
        Assert.Equal((BudgetCounter.TenantDaily, 0.005m), (error.Budget!.Counter, error.Budget.Limit));   // the exhausted counter and its limit are reported in the exception
    }

    private static ServiceProvider ReplayHost(string fixture, ZiarnoOptions options, out ReplayProvider replay, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        replay = new ReplayProvider(Fixture(fixture));
        services.AddSingleton<IZiarnoProvider>(replay);
        options.Providers["openai"].Type = ReplayProvider.Type;
        options.Providers["azure"].Type = ReplayProvider.Type;
        services.AddZiarno(o =>
        {
            o.Providers = options.Providers;
            o.Models = options.Models;
            o.Realtime = options.Realtime;
        });
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    /// <summary>A provider that replays a recorded session (real gpt-realtime-2.1 events) and stores what was sent.</summary>
    private sealed class ReplayProvider(List<RealtimeServerMessage> messages) : IZiarnoProvider, IRealtimeClient, IRealtimeClientSession
    {
        public const string Type = "Replay";

        public List<RealtimeClientMessage> Sent { get; } = [];

        public bool Disposed { get; private set; }

        public RealtimeSessionOptions? Options { get; private set; }

        IReadOnlyCollection<string> IZiarnoProvider.Types => [Type];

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
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var message in messages)
            {
                await Task.Yield();
                if (Disposed)
                {
                    yield break;
                }

                yield return message;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>An update with one field changes only that field; the other options from code stay as given when the session was established.</summary>
    [Fact]
    public async Task SessionUpdate_with_one_field_keeps_the_other_options_from_code()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = ReplayHost("realtime-tool-call.jsonl", Options(), out var replay);
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(new RealtimeSessionOptions
        {
            Instructions = "Nie podawaj cen.",
            InputAudioFormat = new RealtimeAudioFormat("audio/pcm", 16000),
            VoiceActivityDetection = new() { Enabled = false },
        }, ct);
        var tool = AIFunctionFactory.Create(() => "ok", "test", "Test.");

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Tools = [tool] }), ct);
        await session.SendAsync(new SessionUpdateRealtimeClientMessage(new RealtimeSessionOptions { Instructions = "Nie podawaj terminów." }), ct);

        var sent = replay.Sent.OfType<SessionUpdateRealtimeClientMessage>().Select(m => m.Options!).ToList();
        Assert.Equal(2, sent.Count);
        Assert.Equal("Mów po polsku.\n\nNie podawaj cen.", sent[0].Instructions);
        Assert.False(sent[0].VoiceActivityDetection!.Enabled);
        Assert.Equal(16000, sent[0].InputAudioFormat!.SampleRate);
        Assert.Equal("Mów po polsku.\n\nNie podawaj terminów.", sent[1].Instructions);
        Assert.Equal("test", Assert.Single(sent[1].Tools!).Name);
        Assert.False(sent[1].VoiceActivityDetection!.Enabled);
    }

    /// <summary>Speech detection has two fields: enabling it with one during the conversation clears the disabling given with the other when establishing the session.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionUpdate_enables_speech_detection_disabled_when_establishing(bool disabledByTurnDetection)
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = ReplayHost("realtime-tool-call.jsonl", Options(t => t.TurnDetection = null), out var replay);
        var start = disabledByTurnDetection
            ? new ZiarnoRealtimeSessionOptions { TurnDetection = new() { Type = "none" } }
            : new ZiarnoRealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = false } };
        var update = disabledByTurnDetection
            ? new ZiarnoRealtimeSessionOptions { VoiceActivityDetection = new() { Enabled = true } }
            : new ZiarnoRealtimeSessionOptions { TurnDetection = new() { Type = "server_vad" } };
        await using var session = await provider.GetRequiredService<IZiarno>().Realtime("glos").CreateSessionAsync(start, ct);

        await session.SendAsync(new SessionUpdateRealtimeClientMessage(update), ct);

        var sent = Assert.IsType<ZiarnoRealtimeSessionOptions>(Assert.Single(replay.Sent.OfType<SessionUpdateRealtimeClientMessage>()).Options);
        Assert.True(OpenAIRealtimeProtocol.TurnDetection(sent.TurnDetection, sent.VoiceActivityDetection, out var node));
        Assert.NotNull(node);
        Assert.Equal("server_vad", (string?)node["type"]);
        Assert.False(global::Ziarno.Google.GeminiLiveProtocol.IsManual(sent.TurnDetection, sent.VoiceActivityDetection));
    }
}

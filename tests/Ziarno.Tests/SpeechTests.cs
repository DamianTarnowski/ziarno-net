using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Ziarno.Budgets;
using Ziarno.Google;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Speech without models: WAV/PCM, pricing of characters and audio, building requests (OpenAI, Gemini with <c>speechMetadata</c>, Azure
/// SSML), parsing recordings of real responses (<c>Fixtures/speech</c>, audio shortened), validation of the cast, and runs through the
/// Ziarno pipeline on a local socket that replays recordings: failover, native dialog, turn by turn and in chunks, SSML, budget,
/// task timeout, and transcription with a cost based on audio duration.
/// </summary>
public sealed class SpeechTests : IDisposable
{
    private static readonly ModelPricing GptTts = new() { InputPerMillion = 0.60m, OutputPerMillion = 12.00m, AudioOutputPerMillion = 12.00m };
    private static readonly ModelPricing GeminiTts = new() { InputPerMillion = 0.50m, OutputPerMillion = 9.00m, AudioOutputPerMillion = 9.00m };
    private static readonly ModelPricing AzureHd = new() { CharactersPerMillion = 22m };

    private readonly List<IDisposable> _servers = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech", name));

    private static byte[] FixtureBytes(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "speech", name));

    public void Dispose()
    {
        foreach (var server in _servers)
        {
            server.Dispose();
        }
    }

    // ---------------------------------------------------------------- WAV and PCM

    [Fact]
    public void WAV_from_PCM_and_back_with_a_valid_header()
    {
        var pcm = new PcmAudio([1, 0, 2, 0, 3, 0, 4, 0], 24_000);
        var wav = SpeechAudio.ToWav(pcm);
        Assert.Equal(44 + 8, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(36 + 8, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(4)));
        Assert.Equal(24_000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(48_000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(28)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(34)));
        Assert.Equal(8, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
        var back = SpeechAudio.ReadWav(wav);
        Assert.Equal(pcm.Data, back.Data);
        Assert.Equal(24_000, back.SampleRate);
        Assert.Equal(TimeSpan.FromSeconds(4 / 24_000.0), back.Duration);
    }

    /// <summary>The WAV header from OpenAI (response_format wav) has sizes of 0xFFFFFFFF: the data runs to the end of the file.</summary>
    [Fact]
    public void WAV_with_streaming_sizes_and_an_extra_chunk()
    {
        byte[] openAiHeader = [.. "RIFF"u8, 0xFF, 0xFF, 0xFF, 0xFF, .. "WAVEfmt "u8, 0x10, 0, 0, 0, 1, 0, 1, 0, 0xC0, 0x5D, 0, 0, 0x80, 0xBB, 0, 0, 2, 0, 0x10, 0,
            .. "data"u8, 0xFF, 0xFF, 0xFF, 0xFF];
        var wav = openAiHeader.Concat(new byte[] { 5, 0, 6, 0, 7 }).ToArray();
        var pcm = SpeechAudio.ReadWav(wav);
        Assert.Equal(24_000, pcm.SampleRate);
        Assert.Equal([5, 0, 6, 0], pcm.Data);   // the odd byte at the end is cut off

        // A LIST chunk before data (written by audio tools) is skipped.
        var withList = SpeechAudio.ToWav(new PcmAudio([9, 0], 16_000)).ToList();
        withList.InsertRange(36, [.. "LIST"u8, 4, 0, 0, 0, .. "INFO"u8]);
        Assert.Equal([9, 0], SpeechAudio.ReadWav(withList.ToArray()).Data);

        var eightBit = SpeechAudio.ToWav(new PcmAudio([1, 2], 8000));
        eightBit[34] = 8;
        Assert.Throws<FormatException>(() => SpeechAudio.ReadWav(eightBit));
        Assert.Throws<FormatException>(() => SpeechAudio.ReadWav("nie wav"u8));
    }

    [Fact]
    public void Joining_with_a_silent_pause_and_an_error_for_different_sample_rates()
    {
        var a = new PcmAudio([1, 0, 1, 0], 24_000);
        var b = new PcmAudio([2, 0], 24_000);
        var joined = SpeechAudio.Concat([a, b], TimeSpan.FromMilliseconds(10));
        Assert.Equal(4 + 480 + 2, joined.Data.Length);   // 10 ms at 24 kHz = 240 samples = 480 bytes
        Assert.True(joined.Data.AsSpan(4, 480).IndexOfAnyExcept((byte)0) < 0);
        Assert.Equal(2, joined.Data[^2]);
        Assert.Throws<FormatException>(() => SpeechAudio.Concat([a, new PcmAudio([1, 0], 16_000)], TimeSpan.Zero));
    }

    [Fact]
    public void PCM_from_the_audio_type_and_file_format_detection()
    {
        Assert.Equal(16_000, SpeechAudio.ToPcm(new byte[4], "audio/l16; rate=16000; channels=1").SampleRate);
        Assert.Equal(24_000, SpeechAudio.ToPcm(new byte[4], "audio/pcm").SampleRate);
        Assert.Equal(16_000, SpeechAudio.ToPcm(SpeechAudio.ToWav(new PcmAudio([1, 0], 16_000)), "audio/wav").SampleRate);
        Assert.Throws<FormatException>(() => SpeechAudio.ToPcm(new byte[4], "audio/mpeg"));
        Assert.Equal("audio/wav", SpeechAudio.SniffMediaType(SpeechAudio.ToWav(new PcmAudio([], 24_000))));
        Assert.Equal("audio/mpeg", SpeechAudio.SniffMediaType("ID3\u0004"u8));
        Assert.Equal("audio/flac", SpeechAudio.SniffMediaType("fLaC"u8));
        Assert.Equal("audio/ogg", SpeechAudio.SniffMediaType("OggS"u8));
        Assert.Equal("application/octet-stream", SpeechAudio.SniffMediaType("xyz"u8));
        Assert.Equal("wav", SpeechAudio.Extension("audio/wav"));
    }

    // ---------------------------------------------------------------- pricing

    /// <summary>Azure Speech bills characters: 51 characters with an HD voice (22 USD per million) = 0.001122 USD, as in a live run.</summary>
    [Fact]
    public void Pricing_of_characters_and_synthesized_audio()
    {
        var chars = new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.Characters] = 51 } };
        Assert.Equal(0.001122m, AzureHd.Calculate(chars));

        // Gemini 3.8 Flash TTS from a recording: 8 text tokens at 0.50 + 51 audio tokens at 9.00.
        using var document = JsonDocument.Parse(Fixture("gemini-tts-single.json"));
        var usage = GeminiTextToSpeechClient.Parse(document.RootElement, "vertex", "gemini-3.8-flash-tts").Usage!;
        Assert.Equal(((8 * 0.50m) + (51 * 9.00m)) / 1_000_000m, GeminiTts.Calculate(usage));

        var errors = new List<string>();
        new ModelPricing { CharactersPerMillion = -1 }.Validate("Models:x:Pricing", errors);
        Assert.Single(errors);
    }

    // ---------------------------------------------------------------- parsers on recordings

    [Fact]
    public void Gemini_TTS_responses_from_recordings_WAV_PCM_and_dialog()
    {
        using var single = JsonDocument.Parse(Fixture("gemini-tts-single.json"));
        var response = GeminiTextToSpeechClient.Parse(single.RootElement, "vertex", "gemini-3.8-flash-tts");
        var audio = response.GetAudio();
        Assert.Equal("audio/wav", audio.MediaType);
        Assert.Equal(24_000, SpeechAudio.ToPcm(audio.Data.Span, audio.MediaType).SampleRate);
        Assert.Equal(8, response.Usage!.InputTextTokenCount);
        Assert.Equal(51, response.Usage.OutputAudioTokenCount);

        using var l16 = JsonDocument.Parse(Fixture("gemini-tts-l16.json"));
        var raw = GeminiTextToSpeechClient.Parse(l16.RootElement, "vertex", "gemini-3.1-flash-tts-preview").GetAudio();
        Assert.StartsWith("audio/l16", raw.MediaType);
        Assert.Equal(48, raw.Data.Length);

        // A dialog with speechMetadata: besides audio the output has 25 text tokens (counted as text output).
        using var dialog = JsonDocument.Parse(Fixture("gemini-tts-dialog.json"));
        var usage = GeminiTextToSpeechClient.Parse(dialog.RootElement, "vertex", "gemini-3.8-flash-tts").Usage!;
        Assert.Equal(123, usage.OutputTokenCount);
        Assert.Equal(98, usage.OutputAudioTokenCount);
        Assert.Equal(((19 * 0.50m) + (25 * 9.00m) + (98 * 9.00m)) / 1_000_000m, GeminiTts.Calculate(usage));
    }

    [Fact]
    public async Task OpenAI_TTS_SSE_stream_from_a_recording_gives_audio_and_usage()
    {
        var events = Fixture("openai-tts-sse.txt").Split('\n').Where(l => l.StartsWith("data: ", StringComparison.Ordinal)).Select(l => l[6..]);
        var (audio, usage) = await OpenAITextToSpeechClient.ParseStreamAsync(events.ToAsyncEnumerable(), "openai", "gpt-4o-mini-tts");
        Assert.Equal(5 * 48, audio.Length);
        Assert.True(usage.InputTokenCount > 0);
        Assert.Equal(usage.OutputTokenCount, usage.OutputAudioTokenCount);
        Assert.Equal(usage.InputTokenCount, usage.InputTextTokenCount);

        // A stream cut before speech.audio.done is a transient error, not a silently missing cost.
        var cut = events.Where(e => !e.Contains("speech.audio.done", StringComparison.Ordinal));
        var error = await Assert.ThrowsAsync<LlmException>(() => OpenAITextToSpeechClient.ParseStreamAsync(cut.ToAsyncEnumerable(), "openai", "m"));
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
    }

    [Fact]
    public void Transcription_responses_from_recordings_tokens_duration_and_whisper()
    {
        var duration = OpenAISpeechToTextClient.Parse(Fixture("openai-stt-duration.json"), "gpt-transcribe");
        Assert.Equal("Ile to jest dwa plus dwa?", duration.Text);
        Assert.Equal(3000, duration.Usage!.AdditionalCounts![ZiarnoKeys.AudioDurationMs]);
        Assert.Equal(3000 / 60_000m * 0.0045m, new ModelPricing { AudioInputPerMinute = 0.0045m }.Calculate(duration.Usage));

        var tokens = OpenAISpeechToTextClient.Parse(Fixture("openai-stt-tokens.json"), "gpt-4o-transcribe");
        Assert.Equal(26, tokens.Usage!.InputAudioTokenCount);
        Assert.Equal(0, tokens.Usage.InputTextTokenCount);
        Assert.Equal(10, tokens.Usage.OutputTokenCount);
        var transcribe = new ModelPricing { InputPerMillion = 2.50m, AudioInputPerMillion = 6.00m, OutputPerMillion = 10.00m };
        Assert.Equal(((26 * 6.00m) + (10 * 10.00m)) / 1_000_000m, transcribe.Calculate(tokens.Usage));

        var whisper = WhisperCppSpeechToTextClient.Parse(Fixture("whisper-cpp-verbose.json"), "whisper", "mac");
        Assert.Equal("Ile to jest 2 plus 2?", whisper.Text);
        Assert.Equal(2600, whisper.Usage!.AdditionalCounts![ZiarnoKeys.AudioDurationMs]);
        Assert.Equal(TimeSpan.Zero, whisper.StartTime);
        Assert.True(whisper.EndTime > TimeSpan.FromSeconds(2));
    }

    // ---------------------------------------------------------------- building requests

    [Fact]
    public void OpenAI_TTS_request_with_SSE_instructions_and_speed_and_tts1_without()
    {
        var body = JsonNode.Parse(OpenAITextToSpeechClient.Body("Tekst", "gpt-4o-mini-tts", "pcm",
            new ZiarnoTextToSpeechOptions { VoiceId = "coral", Instructions = "Spokojnie.", Speed = 9f }))!;
        Assert.Equal("sse", (string?)body["stream_format"]);
        Assert.Equal("pcm", (string?)body["response_format"]);
        Assert.Equal("Spokojnie.", (string?)body["instructions"]);
        Assert.Equal(4f, (float)body["speed"]!);

        var tts1 = JsonNode.Parse(OpenAITextToSpeechClient.Body("Tekst", "tts-1-hd", "mp3", new ZiarnoTextToSpeechOptions { Instructions = "x" }))!;
        Assert.Null(tts1["stream_format"]);
        Assert.Null(tts1["instructions"]);
        Assert.Equal("mp3", (string?)tts1["response_format"]);
        Assert.Equal("coral", (string?)tts1["voice"]);
    }

    [Fact]
    public void OpenAI_TTS_long_text_is_split_at_the_end_of_a_sentence()
    {
        var text = string.Concat(Enumerable.Repeat("To jest zdanie testowe numer jeden. ", 200));
        var parts = OpenAITextToSpeechClient.SplitText(text, OpenAITextToSpeechClient.MaxCharacters);
        Assert.True(parts.Count >= 2);
        Assert.All(parts, p => Assert.True(p.Length <= OpenAITextToSpeechClient.MaxCharacters));
        Assert.All(parts, p => Assert.EndsWith(".", p, StringComparison.Ordinal));
        Assert.Equal(text.Replace(" ", "", StringComparison.Ordinal), string.Concat(parts).Replace(" ", "", StringComparison.Ordinal));
    }

    [Fact]
    public void Gemini_dialog_turns_as_parts_with_speechMetadata_or_as_lines()
    {
        SpeechTurn[] turns = [new("Zosia", " Cześć! "), new("Kuba", "Hej."), new("Zosia", "Idziemy?")];
        var options = new ZiarnoTextToSpeechOptions { SpeakerVoices = new Dictionary<string, string> { ["Zosia"] = "Leda", ["Kuba"] = "Puck" } };
        var (parts, speech) = GeminiTextToSpeechClient.Dialog(turns, options, asLines: false);
        var body = JsonNode.Parse(GeminiTextToSpeechClient.Body(parts, speech, "pl-PL"))!;
        var sent = body["contents"]![0]!["parts"]!.AsArray();
        Assert.Equal(3, sent.Count);
        Assert.Equal("Cześć!", (string?)sent[0]!["text"]);
        Assert.Equal("Kuba", (string?)sent[1]!["speechMetadata"]!["speaker"]);
        var config = body["generationConfig"]!;
        Assert.Equal("AUDIO", (string?)config["responseModalities"]![0]);
        var voices = config["speechConfig"]!["multiSpeakerVoiceConfig"]!["speakerVoiceConfigs"]!.AsArray();
        Assert.Equal(["Zosia:Leda", "Kuba:Puck"], voices.Select(v => $"{v!["speaker"]}:{v["voiceConfig"]!["prebuiltVoiceConfig"]!["voiceName"]}"));
        Assert.Equal("pl-PL", (string?)config["speechConfig"]!["languageCode"]);

        var (lines, _) = GeminiTextToSpeechClient.Dialog(turns, options, asLines: true);
        Assert.Equal("TTS the following conversation between Zosia and Kuba:\nZosia: Cześć!\nKuba: Hej.\nZosia: Idziemy?", (string?)lines[0]!["text"]);
    }

    [Fact]
    public void Azure_SSML_voice_per_turn_lang_for_multilingual_voices_and_speed()
    {
        var ssml = AzureSpeechTextToSpeechClient.Ssml(
            [
                new("en-US-Emma:DragonHDLatestNeural", "Cześć <Kuba> & co?", null),
                new("pl-PL-ZofiaNeural", "Dzień dobry.", null),
                new("en-US-Andrew:DragonHDLatestNeural", "Fine, thanks.", "en-US"),
            ],
            "pl-PL",
            1.1);
        Assert.Equal(
            "<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xmlns:mstts=\"https://www.w3.org/2001/mstts\" xml:lang=\"pl-PL\">" +
            "<voice name=\"en-US-Emma:DragonHDLatestNeural\"><prosody rate=\"+10%\"><lang xml:lang=\"pl-PL\">Cześć &lt;Kuba&gt; &amp; co?</lang></prosody></voice>" +
            "<voice name=\"pl-PL-ZofiaNeural\"><prosody rate=\"+10%\">Dzień dobry.</prosody></voice>" +
            "<voice name=\"en-US-Andrew:DragonHDLatestNeural\"><prosody rate=\"+10%\">Fine, thanks.</prosody></voice></speak>",
            ssml);
        Assert.Equal(16, AzureSpeechTextToSpeechClient.CountSsmlCharacters("<speak><voice name=\"x\">Cześć &amp; hej.</voice> <b>Abc</b></speak>"));
        Assert.Equal(("raw-24khz-16bit-mono-pcm", "audio/pcm;rate=24000"), AzureSpeechTextToSpeechClient.OutputFormat("wav"));
        Assert.Equal("audio/mpeg", AzureSpeechTextToSpeechClient.OutputFormat("mp3").MediaType);
    }

    [Fact]
    public void Dialog_split_into_chunks_according_to_provider_limits()
    {
        SpeechTurn[] turns = [new("A", new string('a', 30)), new("B", new string('b', 30)), new("A", new string('a', 30)), new("B", "b")];
        var byTurns = Speech.ZiarnoTextToSpeechClient.Chunks(turns, new SpeechCapabilities(["wav"], 2, 99, MaxTurnsPerRequest: 2));
        Assert.Equal([2, 2], byTurns.Select(c => c.Count));
        var byChars = Speech.ZiarnoTextToSpeechClient.Chunks(turns, new SpeechCapabilities(["wav"], 2, 99, MaxCharactersPerRequest: 50));
        Assert.Equal([1, 1, 2], byChars.Select(c => c.Count));

        // A turn longer than the limit is not cut; it goes alone.
        Assert.Single(Speech.ZiarnoTextToSpeechClient.Chunks([new SpeechTurn("A", new string('x', 500))], new SpeechCapabilities(["wav"], MaxCharactersPerRequest: 50)));
    }

    // ---------------------------------------------------------------- validation and routes

    [Fact]
    public void Validation_of_speech_tasks_at_startup()
    {
        var error = Assert.Throws<OptionsValidationException>(() => Host(o =>
        {
            Providers(o, "http://127.0.0.1:1/");
            o.Providers["claude"] = new() { Type = "Anthropic", ApiKey = "k" };
            o.Models["haiku"] = new() { Provider = "claude", Model = "claude-haiku-5-5" };
            o.Speech.TextToSpeech["a"] = new() { Model = "gemini-tts", Fallback = ["gpt-tts", "haiku", "brak"], Format = "mp3", TimeoutSeconds = 0, PauseMs = -1 };
            o.Speech.TextToSpeech["b"] = new()
            {
                Model = "gemini-tts",
                Fallback = ["gpt-tts"],
                Voices = new(StringComparer.OrdinalIgnoreCase) { ["Zosia"] = new() { ["gemini-tts"] = "Leda", ["inny"] = "x" } },
            };
            o.Speech.SpeechToText["c"] = new() { Model = "haiku" };   // the Gemini API has transcription; Anthropic does not
        }, builder => builder.AddAnthropic()).GetRequiredService<IZiarno>()).Failures.ToList();
        Assert.Contains(error, e => e.Contains("Speech:TextToSpeech:a: model 'haiku' — provider 'claude' does not support speech synthesis", StringComparison.Ordinal));
        Assert.Contains(error, e => e.Contains("model 'brak' does not exist", StringComparison.Ordinal));
        Assert.Contains(error, e => e.Contains("model 'gemini-tts' does not produce format 'mp3'", StringComparison.Ordinal));
        Assert.Contains(error, e => e.Contains("a:TimeoutSeconds", StringComparison.Ordinal));
        Assert.Contains(error, e => e.Contains("a:PauseMs", StringComparison.Ordinal));
        Assert.Contains(error, e => e.Contains("Voices:Zosia: no voice for model 'gpt-tts'", StringComparison.Ordinal));
        Assert.DoesNotContain(error, e => e.Contains("'inny' is neither a model", StringComparison.Ordinal));   // only a warning
        Assert.Contains(error, e => e.Contains("Speech:SpeechToText:c: model 'haiku' — provider 'claude' does not support speech transcription", StringComparison.Ordinal));
    }

    [Fact]
    public void Cast_voice_for_the_alias_then_for_the_provider_otherwise_unchanged()
    {
        using var host = Host(o =>
        {
            Providers(o, "http://127.0.0.1:1/");
            o.Speech.TextToSpeech["t"] = new()
            {
                Model = "gemini-tts",
                Fallback = ["gpt-tts"],
                Voices = new(StringComparer.OrdinalIgnoreCase) { ["Zosia"] = new() { ["gemini-tts"] = "Leda", ["openai"] = "coral" } },
            };
        });
        var route = host.GetRequiredService<IZiarno>().TextToSpeechRoute("t");
        Assert.Equal("Leda", route.VoiceFor("zosia", route.Candidates[0]));
        Assert.Equal("coral", route.VoiceFor("Zosia", route.Candidates[1]));
        Assert.Equal("Puck", route.VoiceFor("Puck", route.Candidates[0]));
        Assert.Equal("wav", route.Format);
        Assert.Throws<InvalidOperationException>(() => host.GetRequiredService<IZiarno>().TextToSpeech("nieznane"));
    }

    // ---------------------------------------------------------------- the pipeline on a local socket

    [Fact]
    public async Task Failover_after_a_provider_error_with_records_and_cost_from_pricing()
    {
        var broken = Server(_ => Reply.Json(500, """{"error":{"message":"awaria (test)","type":"server_error"}}"""));
        var openai = Server(_ => Reply.Sse(Fixture("openai-tts-sse.txt")));
        using var host = Host(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["zly"] = new() { Type = "OpenAI", Endpoint = broken.Url + "v1", ApiKey = "k" };
            o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = openai.Url + "v1", ApiKey = "k" };
            o.Models["zly-tts"] = new() { Provider = "zly", Model = "gpt-4o-mini-tts", Pricing = GptTts };
            o.Models["gpt-tts"] = new() { Provider = "openai", Model = "gpt-4o-mini-tts", Pricing = GptTts };
            o.Speech.TextToSpeech["t"] = new() { Model = "zly-tts", Fallback = ["gpt-tts"], Voice = "coral", Instructions = "Spokojnie." };
        });
        var ai = host.GetRequiredService<IZiarno>();
        using var usage = UsageScope.Begin();
        var response = await ai.TextToSpeech("t").GetAudioAsync("Dzień dobry.", cancellationToken: Ct);
        Assert.Equal("gpt-tts", response.AdditionalProperties![ZiarnoKeys.Model]);
        var wav = SpeechAudio.ReadWav(response.GetAudio().Data.Span);
        Assert.Equal(5 * 48, wav.Data.Length);
        Assert.Collection(
            usage.Records,
            failed => { Assert.Equal("zly-tts", failed.Model); Assert.Equal(LlmErrorKind.ServerError, failed.Error); Assert.Null(failed.Cost); },
            ok =>
            {
                Assert.Equal("text-to-speech", ok.Operation);
                Assert.Equal(GptTts.Calculate(response.Usage), ok.Cost);
                Assert.Equal(response.AdditionalProperties[ZiarnoKeys.Cost], ok.Cost);
                Assert.Equal(ok.Cost, response.GetCost()); // the cost is also available without the AdditionalProperties key
                Assert.Equal("gpt-tts", response.GetModelAlias());
                Assert.True(ok.AudioDurationMs > 0);
            });
        var sent = JsonNode.Parse(openai.Requests.Single().Text)!;
        Assert.Equal("coral", (string?)sent["voice"]);
        Assert.Equal("Spokojnie.", (string?)sent["instructions"]);
        Assert.Equal("/v1/audio/speech", openai.Requests.Single().Path);
        Assert.Contains(ai.ModelStatuses(), s => s.Model == "zly-tts" && s.State == ModelState.Failing);
    }

    [Fact]
    public async Task Dialog_without_native_support_goes_turn_by_turn_with_voices_from_the_cast()
    {
        var openai = Server(_ => Reply.Sse(Fixture("openai-tts-sse.txt")));
        using var host = Host(o =>
        {
            Providers(o, openai.Url);
            o.Speech.TextToSpeech["t"] = new()
            {
                Model = "gpt-tts",
                PauseMs = 100,
                Voices = new(StringComparer.OrdinalIgnoreCase) { ["Zosia"] = new() { ["gpt-tts"] = "coral" }, ["Kuba"] = new() { ["gpt-tts"] = "ash" } },
            };
        });
        using var usage = UsageScope.Begin();
        var response = await host.GetRequiredService<IZiarno>().TextToSpeech("t")
            .GetDialogAudioAsync([new("Zosia", "Cześć."), new("Kuba", "Hej."), new("Zosia", "Idziemy?")], cancellationToken: Ct);
        Assert.Equal(["coral", "ash", "coral"], openai.Requests.Select(r => (string?)JsonNode.Parse(r.Text)!["voice"]));
        Assert.Equal(["Cześć.", "Hej.", "Idziemy?"], openai.Requests.Select(r => (string?)JsonNode.Parse(r.Text)!["input"]));
        var pcm = SpeechAudio.ReadWav(response.GetAudio().Data.Span);
        Assert.Equal((3 * 240) + (2 * 4800), pcm.Data.Length);   // 100 ms of silence = 4800 bytes
        var record = Assert.Single(usage.Records);
        Assert.Equal(GptTts.Calculate(response.Usage), record.Cost);
        Assert.Equal(3 * OneSseUsage().OutputTokenCount, record.OutputTokens);
    }

    [Fact]
    public async Task Dialog_is_native_in_Gemini_for_two_characters_and_separate_for_three()
    {
        var gemini = Server(_ => Reply.Json(200, Fixture("gemini-tts-dialog.json")));
        using var host = Host(o =>
        {
            Providers(o, gemini.Url);
            o.Speech.TextToSpeech["t"] = new()
            {
                Model = "gemini-tts-api",
                Voices = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["Zosia"] = new() { ["gemini-tts-api"] = "Leda" }, ["Kuba"] = new() { ["gemini-tts-api"] = "Puck" }, ["Ola"] = new() { ["gemini-tts-api"] = "Aoede" },
                },
            };
        });
        var tts = host.GetRequiredService<IZiarno>().TextToSpeech("t");
        await tts.GetDialogAudioAsync([new("Zosia", "Cześć."), new("Kuba", "Hej.")], cancellationToken: Ct);
        var request = Assert.Single(gemini.Requests);
        Assert.Equal("/v1beta/models/gemini-3.8-flash-tts:generateContent", request.Path);
        Assert.Equal("k", request.Headers["x-goog-api-key"]);
        var body = JsonNode.Parse(request.Text)!;
        Assert.Equal(2, body["contents"]![0]!["parts"]!.AsArray().Count);
        Assert.Equal("Puck", (string?)body["generationConfig"]!["speechConfig"]!["multiSpeakerVoiceConfig"]!["speakerVoiceConfigs"]![1]!["voiceConfig"]!["prebuiltVoiceConfig"]!["voiceName"]);

        gemini.Requests.Clear();
        await tts.GetDialogAudioAsync([new("Zosia", "Cześć."), new("Kuba", "Hej."), new("Ola", "Siema.")], cancellationToken: Ct);
        Assert.Equal(["Leda", "Puck", "Aoede"],
            gemini.Requests.Select(r => (string?)JsonNode.Parse(r.Text)!["generationConfig"]!["speechConfig"]!["voiceConfig"]!["prebuiltVoiceConfig"]!["voiceName"]));
    }

    [Fact]
    public async Task Azure_long_dialog_in_SSML_chunks_cost_from_characters_and_SSML_only_on_Azure()
    {
        var pcm = FixtureBytes("azure-tts-raw.pcm");
        var azure = Server(_ => new Reply(200, "audio/basic", pcm));
        var openai = Server(_ => Reply.Sse(Fixture("openai-tts-sse.txt")));
        using var host = Host(o =>
        {
            Providers(o, openai.Url);
            o.Providers["azure-speech"] = new() { Type = "AzureSpeech", Endpoint = azure.Url, ApiKey = "klucz", Settings = { ["SsmlMaxVoices"] = "2" } };
            o.Models["azure-hd"] = new() { Provider = "azure-speech", Model = "dragon-hd", Pricing = AzureHd };
            o.Speech.TextToSpeech["t"] = new()
            {
                Model = "azure-hd",
                Language = "pl-PL",
                PauseMs = 0,
                Voices = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["Zosia"] = new() { ["azure-hd"] = "en-US-Emma:DragonHDLatestNeural" }, ["Kuba"] = new() { ["azure-hd"] = "en-US-Andrew:DragonHDLatestNeural" },
                },
            };
            o.Speech.TextToSpeech["ssml"] = new() { Model = "gpt-tts", Fallback = ["azure-hd"] };
        });
        var ai = host.GetRequiredService<IZiarno>();
        SpeechTurn[] turns = [new("Zosia", "Jeden."), new("Kuba", "Dwa."), new("Zosia", "Trzy."), new("Kuba", "Cztery."), new("Zosia", "Pięć.")];
        using var usage = UsageScope.Begin();
        var response = await ai.TextToSpeech("t").GetDialogAudioAsync(turns, cancellationToken: Ct);
        Assert.Equal(3, azure.Requests.Count);
        Assert.All(azure.Requests, r =>
        {
            Assert.Equal("/cognitiveservices/v1", r.Path);
            Assert.Equal("klucz", r.Headers["Ocp-Apim-Subscription-Key"]);
            Assert.Equal("raw-24khz-16bit-mono-pcm", r.Headers["X-Microsoft-OutputFormat"]);
            Assert.InRange(r.Text.Split("<voice ").Length - 1, 1, 2);
            Assert.Contains("<lang xml:lang=\"pl-PL\">", r.Text, StringComparison.Ordinal);
        });
        Assert.Equal(3 * pcm.Length, SpeechAudio.ReadWav(response.GetAudio().Data.Span).Data.Length);
        var record = Assert.Single(usage.Records);
        Assert.Equal(turns.Sum(t => t.Text.Length), record.Characters);
        Assert.Equal(turns.Sum(t => t.Text.Length) * 22m / 1_000_000m, record.Cost);

        // SSML from code: the OpenAI model (no SSML) is skipped, the document goes to Azure unchanged, characters are counted without markup.
        azure.Requests.Clear();
        const string Ssml = "<speak version=\"1.0\" xml:lang=\"pl-PL\"><voice name=\"pl-PL-ZofiaNeural\">Dzień dobry.</voice></speak>";
        var fromSsml = await ai.TextToSpeech("ssml").GetAudioAsync(Ssml, new ZiarnoTextToSpeechOptions { Ssml = true }, Ct);
        Assert.Empty(openai.Requests);
        Assert.Equal(Ssml, Assert.Single(azure.Requests).Text);
        Assert.Equal(12, fromSsml.Usage!.AdditionalCounts![ZiarnoKeys.Characters]);
    }

    /// <summary>A language lesson: one character speaks English and Polish. Every line goes in its own language, with no extra requests when there is only one.</summary>
    [Fact]
    public async Task Lines_of_one_character_in_different_languages_each_go_in_their_own()
    {
        var pcm = FixtureBytes("azure-tts-raw.pcm");
        var azure = Server(_ => new Reply(200, "audio/basic", pcm));
        using var host = Host(o =>
        {
            Providers(o, "http://127.0.0.1:1/");
            o.Providers["azure-speech"] = new() { Type = "AzureSpeech", Endpoint = azure.Url, ApiKey = "klucz", Settings = { ["SsmlMaxVoices"] = "3" } };
            o.Models["azure-hd"] = new() { Provider = "azure-speech", Model = "dragon-hd", Pricing = AzureHd };
            o.Speech.TextToSpeech["t"] = new()
            {
                Model = "azure-hd",
                Language = "pl-PL",
                PauseMs = 0,
                Voices = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["Nauczyciel"] = new() { ["azure-hd"] = "de-DE-Florian:DragonHDLatestNeural" }, ["Kuba"] = new() { ["azure-hd"] = "de-DE-Seraphina:DragonHDLatestNeural" },
                },
            };
        });
        var tts = host.GetRequiredService<IZiarno>().TextToSpeech("t");
        SpeechTurn english = new("Nauczyciel", "Repeat after me: good morning.") { Language = "en-US" };
        SpeechTurn polish = new("Nauczyciel", "To znaczy dzień dobry.");

        using var usage = UsageScope.Begin();
        var response = await tts.GetDialogAudioAsync([english, polish, polish with { Language = "pl-PL" }], cancellationToken: Ct);
        Assert.Collection(
            azure.Requests,
            r => Assert.Contains("<lang xml:lang=\"en-US\">Repeat after me: good morning.</lang>", r.Text, StringComparison.Ordinal),
            r => Assert.Contains("<lang xml:lang=\"pl-PL\">To znaczy dzień dobry.\nTo znaczy dzień dobry.</lang>", r.Text, StringComparison.Ordinal));
        Assert.Equal(2 * pcm.Length, SpeechAudio.ReadWav(response.GetAudio().Data.Span).Data.Length);
        Assert.Single(usage.Records);

        // A dialog split into parts of 3 lines: the second part has only one character.
        azure.Requests.Clear();
        await tts.GetDialogAudioAsync([new("Kuba", "Jeden."), new("Nauczyciel", "Dwa."), new("Kuba", "Trzy."), polish, english], cancellationToken: Ct);
        Assert.Equal(3, azure.Requests.Count);
        Assert.Contains(azure.Requests, r => r.Text.Contains("<lang xml:lang=\"pl-PL\">To znaczy dzień dobry.</lang>", StringComparison.Ordinal));
        Assert.Contains(azure.Requests, r => r.Text.Contains("<lang xml:lang=\"en-US\">Repeat after me: good morning.</lang>", StringComparison.Ordinal));

        azure.Requests.Clear();
        await tts.GetDialogAudioAsync([polish, polish], cancellationToken: Ct);
        Assert.Single(azure.Requests);
    }

    [Fact]
    public async Task Budget_over_the_limit_stops_synthesis_before_sending()
    {
        var openai = Server(_ => Reply.Sse(Fixture("openai-tts-sse.txt")));
        using var host = Host(o =>
        {
            Providers(o, openai.Url);
            o.Speech.TextToSpeech["t"] = new() { Model = "gpt-tts", Voice = "coral" };
        }, configureServices: s => s.AddSingleton<ILlmBudget>(new InMemoryLlmBudget(new BudgetLimits(TenantDaily: 0.000001m))));
        using var payer = LlmBudget.For(new BudgetSubject("firma-a"));
        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().TextToSpeech("t").GetAudioAsync(new string('a', 2000), cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.BudgetExceeded, error.Kind);
        Assert.Empty(openai.Requests);
    }

    /// <summary>Task timeout with a fallback model: no retries, the next model is used at once.</summary>
    [Fact]
    public async Task Task_timeout_with_a_silent_provider_goes_straight_to_the_fallback()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var held = new ConcurrentBag<Socket>();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    held.Add(await silent.AcceptSocketAsync());
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }, Ct);
        var openai = Server(_ => Reply.Sse(Fixture("openai-tts-sse.txt")));
        using var host = Host(o =>
        {
            Providers(o, openai.Url);
            o.Retry.MaxRetries = 3;   // a timeout with a fallback model is not retried anyway
            o.Providers["cichy"] = new() { Type = "OpenAI", Endpoint = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/v1", ApiKey = "k", TimeoutSeconds = 60 };
            o.Models["cichy-tts"] = new() { Provider = "cichy", Model = "gpt-4o-mini-tts" };
            o.Speech.TextToSpeech["t"] = new() { Model = "cichy-tts", Fallback = ["gpt-tts"], Voice = "coral", TimeoutSeconds = 1 };
        });
        var watch = Stopwatch.StartNew();
        var response = await host.GetRequiredService<IZiarno>().TextToSpeech("t").GetAudioAsync("Tekst.", cancellationToken: Ct);
        Assert.Equal("gpt-tts", response.AdditionalProperties![ZiarnoKeys.Model]);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 5);
        Assert.Single(held);   // one attempt, no retries
        foreach (var socket in held)
        {
            socket.Dispose();
        }
    }

    [Fact]
    public async Task Transcription_language_from_the_task_type_from_the_header_cost_from_duration_and_Whisper_fallback()
    {
        var openai = Server(_ => Reply.Json(200, Fixture("openai-stt-duration.json")));
        var whisper = Server(_ => Reply.Json(200, Fixture("whisper-cpp-verbose.json")));
        using var host = Host(o =>
        {
            Providers(o, openai.Url);
            o.Providers["mac"] = new() { Type = "WhisperCpp", Endpoint = whisper.Url };
            o.Models["whisper"] = new() { Provider = "mac", Model = "whisper-large-v3-turbo", Local = true };
            o.Speech.SpeechToText["t"] = new() { Model = "gpt-transcribe", Language = "pl-PL", Prompt = "Ziarno" };
            o.Speech.SpeechToText["lokalnie"] = new() { Model = "whisper", Language = "pl" };
        });
        var ai = host.GetRequiredService<IZiarno>();
        var wav = SpeechAudio.ToWav(new PcmAudio(new byte[48_000], 24_000));
        using var usage = UsageScope.Begin();
        var text = await ai.SpeechToText("t").GetTextAsync(new MemoryStream(wav), cancellationToken: Ct);
        Assert.Equal("Ile to jest dwa plus dwa?", text.Text);
        var request = Assert.Single(openai.Requests);
        Assert.Equal("/v1/audio/transcriptions", request.Path);
        Assert.Contains("name=language\r\n\r\npl\r\n", request.Text.Replace("\"", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("filename=audio.wav", request.Text.Replace("\"", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("Content-Type: audio/wav", request.Text, StringComparison.Ordinal);
        var record = Assert.Single(usage.Records);
        Assert.Equal("speech-to-text", record.Operation);
        Assert.Equal(3000, record.AudioDurationMs);
        Assert.Equal(3000 / 60_000m * 0.0045m, record.Cost);
        Assert.Equal(record.Cost, text.GetCost()); // the cost is public, without the AdditionalProperties key
        Assert.Equal("gpt-transcribe", text.GetModelAlias());

        var local = await ai.SpeechToText("lokalnie").GetTextAsync(new MemoryStream(wav), cancellationToken: Ct);
        Assert.Equal("Ile to jest 2 plus 2?", local.Text);
        Assert.Equal("/inference", Assert.Single(whisper.Requests).Path);
        Assert.Contains("verbose_json", whisper.Requests.Single().Text, StringComparison.Ordinal);
        Assert.Null(usage.Records[^1].Cost);
        Assert.Null(local.GetCost()); // a local model without pricing
        Assert.Equal("whisper", local.GetModelAlias());
        Assert.Null(new SpeechToTextResponse("tekst spoza Ziarna").GetCost());
    }

    [Fact]
    public async Task Without_credentials_the_model_is_skipped_and_the_request_goes_to_the_fallback()
    {
        var openai = Server(_ => Reply.Sse(Fixture("openai-tts-sse.txt")));
        using var host = Host(o =>
        {
            o.FailOnMissingCredentials = false;
            Providers(o, openai.Url);
            o.Providers["azure-speech"] = new() { Type = "AzureSpeech", Settings = { ["Region"] = "swedencentral" } };
            o.Models["azure-hd"] = new() { Provider = "azure-speech", Model = "dragon-hd", Pricing = AzureHd };
            o.Speech.TextToSpeech["t"] = new()
            {
                Model = "azure-hd",
                Fallback = ["gpt-tts"],
                Voices = new(StringComparer.OrdinalIgnoreCase) { ["Zosia"] = new() { ["azure-hd"] = "en-US-Emma:DragonHDLatestNeural", ["gpt-tts"] = "coral" } },
                Voice = "Zosia",
            };
        });
        var response = await host.GetRequiredService<IZiarno>().TextToSpeech("t").GetAudioAsync("Tekst.", cancellationToken: Ct);
        Assert.Equal("gpt-tts", response.AdditionalProperties![ZiarnoKeys.Model]);
        Assert.Equal("coral", (string?)JsonNode.Parse(openai.Requests.Single().Text)!["voice"]);
    }

    [Fact]
    public async Task Invalid_synthesis_request_throws_at_once()
    {
        using var host = Host(o =>
        {
            Providers(o, "http://127.0.0.1:1/");
            o.Speech.TextToSpeech["t"] = new() { Model = "gpt-tts" };
            o.Speech.TextToSpeech["g"] = new() { Model = "gemini-tts-api" };
        });
        var tts = host.GetRequiredService<IZiarno>().TextToSpeech("t");
        await Assert.ThrowsAsync<ArgumentException>(() => tts.GetAudioAsync(" ", cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => tts.GetDialogAudioAsync([], cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            tts.GetDialogAudioAsync([new("A", "x"), new("B", "y")], new ZiarnoTextToSpeechOptions { AudioFormat = "mp3" }, Ct));
        var notSupported = await Assert.ThrowsAsync<NotSupportedException>(() =>
            host.GetRequiredService<IZiarno>().TextToSpeech("g").GetAudioAsync("<speak/>", new ZiarnoTextToSpeechOptions { Ssml = true }, Ct));
        Assert.Contains("SSML", notSupported.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- edge cases

    /// <summary>Several WAV parts in one response: the samples are joined and the header of the first part does not cut off the rest.</summary>
    [Fact]
    public void Gemini_several_WAV_parts_are_joined_into_PCM()
    {
        var root = JsonNode.Parse(Fixture("gemini-tts-single.json"))!;
        var parts = root["candidates"]![0]!["content"]!["parts"]!.AsArray();
        parts.AddNode(parts[0]!.DeepClone());
        using var document = JsonDocument.Parse(root.ToJsonString());
        var audio = GeminiTextToSpeechClient.Parse(document.RootElement, "vertex", "gemini-3.8-flash-tts").GetAudio();
        var single = SpeechAudio.ToPcm(Convert.FromBase64String((string)parts[0]!["inlineData"]!["data"]!), "audio/wav");
        Assert.Equal("audio/pcm;rate=24000", audio.MediaType);
        Assert.Equal(2 * single.Data.Length, audio.Data.Length);
    }

    [Fact]
    public async Task OpenAI_TTS_corrupted_stream_is_a_transient_error()
    {
        string[] broken = ["{\"type\":\"speech.audio.delta\",\"audio\":\"AAA", "{\"type\":\"speech.audio.done\",\"usage\":{}}"];
        var error = await Assert.ThrowsAsync<LlmException>(() => OpenAITextToSpeechClient.ParseStreamAsync(broken.ToAsyncEnumerable(), "openai", "m"));
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        string[] badAudio = ["{\"type\":\"speech.audio.delta\",\"audio\":\"***\"}"];
        error = await Assert.ThrowsAsync<LlmException>(() => OpenAITextToSpeechClient.ParseStreamAsync(badAudio.ToAsyncEnumerable(), "openai", "m"));
        Assert.Equal(LlmErrorKind.Unavailable, error.Kind);
        Assert.True(OpenAITextToSpeechClient.BilledByCharacters("moje-tts-1-hd"));
        Assert.Throws<ArgumentOutOfRangeException>(() => SpeechAudio.Concat([new PcmAudio([0, 0], 24_000)], TimeSpan.FromMilliseconds(-1)));
    }

    [Fact]
    public void Cast_empty_voice_of_an_alias_does_not_hide_the_voice_of_the_provider()
    {
        using var host = Host(o =>
        {
            Providers(o, "http://127.0.0.1:1/");
            o.Speech.TextToSpeech["t"] = new()
            {
                Model = "gpt-tts",
                Voices = new(StringComparer.OrdinalIgnoreCase) { ["Zosia"] = new() { ["gpt-tts"] = "", ["openai"] = "coral" } },
            };
        });
        var route = host.GetRequiredService<IZiarno>().TextToSpeechRoute("t");
        Assert.Equal("coral", route.VoiceFor("Zosia", route.Primary));
    }

    // ---------------------------------------------------------------- helpers

    private static UsageDetails OneSseUsage()
    {
        var events = Fixture("openai-tts-sse.txt").Split('\n').Where(l => l.StartsWith("data: ", StringComparison.Ordinal)).Select(l => l[6..]);
        return OpenAITextToSpeechClient.ParseStreamAsync(events.ToAsyncEnumerable(), "openai", "m").GetAwaiter().GetResult().Usage;
    }

    /// <summary>OpenAI and Gemini API providers at the address of the local server, with synthesis and transcription models.</summary>
    private static void Providers(ZiarnoOptions o, string url)
    {
        o.Retry.MaxRetries = 0;
        o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = url + "v1", ApiKey = "k", TimeoutSeconds = 5 };
        o.Providers["gemini-api"] = new() { Type = "GeminiApi", Endpoint = url + "v1beta", ApiKey = "k", TimeoutSeconds = 5 };
        o.Models["gpt-tts"] = new() { Provider = "openai", Model = "gpt-4o-mini-tts", Pricing = GptTts };
        o.Models["gemini-tts"] = new() { Provider = "gemini-api", Model = "gemini-3.8-flash-tts", Pricing = GeminiTts };
        o.Models["gemini-tts-api"] = new() { Provider = "gemini-api", Model = "gemini-3.8-flash-tts", Pricing = GeminiTts };
        o.Models["gpt-transcribe"] = new() { Provider = "openai", Model = "gpt-transcribe", Pricing = new() { AudioInputPerMinute = 0.0045m } };
    }

    private static ServiceProvider Host(Action<ZiarnoOptions> configure, Action<ZiarnoBuilder>? builder = null, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        configureServices?.Invoke(services);
        var ziarno = services.AddZiarno(configure).AddOpenAI().AddGoogle().AddOllama();
        builder?.Invoke(ziarno);
        return services.BuildServiceProvider();
    }

    private SpeechServer Server(Func<SpeechServer.Request, Reply> route)
    {
        var server = new SpeechServer(route);
        _servers.Add(server);
        return server;
    }

    /// <summary>A response of the local server (binary content, such as Azure audio, or text).</summary>
    internal sealed record Reply(int Status, string ContentType, byte[] Body)
    {
        public static Reply Json(int status, string body) => new(status, "application/json", Encoding.UTF8.GetBytes(body));

        public static Reply Sse(string body) => new(200, "text/event-stream", Encoding.UTF8.GetBytes(body));
    }

    /// <summary>A local HTTP/1.1 server on a socket: stores requests (path, headers, body) and answers with recordings.</summary>
    internal sealed class SpeechServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<Request, Reply> _route;

        public SpeechServer(Func<Request, Reply> route)
        {
            _route = route;
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        public ConcurrentQueue<Request> Requests { get; private set; } = new();

        public void Dispose() => _listener.Stop();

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

                _ = ServeAsync(socket);
            }
        }

        private async Task ServeAsync(Socket socket)
        {
            try
            {
                var request = await ReadAsync(socket);
                Requests.Enqueue(request);
                var reply = _route(request);
                await socket.SendAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {reply.Status} X\r\nContent-Type: {reply.ContentType}\r\nContent-Length: {reply.Body.Length}\r\nConnection: close\r\n\r\n"));
                await socket.SendAsync(reply.Body);
                socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
            }
            finally
            {
                socket.Dispose();
            }
        }

        private static async Task<Request> ReadAsync(Socket socket)
        {
            var buffer = new List<byte>();
            var chunk = new byte[65536];
            var headerEnd = -1;
            var length = 0;
            var head = "";
            while (true)
            {
                var read = await socket.ReceiveAsync(chunk);
                if (read == 0)
                {
                    break;
                }

                buffer.AddRange(chunk.AsSpan(0, read).ToArray());
                if (headerEnd < 0)
                {
                    var text = Encoding.ASCII.GetString([.. buffer]);
                    var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (end >= 0)
                    {
                        headerEnd = end + 4;
                        head = text[..end];
                        var line = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                        length = line is null ? 0 : int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    }
                }

                if (headerEnd >= 0 && buffer.Count >= headerEnd + length)
                {
                    break;
                }
            }

            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            var headers = lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
                .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First()[1].Trim(), StringComparer.OrdinalIgnoreCase);
            var body = headerEnd < 0 ? [] : buffer.Skip(headerEnd).ToArray();
            return new Request(parts[0], parts.Length > 1 ? parts[1].Split('?')[0] : "", headers, body);
        }

        /// <summary>A request: method, path, headers, body.</summary>
        internal sealed record Request(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)
        {
            public string Text => Encoding.UTF8.GetString(Body);
        }
    }

    /// <summary>Partial audio with a finish reason other than STOP is an error, not a shorter recording reported as a success.</summary>
    [Theory]
    [InlineData("OTHER", LlmErrorKind.ServerError, false)]
    [InlineData("MAX_TOKENS", LlmErrorKind.OutputTruncated, false)]
    [InlineData("SAFETY", LlmErrorKind.ContentFiltered, false)]
    [InlineData("MAX_TOKENS", LlmErrorKind.OutputTruncated, true)]
    [InlineData("SPII", LlmErrorKind.ContentFiltered, true)]
    public async Task Gemini_TTS_cut_off_audio_is_an_error_not_a_success(string finishReason, LlmErrorKind expected, bool withoutAudio)
    {
        // A recording of a real response; only the finish reason is changed.
        var root = JsonNode.Parse(Fixture("gemini-tts-single.json"))!;
        root["candidates"]![0]!["finishReason"] = finishReason;
        if (withoutAudio)
        {
            root["candidates"]![0]!["content"]!["parts"]!.AsArray().Clear();
        }

        var body = root.ToJsonString();
        var gemini = Server(_ => Reply.Json(200, body));
        using var host = Host(o =>
        {
            Providers(o, gemini.Url);
            o.Speech.TextToSpeech["t"] = new() { Model = "gemini-tts-api", Voice = "Kore" };
        });

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().TextToSpeech("t").GetAudioAsync("Dzień dobry.", cancellationToken: Ct));

        Assert.Equal(expected, error.Kind);
        Assert.Equal(finishReason, error.ProviderCode);
        Assert.Single(gemini.Requests);
    }

    /// <summary>A candidate stopped by a filter often has no content at all; unreadable audio is an error too, and both were billed.</summary>
    [Theory]
    [InlineData("SAFETY", null, LlmErrorKind.ContentFiltered)]
    [InlineData("MAX_TOKENS", null, LlmErrorKind.OutputTruncated)]
    [InlineData("OTHER", null, LlmErrorKind.ServerError)]
    [InlineData("STOP", "not base64!", LlmErrorKind.ServerError)]
    [InlineData("SAFETY", "not base64!", LlmErrorKind.ContentFiltered)]
    public async Task Gemini_TTS_reason_comes_before_the_content_and_the_response_is_billed(string finishReason, string? audio, LlmErrorKind expected)
    {
        // A recording of a real response with another finish reason, and without its content or with other audio data.
        var root = JsonNode.Parse(Fixture("gemini-tts-single.json"))!;
        var candidate = root["candidates"]![0]!.AsObject();
        candidate["finishReason"] = finishReason;
        if (audio is null)
        {
            candidate.Remove("content");
        }
        else
        {
            candidate["content"]!["parts"]![0]!["inlineData"]!["data"] = audio;
        }

        var body = root.ToJsonString();
        var gemini = Server(_ => Reply.Json(200, body));
        using var host = Host(o =>
        {
            Providers(o, gemini.Url);
            o.Retry.MaxRetries = 0;
            o.Speech.TextToSpeech["t"] = new() { Model = "gemini-tts-api", Voice = "Kore" };
        });
        using var usage = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().TextToSpeech("t").GetAudioAsync("Dzień dobry.", cancellationToken: Ct));

        Assert.Equal(expected, error.Kind);
        Assert.Equal(finishReason == "STOP" ? null : finishReason, error.ProviderCode);
        Assert.Equal(((8 * 0.50m) + (51 * 9.00m)) / 1_000_000m, Assert.Single(usage.Records).Cost);
    }

    /// <summary>A period in an amount, a date or an abbreviation does not end a sentence; parts of a long text are separate recordings.</summary>
    [Theory]
    [InlineData("Strony ustalają, że zapłata wynosi 12.500 zł brutto w terminie.", 40, "12.500 zł")]
    [InlineData("Umowę zawarto w Poznaniu dnia 15.03.2026 roku między stronami.", 36, "15.03.2026 roku")]
    [InlineData("Wykonawca odpowiada zgodnie z art. 15 ust. 2 umowy ramowej z bankiem.", 40, "art. 15")]
    public void SplitText_does_not_cut_an_amount_a_date_or_after_an_abbreviation(string text, int max, string whole)
    {
        var parts = OpenAITextToSpeechClient.SplitText(text, max);

        Assert.All(parts, p => Assert.True(p.Length <= max));
        Assert.Contains(parts, p => p.Contains(whole, StringComparison.Ordinal));
        Assert.Equal(text.Replace(" ", "", StringComparison.Ordinal), string.Concat(parts).Replace(" ", "", StringComparison.Ordinal));
    }

    /// <summary>A transcription cut off by the limit or a filter is an error with a cost, not a shorter text reported as a success.</summary>
    [Theory]
    [InlineData("MAX_TOKENS", LlmErrorKind.OutputTruncated)]
    [InlineData("RECITATION", LlmErrorKind.ContentFiltered)]
    public async Task Gemini_cut_off_transcription_is_an_error_not_a_success(string finishReason, LlmErrorKind expected)
    {
        // A recording of a real response; only the finish reason is changed.
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-text-after-limit.json")))!;
        root["candidates"]![0]!["finishReason"] = finishReason;
        var body = root.ToJsonString();
        var gemini = Server(_ => Reply.Json(200, body));
        using var host = Host(o =>
        {
            Providers(o, gemini.Url);
            o.Models["gemini-stt"] = new() { Provider = "gemini-api", Model = "gemini-3.8-flash", Pricing = GeminiTts };
            o.Speech.SpeechToText["t"] = new() { Model = "gemini-stt", Language = "pl" };
        });
        var wav = SpeechAudio.ToWav(new PcmAudio(new byte[48_000], 24_000));
        using var usage = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().SpeechToText("t").GetTextAsync(new MemoryStream(wav), cancellationToken: Ct));

        Assert.Equal(expected, error.Kind);
        Assert.Equal(finishReason, error.ProviderCode);
        Assert.Single(gemini.Requests);
        var record = Assert.Single(usage.Records);
        Assert.False(record.Success);
        Assert.Equal(expected, record.Error);
        Assert.Equal(((401 * 0.50m) + (84 * 9.00m)) / 1_000_000m, record.Cost);   // a rejected response is billed too
    }

    /// <summary>A cut-off recording is billed: the usage of every attempt, also of a retried one, goes to the record with its cost.</summary>
    [Theory]
    [InlineData("OTHER", 0, LlmErrorKind.ServerError)]
    [InlineData("OTHER", 1, LlmErrorKind.ServerError)]
    [InlineData("MAX_TOKENS", 0, LlmErrorKind.OutputTruncated)]
    [InlineData("SAFETY", 0, LlmErrorKind.ContentFiltered)]
    public async Task Gemini_TTS_cut_off_audio_records_the_cost_of_every_attempt(string finishReason, int retries, LlmErrorKind expected)
    {
        // A recording of a real response; only the finish reason is changed.
        var root = JsonNode.Parse(Fixture("gemini-tts-single.json"))!;
        root["candidates"]![0]!["finishReason"] = finishReason;
        var body = root.ToJsonString();
        var gemini = Server(_ => Reply.Json(200, body));
        using var host = Host(o =>
        {
            Providers(o, gemini.Url);
            o.Retry.MaxRetries = retries;
            o.Retry.BaseDelayMs = 1;
            o.Speech.TextToSpeech["t"] = new() { Model = "gemini-tts-api", Voice = "Kore" };
        });
        using var usage = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().TextToSpeech("t").GetAudioAsync("Dzień dobry.", cancellationToken: Ct));

        Assert.Equal(expected, error.Kind);
        Assert.Equal(retries + 1, gemini.Requests.Count());
        var record = Assert.Single(usage.Records);
        Assert.Equal("abandoned", record.Operation);
        Assert.False(record.Success);
        Assert.Equal(expected, record.Error);
        Assert.Equal((retries + 1) * ((8 * 0.50m) + (51 * 9.00m)) / 1_000_000m, record.Cost);
    }

    /// <summary>A transcription interrupted by Gemini (OTHER, MALFORMED_RESPONSE) is billed for every attempt, also when the retry succeeds.</summary>
    [Theory]
    [InlineData("OTHER", false)]
    [InlineData("MALFORMED_RESPONSE", false)]
    [InlineData("OTHER", true)]
    public async Task Gemini_interrupted_transcription_records_the_cost_of_every_attempt(string finishReason, bool recovers)
    {
        // A recording of a real response; only the finish reason is changed.
        var recorded = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gemini-text-after-limit.json"));
        var root = JsonNode.Parse(recorded)!;
        root["candidates"]![0]!["finishReason"] = finishReason;
        var broken = root.ToJsonString();
        var calls = 0;
        var gemini = Server(_ => Reply.Json(200, Interlocked.Increment(ref calls) > 1 && recovers ? recorded : broken));
        using var host = Host(o =>
        {
            Providers(o, gemini.Url);
            o.Retry.MaxRetries = 1;
            o.Retry.BaseDelayMs = 1;
            o.Models["gemini-stt"] = new() { Provider = "gemini-api", Model = "gemini-3.8-flash", Pricing = GeminiTts };
            o.Speech.SpeechToText["t"] = new() { Model = "gemini-stt", Language = "pl" };
        });
        var wav = SpeechAudio.ToWav(new PcmAudio(new byte[48_000], 24_000));
        using var usage = UsageScope.Begin();
        var client = host.GetRequiredService<IZiarno>().SpeechToText("t");

        if (recovers)
        {
            var response = await client.GetTextAsync(new MemoryStream(wav), cancellationToken: Ct);
            Assert.NotEmpty(response.Text);
        }
        else
        {
            var error = await Assert.ThrowsAsync<LlmException>(() => client.GetTextAsync(new MemoryStream(wav), cancellationToken: Ct));
            Assert.Equal((LlmErrorKind.ServerError, finishReason), (error.Kind, error.ProviderCode));
        }

        Assert.Equal(2, calls);
        var record = Assert.Single(usage.Records);
        Assert.Equal(recovers, record.Success);
        Assert.Equal(2 * ((401 * 0.50m) + (84 * 9.00m)) / 1_000_000m, record.Cost);
    }
}

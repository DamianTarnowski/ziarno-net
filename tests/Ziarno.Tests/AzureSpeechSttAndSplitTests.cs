using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>
/// Azure AI Speech transcription (Fast Transcription REST API for EU profiles) and automatic splitting of
/// long text into parts with safe MP3 joining (trimming ID3 and Xing/Info/VBRI frames) in <c>OpenAI</c> and <c>AzureSpeech</c>.
/// </summary>
public sealed class AzureSpeechSttAndSplitTests : IDisposable
{
    private static readonly ModelPricing AzureFastStt = new() { AudioInputPerMinute = 0.006m };
    private static readonly ModelPricing AzureNeuralTts = new() { CharactersPerMillion = 15m };
    private static readonly ModelPricing OpenAiTts1 = new() { CharactersPerMillion = 15m };

    private readonly List<IDisposable> _servers = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var server in _servers)
        {
            server.Dispose();
        }
    }

    // ---------------------------------------------------------------- AzureSpeech addresses and validation

    [Fact]
    public void AzureSpeech_TTS_and_STT_addresses_for_a_region_a_Foundry_domain_and_overrides()
    {
        // From Settings:Region alone (EU profile without Endpoint)
        var byRegion = new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Settings = { ["Region"] = "swedencentral" },
        };
        Assert.Equal("https://swedencentral.tts.speech.microsoft.com/cognitiveservices/v1", AzureSpeechSettings.UriFor(byRegion).AbsoluteUri);
        Assert.Equal("https://swedencentral.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15", AzureSpeechSettings.TranscriptionUriFor(byRegion).AbsoluteUri);

        // From a regional TTS Endpoint (existing configurations)
        var fromTtsHost = new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Endpoint = "https://swedencentral.tts.speech.microsoft.com",
        };
        Assert.Equal("https://swedencentral.tts.speech.microsoft.com/cognitiveservices/v1", AzureSpeechSettings.UriFor(fromTtsHost).AbsoluteUri);
        Assert.Equal("https://swedencentral.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15", AzureSpeechSettings.TranscriptionUriFor(fromTtsHost).AbsoluteUri);

        // Regional host api.cognitive.microsoft.com -> TTS goes to *.tts.speech.microsoft.com
        var fromCogHost = new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Endpoint = "https://swedencentral.api.cognitive.microsoft.com",
        };
        Assert.Equal("https://swedencentral.tts.speech.microsoft.com/cognitiveservices/v1", AzureSpeechSettings.UriFor(fromCogHost).AbsoluteUri);
        Assert.Equal("https://swedencentral.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15", AzureSpeechSettings.TranscriptionUriFor(fromCogHost).AbsoluteUri);

        // Custom Foundry / Cognitive Services domain: TTS uses /tts/cognitiveservices/v1, STT uses /speechtotext/...
        var fromCustom = new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Endpoint = "https://moj-zasob.cognitiveservices.azure.com/",
            Settings = { ["TranscriptionApiVersion"] = "2024-11-15" },
        };
        Assert.Equal("https://moj-zasob.cognitiveservices.azure.com/tts/cognitiveservices/v1", AzureSpeechSettings.UriFor(fromCustom).AbsoluteUri);
        Assert.Equal("https://moj-zasob.cognitiveservices.azure.com/speechtotext/transcriptions:transcribe?api-version=2024-11-15", AzureSpeechSettings.TranscriptionUriFor(fromCustom).AbsoluteUri);

        // Custom domain with the full TTS path: STT strips /tts/cognitiveservices/v1 instead of leaving /tts/...
        var fromCustomFullTts = new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Endpoint = "https://moj-zasob.cognitiveservices.azure.com/tts/cognitiveservices/v1",
        };
        Assert.Equal("https://moj-zasob.cognitiveservices.azure.com/tts/cognitiveservices/v1", AzureSpeechSettings.UriFor(fromCustomFullTts).AbsoluteUri);
        Assert.Equal("https://moj-zasob.cognitiveservices.azure.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15", AzureSpeechSettings.TranscriptionUriFor(fromCustomFullTts).AbsoluteUri);

        // Explicit Settings:TranscriptionEndpoint with a fragment and another query parameter: strips the fragment and appends api-version
        var explicitWithQueryAndFragment = new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Endpoint = "https://swedencentral.tts.speech.microsoft.com",
            Settings = { ["TranscriptionEndpoint"] = "https://eu-speech.cognitiveservices.azure.com/speechtotext/transcriptions:transcribe?foo=bar#frag" },
        };
        Assert.Equal(
            "https://eu-speech.cognitiveservices.azure.com/speechtotext/transcriptions:transcribe?foo=bar&api-version=2025-10-15",
            AzureSpeechSettings.TranscriptionUriFor(explicitWithQueryAndFragment).AbsoluteUri);

        // Local test address with the /cognitiveservices/v1 path and a fragment
        var fromLocal = new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Endpoint = "http://127.0.0.1:5000/cognitiveservices/v1#ignored",
        };
        Assert.Equal("http://127.0.0.1:5000/cognitiveservices/v1", AzureSpeechSettings.UriFor(fromLocal).AbsoluteUri);
        Assert.Equal("http://127.0.0.1:5000/speechtotext/transcriptions:transcribe?api-version=2025-10-15", AzureSpeechSettings.TranscriptionUriFor(fromLocal).AbsoluteUri);

        // Defense in depth without Validate(): an invalid region and an invalid api-version throw ArgumentException
        Assert.Throws<ArgumentException>(() => AzureSpeechSettings.UriFor(new ProviderOptions { Type = OpenAIProvider.AzureSpeechType, Settings = { ["Region"] = "evil.com#" } }));
        Assert.Throws<ArgumentException>(() => AzureSpeechSettings.TranscriptionUriFor(new ProviderOptions { Type = OpenAIProvider.AzureSpeechType, Settings = { ["Region"] = "swedencentral", ["TranscriptionApiVersion"] = "2025-10-15&x=1" } }));
    }

    [Fact]
    public void AzureSpeech_validation_of_transcription_settings_limits_and_region()
    {
        var provider = new OpenAIProvider();
        Assert.True(provider.SupportsSpeechToText(new ProviderOptions { Type = OpenAIProvider.AzureSpeechType }));

        var bad = provider.Validate("azure-eu", new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Endpoint = "ftp://zly-protokol.example",
            Settings =
            {
                ["Region"] = "sweden central!",
                ["TranscriptionEndpoint"] = "not-a-uri",
                ["TranscriptionApiVersion"] = "2025-10-15&x=1",
                ["ProfanityFilterMode"] = "UnknownMode",
                ["SsmlMaxChars"] = "0",
                ["SsmlMaxVoices"] = "-5",
                ["EnhancedMode"] = "moze",
            },
        }).ToList();

        Assert.Contains(bad, e => e.Contains("Endpoint", StringComparison.Ordinal));
        Assert.Contains(bad, e => e.Contains("Settings:Region", StringComparison.Ordinal));
        Assert.Contains(bad, e => e.Contains("Settings:TranscriptionEndpoint", StringComparison.Ordinal));
        Assert.Contains(bad, e => e.Contains("Settings:TranscriptionApiVersion", StringComparison.Ordinal));
        Assert.Contains(bad, e => e.Contains("Settings:ProfanityFilterMode", StringComparison.Ordinal));
        Assert.Contains(bad, e => e.Contains("Settings:SsmlMaxChars", StringComparison.Ordinal));
        Assert.Contains(bad, e => e.Contains("Settings:SsmlMaxVoices", StringComparison.Ordinal));
        Assert.Contains(bad, e => e.Contains("Settings:EnhancedMode", StringComparison.Ordinal));

        // Defense in depth: SsmlMaxChars <= 0 falls back to 5000 in From(), never to 1
        var services = new ServiceCollection().BuildServiceProvider();
        var ctx = new Providers.ProviderContext("azure-eu", new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Settings = { ["Region"] = "swedencentral", ["SsmlMaxChars"] = "0" },
        }, services);
        Assert.Equal(5000, AzureSpeechSettings.From(ctx).SsmlMaxChars);

        var ok = provider.Validate("azure-eu", new ProviderOptions
        {
            Type = OpenAIProvider.AzureSpeechType,
            Settings =
            {
                ["Region"] = "swedencentral",
                ["ProfanityFilterMode"] = "None",
                ["TranscriptionApiVersion"] = "2025-10-15",
                ["SsmlMaxChars"] = "4000",
                ["SsmlMaxVoices"] = "20",
                ["EnhancedMode"] = "true",
            },
        }).ToList();
        Assert.Empty(ok);
    }

    // ---------------------------------------------------------------- definition, languages, parsing and errors

    [Fact]
    public void AzureSpeech_STT_definition_normalizes_languages_and_sets_task_transcribe_in_enhancedMode()
    {
        Assert.Equal("{}", AzureSpeechSpeechToTextClient.DefinitionJson(null, "ignorowany bez enhanced", null, enhancedMode: false));

        var pl = JsonNode.Parse(AzureSpeechSpeechToTextClient.DefinitionJson("pl", null, "None", enhancedMode: false))!;
        Assert.Equal(["pl-PL"], pl["locales"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("None", (string?)pl["profanityFilterMode"]);
        Assert.Null(pl["enhancedMode"]);

        var multi = JsonNode.Parse(AzureSpeechSpeechToTextClient.DefinitionJson("pl, en_GB, pl-PL", "Nazwa: Ziarno", "Masked", enhancedMode: true))!;
        Assert.Equal(["pl-PL", "en-GB"], multi["locales"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("Masked", (string?)multi["profanityFilterMode"]);
        Assert.True((bool)multi["enhancedMode"]!["enabled"]!);
        Assert.Equal("transcribe", (string?)multi["enhancedMode"]!["task"]);
        Assert.Equal(["Nazwa: Ziarno"], multi["enhancedMode"]!["prompt"]!.AsArray().Select(n => (string)n!));
    }

    [Fact]
    public void AzureSpeech_STT_parsing_of_combinedPhrases_phrases_duration_and_overflow_limits()
    {
        var single = AzureSpeechSpeechToTextClient.Parse(
            """{"durationMilliseconds":8450,"combinedPhrases":[{"channel":0,"text":"  Dzień dobry, testujemy transkrypcję w UE.  "}]}""",
            "fast-transcription");
        Assert.Equal("Dzień dobry, testujemy transkrypcję w UE.", single.Text);
        Assert.Equal(8450, single.Usage!.AdditionalCounts![ZiarnoKeys.AudioDurationMs]);
        Assert.Equal(TimeSpan.Zero, single.StartTime);
        Assert.Equal(TimeSpan.FromMilliseconds(8450), single.EndTime);
        Assert.Equal(8450 / 60_000m * 0.006m, AzureFastStt.Calculate(single.Usage));

        // Two channels joined with a new line
        var stereo = AzureSpeechSpeechToTextClient.Parse(
            """{"durationMilliseconds":4000,"combinedPhrases":[{"channel":0,"text":"Pierwszy kanał."},{"channel":1,"text":"Drugi kanał."}]}""",
            "fast-transcription");
        Assert.Equal("Pierwszy kanał.\nDrugi kanał.", stereo.Text);

        // No combinedPhrases: fallback from phrases
        var fallback = AzureSpeechSpeechToTextClient.Parse(
            """{"durationMilliseconds":2100.4,"phrases":[{"text":"Pierwsze"},{"text":"drugie."}]}""",
            "fast-transcription");
        Assert.Equal("Pierwsze drugie.", fallback.Text);
        Assert.Equal(2100, fallback.Usage!.AdditionalCounts![ZiarnoKeys.AudioDurationMs]);

        // Silence (0 ms and empty text)
        var silence = AzureSpeechSpeechToTextClient.Parse(
            """{"durationMilliseconds":0,"combinedPhrases":[{"channel":0,"text":""}]}""",
            "fast-transcription");
        Assert.Equal("", silence.Text);
        Assert.Equal(0, silence.Usage!.AdditionalCounts![ZiarnoKeys.AudioDurationMs]);

        // An extreme value outside the TimeSpan range does not throw OverflowException: the duration is ignored, the text is kept
        var huge = AzureSpeechSpeechToTextClient.Parse(
            """{"durationMilliseconds":1e30,"combinedPhrases":[{"channel":0,"text":"Tekst"}]}""",
            "fast-transcription");
        Assert.Equal("Tekst", huge.Text);
        Assert.Null(huge.Usage);
        Assert.Null(huge.EndTime);

        var hugeLong = AzureSpeechSpeechToTextClient.Parse(
            """{"durationMilliseconds":9999999999999999,"combinedPhrases":[{"channel":0,"text":"Tekst2"}]}""",
            "fast-transcription");
        Assert.Equal("Tekst2", hugeLong.Text);
        Assert.Null(hugeLong.Usage);
    }

    [Fact]
    public void AzureSpeech_STT_mapping_of_HTTP_and_JSON_errors()
    {
        using var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        r429.Headers.Add("Retry-After", "7");
        var rate = AzureSpeechSpeechToTextClient.Error(429, r429, """{"error":{"code":"TooManyRequests","message":"Limit przekroczony"}}""", "azure-se", "fast");
        Assert.Equal(LlmErrorKind.RateLimited, rate.Kind);
        Assert.Equal("TooManyRequests", rate.ProviderCode);
        Assert.Equal("Limit przekroczony", rate.ProviderMessage);
        Assert.Equal(TimeSpan.FromSeconds(7), rate.RetryAfter);

        using var r400 = new HttpResponseMessage(HttpStatusCode.BadRequest);
        var invalid = AzureSpeechSpeechToTextClient.Error(400, r400, """{"code":"InvalidRequest","message":"Unsupported locale"}""", "azure-se", "fast");
        Assert.Equal(LlmErrorKind.InvalidRequest, invalid.Kind);
        Assert.Equal("InvalidRequest", invalid.ProviderCode);
        Assert.Equal("Unsupported locale", invalid.ProviderMessage);

        using var r413 = new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge);
        var big = AzureSpeechSpeechToTextClient.Error(413, r413, """{"code":"PayloadTooLarge","message":"Audio too big"}""", "azure-se", "fast");
        Assert.Equal(LlmErrorKind.ContextTooLong, big.Kind);
    }

    // ---------------------------------------------------------------- full HTTP pipeline for AzureSpeech STT

    [Fact]
    public async Task AzureSpeech_STT_full_pipeline_WebM_multipart_cost_MIME_validation_and_failover()
    {
        var azure = Server(_ => Reply.Json(200,
            """{"durationMilliseconds":9200,"combinedPhrases":[{"channel":0,"text":"Szukam nowej pracy jako księgowa."}]}"""));
        var brokenAzure = Server(_ => Reply.Json(503, """{"error":{"code":"ServiceUnavailable","message":"Przerwa"}}"""));

        using var host = Host(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["azure-eu"] = new()
            {
                Type = OpenAIProvider.AzureSpeechType,
                Endpoint = azure.Url,
                ApiKey = "klucz-eu",
                Settings = { ["ProfanityFilterMode"] = "None" },
            };
            o.Providers["azure-broken"] = new()
            {
                Type = OpenAIProvider.AzureSpeechType,
                Endpoint = brokenAzure.Url,
                ApiKey = "klucz-broken",
            };
            o.Models["azure-stt"] = new() { Provider = "azure-eu", Model = "fast-transcription", Pricing = AzureFastStt, Residency = "EU" };
            o.Models["azure-stt-broken"] = new() { Provider = "azure-broken", Model = "fast-transcription", Pricing = AzureFastStt, Residency = "EU" };
            o.Speech.SpeechToText["transkrypcja"] = new() { Model = "azure-stt", Language = "pl" };
            o.Speech.SpeechToText["transkrypcja-zapas"] = new() { Model = "azure-stt-broken", Fallback = ["azure-stt"], Language = "pl-PL" };
        });

        var ai = host.GetRequiredService<IZiarno>();
        // EBML header for audio/webm (like MediaRecorder in Chromium / WKWebView)
        byte[] webm = [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01, 0x00, 0x00, 0x00];

        using (var usage = UsageScope.Begin())
        {
            var result = await ai.SpeechToText("transkrypcja").GetTextAsync(
                new MemoryStream(webm),
                new ZiarnoSpeechToTextOptions { MediaType = "audio/webm;codecs=opus" },
                Ct);

            Assert.Equal("Szukam nowej pracy jako księgowa.", result.Text);
            Assert.Equal("azure-stt", result.GetModelAlias());
            var expectedCost = 9200 / 60_000m * 0.006m;
            Assert.Equal(expectedCost, result.GetCost());

            var record = Assert.Single(usage.Records);
            Assert.Equal("speech-to-text", record.Operation);
            Assert.Equal(9200, record.AudioDurationMs);
            Assert.Equal(expectedCost, record.Cost);

            var req = Assert.Single(azure.Requests);
            Assert.Equal("/speechtotext/transcriptions:transcribe?api-version=2025-10-15", req.Path);
            Assert.Equal("klucz-eu", req.Headers["Ocp-Apim-Subscription-Key"]);
            Assert.Contains("name=audio", req.Text.Replace("\"", "", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Contains("filename=audio.webm", req.Text.Replace("\"", "", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Contains("Content-Type: audio/webm", req.Text, StringComparison.Ordinal);
            Assert.Contains("name=definition", req.Text.Replace("\"", "", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Contains("\"locales\":[\"pl-PL\"]", req.Text, StringComparison.Ordinal);
            Assert.Contains("\"profanityFilterMode\":\"None\"", req.Text, StringComparison.Ordinal);
        }

        // An invalid MediaType is rejected locally before sending (InvalidRequest)
        azure.Requests.Clear();
        var mimeErr = await Assert.ThrowsAsync<LlmException>(() =>
            ai.SpeechToText("transkrypcja").GetTextAsync(
                new MemoryStream(webm),
                new ZiarnoSpeechToTextOptions { MediaType = "not a valid mime!!!" },
                Ct));
        Assert.Equal(LlmErrorKind.InvalidRequest, mimeErr.Kind);
        Assert.Empty(azure.Requests);

        // Failover to the second resource after a 503
        using (var usage = UsageScope.Begin())
        {
            var result = await ai.SpeechToText("transkrypcja-zapas").GetTextAsync(new MemoryStream(webm), cancellationToken: Ct);
            Assert.Equal("azure-stt", result.GetModelAlias());
            Assert.Equal("Szukam nowej pracy jako księgowa.", result.Text);
            Assert.Collection(
                usage.Records,
                failed => { Assert.Equal("azure-stt-broken", failed.Model); Assert.False(failed.Success); Assert.Equal(LlmErrorKind.Unavailable, failed.Error); },
                ok => { Assert.Equal("azure-stt", ok.Model); Assert.True(ok.Success); Assert.Equal(9200, ok.AudioDurationMs); });
        }
    }

    // ---------------------------------------------------------------- splitting long MP3 text and Azure TTS

    [Fact]
    public void WriteTrimmedMp3Chunk_removes_ID3_and_Xing_Info_VBRI_frames_and_SplitText_protects_surrogate_pairs()
    {
        byte[] id3v2 = [(byte)'I', (byte)'D', (byte)'3', 3, 0, 0, 0, 0, 0, 4, 1, 2, 3, 4]; // 10 + 4 = 14 B
        // MPEG-2 Layer III frame, 96 kbps (index 10 = 96), 24 kHz (index 1 = 24000), Mono (channelMode 3):
        // length = 72000 * 96 / 24000 = 288 bytes; Xing/Info offset for MPEG-2 Mono = 13.
        byte[] infoFrame = new byte[288];
        infoFrame[0] = 0xFF;
        infoFrame[1] = 0xF3; // sync + MPEG-2 (10) + Layer III (01) + no CRC (1)
        infoFrame[2] = 0xA4; // bitrate index 10 (1010) + sampleRate index 1 (01) + padding 0 + private 0
        infoFrame[3] = 0xC0; // Mono (11)
        "Info"u8.CopyTo(infoFrame.AsSpan(13));

        byte[] audioFrame = [0xFF, 0xF3, 0xA4, 0xC0, 0xAA, 0xBB, 0xCC, 0xDD];
        byte[] id3v1 = new byte[128];
        id3v1[0] = (byte)'T';
        id3v1[1] = (byte)'A';
        id3v1[2] = (byte)'G';
        byte[] full = [.. id3v2, .. infoFrame, .. audioFrame, .. id3v1];

        // First part: keeps ID3v2, removes the Info frame and the ID3v1 footer
        using (var ms = new MemoryStream())
        {
            SpeechHttp.WriteTrimmedMp3Chunk(ms, full, stripLeadingId3v2: false, stripTrailingId3v1: true, stripVbrHeaderFrame: true);
            Assert.Equal([.. id3v2, .. audioFrame], ms.ToArray());
        }

        // Middle part: removes ID3v2, the Info frame and ID3v1
        using (var ms = new MemoryStream())
        {
            SpeechHttp.WriteTrimmedMp3Chunk(ms, full, stripLeadingId3v2: true, stripTrailingId3v1: true, stripVbrHeaderFrame: true);
            Assert.Equal(audioFrame, ms.ToArray());
        }

        // Last part: removes ID3v2 and the Info frame, keeps ID3v1
        using (var ms = new MemoryStream())
        {
            SpeechHttp.WriteTrimmedMp3Chunk(ms, full, stripLeadingId3v2: true, stripTrailingId3v1: false, stripVbrHeaderFrame: true);
            Assert.Equal([.. audioFrame, .. id3v1], ms.ToArray());
        }

        // SplitText does not split a UTF-16 surrogate pair (emoji) when cutting hard at the limit
        var emojiText = "aaaa😀bbbb"; // length 10, indexes 4..5 are a surrogate pair
        var split = OpenAITextToSpeechClient.SplitText(emojiText, 5);
        Assert.Equal(["aaaa", "😀bbb", "b"], split);
    }

    [Fact]
    public async Task Long_MP3_text_is_split_automatically_in_OpenAI_and_AzureSpeech_and_Opus_is_rejected()
    {
        byte[] id3v2 = [(byte)'I', (byte)'D', (byte)'3', 3, 0, 0, 0, 0, 0, 2, 0x01, 0x02];
        byte[] xingFrame = new byte[288];
        xingFrame[0] = 0xFF;
        xingFrame[1] = 0xF3;
        xingFrame[2] = 0xA4;
        xingFrame[3] = 0xC0;
        "Xing"u8.CopyTo(xingFrame.AsSpan(13));
        byte[] mp3Frame = [0xFF, 0xF3, 0xA4, 0xC0, 0x11, 0x22];
        byte[] mp3Chunk = [.. id3v2, .. xingFrame, .. mp3Frame];

        var openai = Server(_ => new Reply(200, "audio/mpeg", mp3Chunk));
        var azure = Server(_ => new Reply(200, "audio/mpeg", mp3Chunk));

        using var host = Host(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["openai"] = new() { Type = OpenAIProvider.OpenAIType, Endpoint = openai.Url + "v1", ApiKey = "k" };
            o.Providers["azure-eu"] = new()
            {
                Type = OpenAIProvider.AzureSpeechType,
                Endpoint = azure.Url,
                ApiKey = "k",
                Settings = { ["SsmlMaxChars"] = "80" },
            };
            o.Models["tts-openai"] = new() { Provider = "openai", Model = "tts-1", Pricing = OpenAiTts1 };
            o.Models["tts-azure"] = new() { Provider = "azure-eu", Model = "neural", Pricing = AzureNeuralTts };
            o.Speech.TextToSpeech["oai"] = new() { Model = "tts-openai", Voice = "coral", Format = "mp3" };
            o.Speech.TextToSpeech["az"] = new() { Model = "tts-azure", Voice = "pl-PL-ZofiaNeural", Language = "pl-PL", Format = "mp3" };
            o.Speech.TextToSpeech["az-opus"] = new() { Model = "tts-azure", Voice = "pl-PL-ZofiaNeural", Language = "pl-PL", Format = "opus" };
        });

        var ai = host.GetRequiredService<IZiarno>();

        // AzureSpeech: 3 parts, MP3 joined without a repeated ID3v2 and without Xing frames (also from part 0)
        var mediumText = "Pierwsze zdanie ma około pięćdziesięciu znaków. Drugie zdanie również ma około pięćdziesięciu znaków. Trzecie zdanie zamyka całość.";
        using (var usage = UsageScope.Begin())
        {
            var resp = await ai.TextToSpeech("az").GetAudioAsync(mediumText, cancellationToken: Ct);
            Assert.Equal(3, azure.Requests.Count);
            var bytes = resp.GetAudio().Data.ToArray();
            Assert.Equal(id3v2.Length + (3 * mp3Frame.Length), bytes.Length);
            Assert.Equal("audio/mpeg", resp.GetAudio().MediaType);
            var expectedChars = azure.Requests.Sum(r => AzureSpeechTextToSpeechClient.CountSsmlCharacters(r.Text));
            Assert.Equal(expectedChars, resp.Usage!.AdditionalCounts![ZiarnoKeys.Characters]);
            Assert.Equal(expectedChars * 15m / 1_000_000m, Assert.Single(usage.Records).Cost);
        }

        // AzureSpeech Opus with long text: fail-closed (Ogg frames are not joined)
        var opusErr = await Assert.ThrowsAsync<LlmException>(() => ai.TextToSpeech("az-opus").GetAudioAsync(mediumText, cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.InvalidRequest, opusErr.Kind);

        // OpenAI tts-1 MP3 above 4000 characters: split automatically, joined without ID3v2 in part 2 and without Xing frames
        var longText = string.Concat(Enumerable.Repeat("To jest zdanie testowe numer jeden. ", 150));
        using (var usage = UsageScope.Begin())
        {
            var resp = await ai.TextToSpeech("oai").GetAudioAsync(longText, cancellationToken: Ct);
            Assert.Equal(2, openai.Requests.Count);
            var bytes = resp.GetAudio().Data.ToArray();
            Assert.Equal(id3v2.Length + (2 * mp3Frame.Length), bytes.Length);
            Assert.Equal("audio/mpeg", resp.GetAudio().MediaType);
            var record = Assert.Single(usage.Records);
            Assert.True(record.Characters >= 5000);
        }
    }

    [Fact]
    public async Task AzureSpeech_STT_corrupted_JSON_and_SpeechHttp_streaming_limit_without_ContentLength()
    {
        var badJson = Server(_ => Reply.Json(200, "<html>502 Bad Gateway</html>"));
        using var host = Host(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["azure-eu"] = new() { Type = OpenAIProvider.AzureSpeechType, Endpoint = badJson.Url, ApiKey = "k" };
            o.Models["azure-stt"] = new() { Provider = "azure-eu", Model = "fast-transcription" };
            o.Speech.SpeechToText["stt"] = new() { Model = "azure-stt", Language = "pl" };
        });

        byte[] wav = SpeechAudio.ToWav(new PcmAudio([1, 0, 2, 0], 16_000));
        var err = await Assert.ThrowsAsync<LlmException>(() =>
            host.GetRequiredService<IZiarno>().SpeechToText("stt").GetTextAsync(new MemoryStream(wav), cancellationToken: Ct));
        Assert.Equal(LlmErrorKind.ServerError, err.Kind);

        // Limit exceeded according to Content-Length
        using var huge = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        huge.Content.Headers.ContentLength = 65L * 1024 * 1024;
        var limitErr = await Assert.ThrowsAsync<LlmException>(() =>
            SpeechHttp.ReadBytesAsync(huge, TimeSpan.FromSeconds(5), "azure-eu", "neural", Ct));
        Assert.Equal(LlmErrorKind.ServerError, limitErr.Kind);

        // Limit exceeded while streaming, without a Content-Length header (through CopyToAsync)
        using var streaming = new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnboundedLengthContent(256) };
        var streamLimitErr = await Assert.ThrowsAsync<LlmException>(() =>
            SpeechHttp.ReadBytesCoreAsync(streaming, TimeSpan.FromSeconds(5), "azure-eu", "neural", maxBytes: 128, Ct));
        Assert.Equal(LlmErrorKind.ServerError, streamLimitErr.Kind);
    }

    // ---------------------------------------------------------------- helpers

    private sealed class UnboundedLengthContent(int totalBytes) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = new byte[64];
            var remaining = totalBytes;
            while (remaining > 0)
            {
                var n = Math.Min(remaining, chunk.Length);
                await stream.WriteAsync(chunk.AsMemory(0, n));
                remaining -= n;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private static ServiceProvider Host(Action<ZiarnoOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddZiarno(configure).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private MiniServer Server(Func<MiniServer.Request, Reply> route)
    {
        var server = new MiniServer(route);
        _servers.Add(server);
        return server;
    }

    private sealed record Reply(int Status, string ContentType, byte[] Body)
    {
        public static Reply Json(int status, string body) => new(status, "application/json", Encoding.UTF8.GetBytes(body));
    }

    private sealed class MiniServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<Request, Reply> _route;

        public MiniServer(Func<Request, Reply> route)
        {
            _route = route;
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        public ConcurrentQueue<Request> Requests { get; } = new();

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
                var header = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {reply.Status} OK\r\nContent-Type: {reply.ContentType}\r\nContent-Length: {reply.Body.Length}\r\nConnection: close\r\n\r\n");
                await socket.SendAsync(header);
                await socket.SendAsync(reply.Body);
            }
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
            {
            }
            finally
            {
                socket.Dispose();
            }
        }

        private static async Task<Request> ReadAsync(Socket socket)
        {
            using var stream = new NetworkStream(socket, ownsSocket: false);
            var buffer = new byte[16_384];
            var raw = new MemoryStream();
            var headerEnd = -1;
            while (headerEnd < 0)
            {
                var n = await stream.ReadAsync(buffer);
                if (n == 0) break;
                raw.Write(buffer, 0, n);
                headerEnd = raw.GetBuffer().AsSpan(0, (int)raw.Length).IndexOf("\r\n\r\n"u8);
            }

            var headerText = Encoding.ASCII.GetString(raw.GetBuffer(), 0, Math.Max(0, headerEnd));
            var lines = headerText.Split("\r\n");
            var path = lines[0].Split(' ')[1];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }

            var contentLength = headers.TryGetValue("Content-Length", out var len) && int.TryParse(len, out var parsed) ? parsed : 0;
            var bodyStart = headerEnd + 4;
            while (raw.Length - bodyStart < contentLength)
            {
                var n = await stream.ReadAsync(buffer);
                if (n == 0) break;
                raw.Write(buffer, 0, n);
            }

            var bodyBytes = raw.GetBuffer().AsSpan(bodyStart, Math.Min(contentLength, (int)raw.Length - bodyStart)).ToArray();
            return new Request(path, headers, Encoding.UTF8.GetString(bodyBytes));
        }

        public sealed record Request(string Path, Dictionary<string, string> Headers, string Text);
    }
}

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Gemini speech synthesis: <c>generateContent</c> with <c>responseModalities: ["AUDIO"]</c> and <c>speechConfig</c> — one voice
/// (<c>voiceConfig</c>) or a dialog between two speakers (<c>multiSpeakerVoiceConfig</c>; Vertex accepts exactly 2 voices — "the number
/// of speaker_voice_configs must equal 2", as of November 2026). Works with Vertex (ADC) or the Gemini API (key). gemini-3.8-flash-tts
/// returns a complete <c>audio/wav</c>, older models return raw PCM <c>audio/L16;codec=pcm;rate=24000</c>; Ziarno accepts both.
/// <para>Dialog in gemini-3.8-flash-tts: each line is a separate part with <c>speechMetadata.speaker</c>. Measured in November 2026: given
/// "Speaker: line" in a single text, even with a "TTS the following conversation…" header, the 3.8 model reads the names
/// aloud and speaks in one voice; with <c>speechMetadata</c> it does not read the names, and diarization with gpt-4o-transcribe-diarize
/// shows the consecutive lines as A/B/A. Older models (2.5, 3.1) need <c>Settings:TtsDialogFormat: lines</c> (a single text of
/// "Speaker: line" rows).</para>
/// </summary>
internal sealed class GeminiTextToSpeechClient(
    GeminiSpeechEndpoint endpoint, IHttpClientFactory httpClientFactory, bool dialogAsLines = false) : ITextToSpeechClient, IDialogTextToSpeechClient
{
    public Task<TextToSpeechResponse> GetAudioAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
    {
        var voice = options?.VoiceId ?? "Kore";
        var speech = new JsonObject { ["voiceConfig"] = Voice(voice) };
        var parts = new JsonArray().AddNode(new JsonObject { ["text"] = Prompt(options as ZiarnoTextToSpeechOptions, text) });
        return SendAsync(parts, speech, options, cancellationToken);
    }

    public Task<TextToSpeechResponse> GetDialogAudioAsync(IReadOnlyList<SpeechTurn> turns, ZiarnoTextToSpeechOptions options, CancellationToken cancellationToken)
    {
        var (parts, speech) = Dialog(turns, options, dialogAsLines);
        return SendAsync(parts, speech, options, cancellationToken);
    }

    /// <summary>
    /// Dialog parts and per-speaker voices (no network, for tests): each line is a part with <c>speechMetadata.speaker</c>, or, in
    /// <paramref name="asLines"/> mode, a single text of "Speaker: line" rows with a header (models 2.5 and 3.1). The style instruction
    /// is not sent for a dialog with <c>speechMetadata</c>, because the model could read a part without a speaker aloud.
    /// </summary>
    internal static (JsonArray Parts, JsonObject Speech) Dialog(IReadOnlyList<SpeechTurn> turns, ZiarnoTextToSpeechOptions options, bool asLines)
    {
        var speakers = turns.Select(t => t.Speaker).Distinct(StringComparer.Ordinal).ToList();
        var voices = options.SpeakerVoices ?? new Dictionary<string, string>();
        var configs = new JsonArray();
        foreach (var speaker in speakers)
        {
            configs.AddNode(new JsonObject
            {
                ["speaker"] = speaker,
                ["voiceConfig"] = Voice(voices.TryGetValue(speaker, out var v) ? v : speaker),
            });
        }

        var parts = new JsonArray();
        if (asLines)
        {
            var lines = string.Join("\n", turns.Select(t => $"{t.Speaker}: {t.Text.Trim()}"));
            parts.AddNode(new JsonObject
            {
                ["text"] = Prompt(options, $"TTS the following conversation between {string.Join(" and ", speakers)}:\n{lines}"),
            });
        }
        else
        {
            foreach (var turn in turns)
            {
                parts.AddNode(new JsonObject
                {
                    ["text"] = turn.Text.Trim(),
                    ["speechMetadata"] = new JsonObject { ["speaker"] = turn.Speaker },
                });
            }
        }

        return (parts, new JsonObject { ["multiSpeakerVoiceConfig"] = new JsonObject { ["speakerVoiceConfigs"] = configs } });
    }

    /// <summary>Style instruction placed before the text (Gemini TTS is controlled with natural language).</summary>
    private static string Prompt(ZiarnoTextToSpeechOptions? options, string text) =>
        options?.Instructions is { Length: > 0 } instructions ? $"{instructions}\n\n{text}" : text;

    private static JsonObject Voice(string name) => new() { ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = name } };

    /// <summary>Request body (no network, for tests).</summary>
    internal static string Body(JsonArray parts, JsonObject speech, string? language)
    {
        if (!string.IsNullOrWhiteSpace(language))
        {
            speech["languageCode"] = language.Trim();
        }

        var contents = new JsonArray();
        contents.AddNode(new JsonObject { ["role"] = "user", ["parts"] = parts });
        return new JsonObject
        {
            ["contents"] = contents,
            ["generationConfig"] = new JsonObject
            {
                ["responseModalities"] = new JsonArray().AddNode(JsonValue.Create("AUDIO")),
                ["speechConfig"] = speech,
            },
        }.ToJsonString();
    }

    private async Task<TextToSpeechResponse> SendAsync(JsonArray parts, JsonObject speech, TextToSpeechOptions? options, CancellationToken cancellationToken)
    {
        var model = options?.ModelId ?? throw new ArgumentException("Ziarno.Google: no speech synthesis model (ModelId).", nameof(options));
        var payload = await endpoint.PostAsync(httpClientFactory, model, Body(parts, speech, options?.Language), cancellationToken).ConfigureAwait(false);
        return ProviderHttp.ParseJson(payload, endpoint.ProviderName, model, root => Parse(root, endpoint.ProviderName, model));
    }

    /// <summary>Synthesis response: <c>inlineData</c> parts joined (same media type), text and audio usage from <c>usageMetadata</c>.</summary>
    internal static TextToSpeechResponse Parse(JsonElement root, string provider, string model)
    {
        var usage = root.TryGetProperty("usageMetadata", out var reported) && reported.ValueKind == JsonValueKind.Object ? Usage(reported) : null;
        try
        {
            var (audio, mediaType) = Audio(root, provider, model);
            return new TextToSpeechResponse([new DataContent(audio, mediaType)])
            {
                ModelId = GeminiParser.Str(root, "modelVersion") ?? model,
                ResponseId = GeminiParser.Str(root, "responseId"),
                Usage = usage,
            };
        }
        catch (Exception ex)
        {
            BilledUsage.Attach(ex, usage);   // a response without audio, cut off or malformed is billed too
            throw;
        }
    }

    private static (byte[] Data, string MediaType) Audio(JsonElement root, string provider, string model)
    {
        GeminiParser.ThrowIfError(root, provider, model);
        LlmException Failure(LlmErrorKind kind, string problem, string? reason = null, Exception? inner = null) =>
            new(kind, $"{provider} ({model}): {problem}.", provider, model, providerCode: reason, innerException: inner);

        if (GeminiParser.Candidate(root) is not { } candidate)
        {
            throw Failure(LlmErrorKind.ServerError, "response without audio");
        }

        // The reason comes before the content: a candidate stopped by a filter often has none, and audio cut off by the output limit, by a
        // filter or on the provider's side (OTHER) is an error, not a shorter recording.
        var finish = GeminiParser.Str(candidate, "finishReason");
        if (finish is { Length: > 0 } and not "STOP")
        {
            throw Failure(
                finish == "MAX_TOKENS" ? LlmErrorKind.OutputTruncated : GeminiParser.IsSafety(finish) ? LlmErrorKind.ContentFiltered : LlmErrorKind.ServerError,
                $"the audio was not generated or was cut off (finishReason {finish})", finish);
        }

        var chunks = new List<(byte[] Data, string MediaType)>();
        if (candidate.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object
            && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("inlineData", out var inline) && GeminiParser.Str(inline, "data") is { } data)
                {
                    try
                    {
                        chunks.Add((Convert.FromBase64String(data), GeminiParser.Str(inline, "mimeType") ?? "audio/L16;rate=24000"));
                    }
                    catch (FormatException ex)
                    {
                        throw Failure(LlmErrorKind.ServerError, "the audio is not valid base64", inner: ex);
                    }
                }
            }
        }

        if (chunks.All(c => c.Data.Length == 0))
        {
            throw Failure(LlmErrorKind.ServerError, $"the model returned no audio (finishReason {finish ?? "none"})", finish);
        }

        // Several parts (each a WAV with its own header): the samples are joined into one raw PCM stream, so that the header of the first
        // part does not cut off the rest of the audio.
        var joined = Joined(chunks, provider, model);   // also checks a single WAV, which may be cut off or hold no samples
        if (joined.Data.Length == 0)
        {
            throw Failure(LlmErrorKind.ServerError, "the model returned audio without samples", finish);
        }

        return chunks.Count == 1 ? chunks[0] : joined;
    }

    private static (byte[] Data, string MediaType) Joined(List<(byte[] Data, string MediaType)> chunks, string provider, string model)
    {
        try
        {
            var pcm = SpeechAudio.Concat([.. chunks.Select(c => SpeechAudio.ToPcm(c.Data, c.MediaType))], TimeSpan.Zero);
            return (pcm.Data, SpeechAudio.PcmMediaType(pcm.SampleRate));
        }
        catch (FormatException ex)
        {
            throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the audio parts cannot be joined ({ex.Message}).", provider, model,
                innerException: ex);
        }
    }

    /// <summary>Usage split into text and audio (<c>promptTokensDetails</c>, <c>candidatesTokensDetails</c>).</summary>
    internal static UsageDetails Usage(JsonElement usage)
    {
        var details = GeminiParser.Usage(usage);
        details.InputTextTokenCount = Modality(usage, "promptTokensDetails", "TEXT");
        details.InputAudioTokenCount = Modality(usage, "promptTokensDetails", "AUDIO");
        details.OutputAudioTokenCount = Modality(usage, "candidatesTokensDetails", "AUDIO");
        return details;
    }

    internal static long? Modality(JsonElement usage, string field, string modality)
    {
        if (!usage.TryGetProperty(field, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        long? total = null;
        foreach (var item in list.EnumerateArray())
        {
            if (GeminiParser.Str(item, "modality") == modality)
            {
                total = (total ?? 0) + (GeminiParser.Long(item, "tokenCount") ?? 0);
            }
        }

        return total;
    }

    public async IAsyncEnumerable<TextToSpeechResponseUpdate> GetStreamingAudioAsync(
        string text, TextToSpeechOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetAudioAsync(text, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToTextToSpeechResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>
/// Transcription with a Gemini model: <c>generateContent</c> with the audio in <c>inlineData</c> and an instruction to transcribe it word
/// for word, sent through the chat client of the same provider (same errors, thinking and usage). Gemini audio costs 25 tokens per second
/// (gemini-3.8-flash: same rate as text).
/// </summary>
internal sealed class GeminiSpeechToTextClient(IChatClient chat, string provider) : ISpeechToTextClient
{
    internal static string Instruction =>
        (ZiarnoTexts.Language == ZiarnoLanguage.Polish
            ? "Przepisz dokładnie, słowo w słowo, co mówi nagranie. Zwróć wyłącznie transkrypcję, bez komentarzy, cudzysłowów i opisów dźwięków. "
            : "Transcribe exactly, word for word, what is said in the recording. Return only the transcript, without comments, quotation marks or descriptions of sounds. ") +
        (ZiarnoTexts.Language == ZiarnoLanguage.Polish ? "Liczby zapisuj tak, jak zostały wypowiedziane." : "Write numbers the way they were spoken.");

    public async Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? throw new ArgumentException("Ziarno.Google: no transcription model (ModelId).", nameof(options));
        var z = options as ZiarnoSpeechToTextOptions;
        using var buffer = new MemoryStream();
        await audioSpeechStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        var bytes = buffer.ToArray();
        var mediaType = string.IsNullOrWhiteSpace(z?.MediaType) ? SpeechAudio.SniffMediaType(bytes) : z.MediaType;
        var response = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, [new TextContent(Prompt(options?.SpeechLanguage, z?.Prompt)), new DataContent(bytes, mediaType)])],
            new ChatOptions { ModelId = model, Reasoning = z?.Reasoning is { } effort ? new ReasoningOptions { Effort = effort } : null },
            cancellationToken).ConfigureAwait(false);

        // A transcription cut off by the output limit or a filter is an error, not a shorter recording, the same as cut-off synthesis.
        if (response.FinishReason == ChatFinishReason.Length || response.FinishReason == ChatFinishReason.ContentFilter)
        {
            var reason = response.RawRepresentation is JsonElement root && GeminiParser.Candidate(root) is { } candidate
                ? GeminiParser.Str(candidate, "finishReason")
                : null;
            throw BilledUsage.Attach(
                new LlmException(
                    response.FinishReason == ChatFinishReason.Length ? LlmErrorKind.OutputTruncated : LlmErrorKind.ContentFiltered,
                    $"{provider} ({model}): the transcription was cut off (finishReason {reason ?? response.FinishReason.ToString()}).",
                    provider,
                    model,
                    providerCode: reason),
                response.Usage);
        }

        return new SpeechToTextResponse(response.Text.Trim())
        {
            ModelId = response.ModelId ?? model,
            ResponseId = response.ResponseId,
            Usage = response.Usage,
        };
    }

    internal static string Prompt(string? language, string? hint)
    {
        var prompt = Instruction;
        if (!string.IsNullOrWhiteSpace(language))
        {
            prompt += (ZiarnoTexts.Language == ZiarnoLanguage.Polish ? $" Język nagrania: {language.Trim()}." : $" Recording language: {language.Trim()}.");
        }

        if (!string.IsNullOrWhiteSpace(hint))
        {
            prompt += (ZiarnoTexts.Language == ZiarnoLanguage.Polish
                ? $" Możliwe nazwy i słownictwo: {hint.Trim()}"
                : $" Possible names and vocabulary: {hint.Trim()}");
        }

        return prompt;
    }

    public async IAsyncEnumerable<SpeechToTextResponseUpdate> GetStreamingTextAsync(
        Stream audioSpeechStream, SpeechToTextOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetTextAsync(audioSpeechStream, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToSpeechToTextResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary><c>generateContent</c> address for synthesis: Vertex (ADC, <c>X-Goog-User-Project</c>) or the Gemini API (key).</summary>
internal sealed class GeminiSpeechEndpoint
{
    private readonly VertexSettings? _vertex;
    private readonly GoogleAccessTokens? _tokens;
    private readonly string? _apiKey;
    private readonly Uri? _apiBase;

    private GeminiSpeechEndpoint(string provider, TimeSpan timeout, VertexSettings? vertex, GoogleAccessTokens? tokens, string? apiKey, Uri? apiBase)
    {
        ProviderName = provider;
        Timeout = timeout;
        _vertex = vertex;
        _tokens = tokens;
        _apiKey = apiKey;
        _apiBase = apiBase;
    }

    public string ProviderName { get; }

    public TimeSpan Timeout { get; }

    public static GeminiSpeechEndpoint Vertex(VertexSettings settings, GoogleAccessTokens tokens) =>
        new(settings.ProviderName, settings.RequestTimeout, settings, tokens, null, null);

    /// <summary>Gemini API (<c>generativelanguage.googleapis.com/v1beta</c>; the provider's <c>Endpoint</c> overrides it, for tests).</summary>
    public static GeminiSpeechEndpoint GeminiApi(ProviderContext context) => new(
        context.Name,
        TimeSpan.FromSeconds(context.Options.TimeoutSeconds ?? 600),
        null,
        null,
        context.Options.ApiKey ?? "",
        new Uri((context.Options.Endpoint is { Length: > 0 } custom ? custom : "https://generativelanguage.googleapis.com/v1beta").TrimEnd('/') + "/"));

    /// <param name="factory">HTTP client factory.</param>
    /// <param name="model">Model name at the provider.</param>
    /// <param name="body">JSON request body.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="method">Model method: <c>generateContent</c> or <c>countTokens</c> (free check of image models).</param>
    public async Task<string> PostAsync(IHttpClientFactory factory, string model, string body, CancellationToken cancellationToken, string method = "generateContent")
    {
        var http = factory.CreateClient(ProviderContext.HttpClientNameFor(ProviderName));
        http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
        using var response = _vertex is not null
            ? await GoogleHttp.SendAsync(http, _vertex, _tokens!, _vertex.ModelUri(model, method), body, model, Timeout, cancellationToken).ConfigureAwait(false)
            : await SendWithKeyAsync(http, model, body, method, cancellationToken).ConfigureAwait(false);
        var payload = await ProviderHttp.ReadStringAsync(response, Timeout, ProviderName, model, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw GoogleErrors.FromHttp((int)response.StatusCode, response.Headers, payload, ProviderName, model);
        }

        return payload;
    }

    private async Task<HttpResponseMessage> SendWithKeyAsync(HttpClient http, string model, string body, string method, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_apiBase!, $"models/{Uri.EscapeDataString(model)}:{method}"))
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-goog-api-key", _apiKey);
        return await ProviderHttp.SendAsync(http, request, Timeout, ProviderName, model, cancellationToken).ConfigureAwait(false);
    }
}

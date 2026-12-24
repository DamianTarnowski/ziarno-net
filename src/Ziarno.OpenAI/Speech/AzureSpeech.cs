using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>Settings of a provider of type <c>AzureSpeech</c>.</summary>
internal sealed record AzureSpeechSettings(
    string ProviderName,
    Uri SynthesisUri,
    Uri TranscriptionUri,
    string ApiKey,
    TimeSpan RequestTimeout,
    int SsmlMaxChars,
    string? ProfanityFilterMode,
    bool EnhancedMode)
{
    public const string DefaultTranscriptionApiVersion = "2025-10-15";

    private static readonly HashSet<string> ValidProfanityModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "None", "Masked", "Removed", "Tags",
    };

    // The limits of one dialog request (SsmlMaxVoices, SsmlMaxChars) are read by OpenAIProvider.TextToSpeechCapabilities; Ziarno does the splitting.
    public static AzureSpeechSettings From(ProviderContext context)
    {
        var ssmlMaxChars = context.Setting("SsmlMaxChars", 5000);
        if (ssmlMaxChars <= 0)
        {
            ssmlMaxChars = 5000;
        }

        return new(
            context.Name,
            UriFor(context.Options),
            TranscriptionUriFor(context.Options),
            context.Options.ApiKey ?? "",
            TimeSpan.FromSeconds(context.Options.TimeoutSeconds ?? 300),
            ssmlMaxChars,
            NormalizeProfanityMode(context.Options),
            context.Setting("EnhancedMode", false));
    }

    /// <summary>
    /// Synthesis address: <c>Endpoint</c> (e.g. <c>https://swedencentral.tts.speech.microsoft.com</c>, a custom Foundry domain
    /// <c>https://&lt;resource&gt;.cognitiveservices.azure.com</c> → <c>/tts/cognitiveservices/v1</c>, a regional host
    /// <c>*.api.cognitive.microsoft.com</c> / <c>*.stt.speech.microsoft.com</c> → <c>*.tts.speech.microsoft.com</c>) or
    /// <c>Settings:Region</c>.
    /// </summary>
    public static Uri UriFor(ProviderOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Endpoint))
        {
            var endpoint = options.Endpoint.Trim();
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
            {
                throw new ArgumentException($"AzureSpeech: Endpoint '{options.Endpoint}' is not an HTTP/HTTPS address.", nameof(options));
            }

            if (ExtractRegionalCognitiveOrSttRegion(parsed.Host) is { } regionFromHost)
            {
                return new Uri($"https://{regionFromHost}.tts.speech.microsoft.com/cognitiveservices/v1");
            }

            var path = parsed.AbsolutePath.TrimEnd('/');
            var targetPath = path.EndsWith("/cognitiveservices/v1", StringComparison.OrdinalIgnoreCase)
                ? path
                : IsCustomAzureDomain(parsed.Host)
                    ? StripPathSuffix(path, "/speechtotext/transcriptions:transcribe") + "/tts/cognitiveservices/v1"
                    : StripPathSuffix(path, "/speechtotext/transcriptions:transcribe") + "/cognitiveservices/v1";

            return new UriBuilder(parsed)
            {
                Path = targetPath,
                Fragment = "",
            }.Uri;
        }

        var region = RequireValidRegion(options);
        return new Uri($"https://{region}.tts.speech.microsoft.com/cognitiveservices/v1");
    }

    /// <summary>
    /// Address of the Fast Transcription REST API (<c>/speechtotext/transcriptions:transcribe?api-version=…</c>).
    /// <c>Settings:TranscriptionEndpoint</c> takes precedence, then <c>Endpoint</c> (a regional host
    /// <c>*.tts.speech.microsoft.com</c> or <c>*.stt.speech.microsoft.com</c> is redirected to
    /// <c>https://&lt;region&gt;.api.cognitive.microsoft.com</c>; a custom Foundry/Cognitive Services domain and a local test address are kept,
    /// with the path appended after <c>/tts/cognitiveservices/v1</c> or <c>/cognitiveservices/v1</c> is removed), and without an address
    /// <c>Settings:Region</c>.
    /// </summary>
    public static Uri TranscriptionUriFor(ProviderOptions options)
    {
        var apiVersion = options.Settings.TryGetValue("TranscriptionApiVersion", out var v) && !string.IsNullOrWhiteSpace(v)
            ? v.Trim()
            : DefaultTranscriptionApiVersion;
        if (!IsValidApiVersion(apiVersion))
        {
            throw new ArgumentException($"AzureSpeech: Settings:TranscriptionApiVersion '{apiVersion}' contains characters that are not allowed.", nameof(options));
        }

        if (options.Settings.TryGetValue("TranscriptionEndpoint", out var explicitEndpoint) && !string.IsNullOrWhiteSpace(explicitEndpoint))
        {
            return AppendTranscriptionPath(explicitEndpoint.Trim(), apiVersion);
        }

        if (!string.IsNullOrWhiteSpace(options.Endpoint))
        {
            var endpoint = options.Endpoint.Trim();
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
            {
                throw new ArgumentException($"AzureSpeech: Endpoint '{options.Endpoint}' is not an HTTP/HTTPS address.", nameof(options));
            }

            if (ExtractSpeechRegion(parsed.Host) is { } regionFromHost)
            {
                return new Uri($"https://{regionFromHost}.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version={apiVersion}");
            }

            return AppendTranscriptionPath(endpoint, apiVersion);
        }

        var region = RequireValidRegion(options);
        return new Uri($"https://{region}.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version={apiVersion}");
    }

    private static string RequireValidRegion(ProviderOptions options)
    {
        var region = options.Settings.TryGetValue("Region", out var r) ? r.Trim() : "";
        if (!IsValidRegion(region))
        {
            throw new ArgumentException($"AzureSpeech: Settings:Region '{region}' is not a valid Azure region name.", nameof(options));
        }

        return region;
    }

    internal static bool IsValidRegion(string region)
    {
        if (string.IsNullOrWhiteSpace(region) || region.Length > 63)
        {
            return false;
        }

        foreach (var c in region)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-')
            {
                return false;
            }
        }

        return region[0] != '-' && region[^1] != '-';
    }

    internal static bool IsValidApiVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 40)
        {
            return false;
        }

        foreach (var c in version)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsValidProfanityMode(string mode) => ValidProfanityModes.Contains(mode.Trim());

    private static string? NormalizeProfanityMode(ProviderOptions options) =>
        options.Settings.TryGetValue("ProfanityFilterMode", out var mode) && !string.IsNullOrWhiteSpace(mode)
            ? mode.Trim() switch
            {
                var m when m.Equals("None", StringComparison.OrdinalIgnoreCase) => "None",
                var m when m.Equals("Masked", StringComparison.OrdinalIgnoreCase) => "Masked",
                var m when m.Equals("Removed", StringComparison.OrdinalIgnoreCase) => "Removed",
                var m when m.Equals("Tags", StringComparison.OrdinalIgnoreCase) => "Tags",
                _ => null,
            }
            : null;

    private static bool IsCustomAzureDomain(string host) =>
        host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".services.ai.azure.com", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractSpeechRegion(string host)
    {
        const string ttsSuffix = ".tts.speech.microsoft.com";
        const string sttSuffix = ".stt.speech.microsoft.com";
        string? candidate = host.EndsWith(ttsSuffix, StringComparison.OrdinalIgnoreCase)
            ? host[..^ttsSuffix.Length]
            : host.EndsWith(sttSuffix, StringComparison.OrdinalIgnoreCase)
                ? host[..^sttSuffix.Length]
                : null;
        return candidate is not null && IsValidRegion(candidate) ? candidate : null;
    }

    private static string? ExtractRegionalCognitiveOrSttRegion(string host)
    {
        const string cogSuffix = ".api.cognitive.microsoft.com";
        const string sttSuffix = ".stt.speech.microsoft.com";
        string? candidate = host.EndsWith(cogSuffix, StringComparison.OrdinalIgnoreCase)
            ? host[..^cogSuffix.Length]
            : host.EndsWith(sttSuffix, StringComparison.OrdinalIgnoreCase)
                ? host[..^sttSuffix.Length]
                : null;
        return candidate is not null && IsValidRegion(candidate) ? candidate : null;
    }

    private static string StripPathSuffix(string path, string suffix) =>
        path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? path[..^suffix.Length] : path;

    private static Uri AppendTranscriptionPath(string endpoint, string apiVersion)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException($"AzureSpeech: transcription address '{endpoint}' is not an HTTP/HTTPS address.", nameof(endpoint));
        }

        var path = parsed.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/speechtotext/transcriptions:transcribe", StringComparison.OrdinalIgnoreCase))
        {
            path = StripPathSuffix(path, "/tts/cognitiveservices/v1");
            path = StripPathSuffix(path, "/cognitiveservices/v1");
            path += "/speechtotext/transcriptions:transcribe";
        }

        var existingQuery = parsed.Query.TrimStart('?');
        var hasApiVersion = false;
        if (existingQuery.Length > 0)
        {
            foreach (var part in existingQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                var key = eq >= 0 ? part[..eq] : part;
                if (key.Equals("api-version", StringComparison.OrdinalIgnoreCase))
                {
                    hasApiVersion = true;
                    break;
                }
            }
        }

        var query = hasApiVersion
            ? existingQuery
            : existingQuery.Length == 0
                ? "api-version=" + apiVersion
                : existingQuery + "&api-version=" + apiVersion;

        return new UriBuilder(parsed)
        {
            Path = path,
            Query = query,
            Fragment = "",
        }.Uri;
    }
}

/// <summary>
/// Azure AI Speech: synthesis with neural and HD voices (e.g. <c>en-US-Emma:DragonHDLatestNeural</c>) through REST
/// <c>/cognitiveservices/v1</c> with SSML. A dialog is one SSML document with a <c>voice</c> element per turn; content in a language other
/// than that of the voice goes in <c>lang xml:lang</c> (en-US HD voices speaking Polish: 0–1.6% WER with it, 4.8% without). Long plain
/// text above <c>SsmlMaxChars</c> is split at sentences and joined (PCM, WAV, MP3). The output is <c>raw-24khz-16bit-mono-pcm</c>
/// (Ziarno turns it into WAV), or mp3 and opus directly. Billed by text characters (without markup). Requires the key of an
/// AIServices resource with Speech support in its region.
/// </summary>
internal sealed partial class AzureSpeechTextToSpeechClient(AzureSpeechSettings settings, IHttpClientFactory httpClientFactory)
    : ITextToSpeechClient, IDialogTextToSpeechClient
{
    public async Task<TextToSpeechResponse> GetAudioAsync(string text, TextToSpeechOptions? options = null, CancellationToken cancellationToken = default)
    {
        var z = options as ZiarnoTextToSpeechOptions;
        if (z?.Ssml == true)
        {
            return await SendAsync(text, CountSsmlCharacters(text), options, cancellationToken).ConfigureAwait(false);
        }

        var voice = options?.VoiceId ?? throw MissingVoice(options?.ModelId, "text");
        var parts = OpenAITextToSpeechClient.SplitText(text, settings.SsmlMaxChars);
        if (parts.Count <= 1)
        {
            var part = parts.Count == 1 ? parts[0] : text.Trim();
            var ssml = Ssml([new SsmlTurn(voice, part, options?.Language)], options?.Language, options?.Speed);
            return await SendAsync(ssml, part.Length, options, cancellationToken).ConfigureAwait(false);
        }

        var (_, mediaType) = OutputFormat(options?.AudioFormat);
        var model = options?.ModelId ?? "azure-speech";
        if (mediaType == "audio/ogg")
        {
            throw new LlmException(LlmErrorKind.InvalidRequest,
                $"{settings.ProviderName} ({model}): text above {settings.SsmlMaxChars} characters is supported only in WAV, PCM or MP3.",
                settings.ProviderName, model);
        }

        using var audio = new MemoryStream();
        long totalChars = 0;
        try
        {
            for (var i = 0; i < parts.Count; i++)
            {
                var ssml = Ssml([new SsmlTurn(voice, parts[i], options?.Language)], options?.Language, options?.Speed);
                var chunkResponse = await SendAsync(ssml, parts[i].Length, options, cancellationToken).ConfigureAwait(false);
                totalChars += parts[i].Length;
                var bytes = chunkResponse.GetAudio().Data.Span;
                if (mediaType == "audio/mpeg")
                {
                    SpeechHttp.WriteTrimmedMp3Chunk(audio, bytes, stripLeadingId3v2: i > 0, stripTrailingId3v1: i < parts.Count - 1, stripVbrHeaderFrame: true);
                }
                else
                {
                    audio.Write(bytes);
                }

                if (audio.Length > SpeechHttp.MaxAudioBytes)
                {
                    throw new LlmException(LlmErrorKind.ServerError,
                        $"{settings.ProviderName} ({model}): the joined recording exceeds the limit of {SpeechHttp.MaxAudioBytes} bytes.",
                        settings.ProviderName, model);
                }
            }

            if (audio.Length == 0)
            {
                throw new LlmException(LlmErrorKind.ServerError, $"{settings.ProviderName} ({model}): Azure Speech returned an empty recording after the parts were joined.",
                    settings.ProviderName, model);
            }
        }
        catch (Exception ex)
        {
            SpeechHttp.AttachFinishedParts(ex, totalChars == 0 ? null : CharacterUsage(totalChars));
            throw;
        }

        return new TextToSpeechResponse([new DataContent(audio.ToArray(), mediaType)])
        {
            ModelId = model,
            Usage = CharacterUsage(totalChars),
        };
    }

    public Task<TextToSpeechResponse> GetDialogAudioAsync(IReadOnlyList<SpeechTurn> turns, ZiarnoTextToSpeechOptions options, CancellationToken cancellationToken)
    {
        var voices = options.SpeakerVoices ?? throw MissingVoice(options.ModelId, "dialog");
        var items = turns.Select(t => new SsmlTurn(
            voices.TryGetValue(t.Speaker, out var voice) ? voice : throw MissingVoice(options.ModelId, t.Speaker),
            t.Text,
            t.Language ?? options.Language)).ToList();
        return SendAsync(Ssml(items, options.Language, options.Speed), turns.Sum(t => t.Text.Trim().Length), options, cancellationToken);
    }

    private LlmException MissingVoice(string? model, string what) =>
        new(LlmErrorKind.InvalidRequest, $"{settings.ProviderName} ({model}): no Azure voice for '{what}'; set VoiceId or the voice cast of the task.",
            settings.ProviderName, model);

    private async Task<TextToSpeechResponse> SendAsync(string ssml, long characters, TextToSpeechOptions? options, CancellationToken cancellationToken)
    {
        var model = options?.ModelId ?? "azure-speech";
        var (outputFormat, mediaType) = OutputFormat(options?.AudioFormat);
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.SynthesisUri)
        {
            Content = new StringContent(ssml, new UTF8Encoding(false), "application/ssml+xml"),
        };
        request.Headers.Add("Ocp-Apim-Subscription-Key", settings.ApiKey);
        request.Headers.Add("X-Microsoft-OutputFormat", outputFormat);
        request.Headers.UserAgent.ParseAdd("ziarno");
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
                .ConfigureAwait(false);
            throw Error((int)response.StatusCode, response, body, settings.ProviderName, model);
        }

        var audio = await SpeechHttp.ReadBytesAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
        if (audio.Length == 0)
        {
            throw new LlmException(LlmErrorKind.ServerError, $"{settings.ProviderName} ({model}): Azure Speech returned an empty recording.", settings.ProviderName, model);
        }

        return new TextToSpeechResponse([new DataContent(audio, mediaType)])
        {
            ModelId = model,
            Usage = CharacterUsage(characters),
        };
    }

    private static UsageDetails CharacterUsage(long characters) => new() { AdditionalCounts = new() { [ZiarnoKeys.Characters] = characters } };

    /// <summary>Azure Speech HTTP error (the body may be empty; the description is usually in the headers or in a short text).</summary>
    internal static LlmException Error(int status, HttpResponseMessage response, string body, string provider, string model)
    {
        var kind = ProviderHttp.KindForStatus(status);
        var detail = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : ProviderHttp.Shorten(body);
        var hint = status == (int)HttpStatusCode.BadRequest ? " Check the voice name and the SSML (voices: GET …/cognitiveservices/voices/list)." : "";
        return new LlmException(kind, $"{provider} ({model}) {status}: {detail}{hint}", provider, model, status, retryAfter: ProviderHttp.RetryAfter(response.Headers));
    }

    /// <summary>Azure output format for a Ziarno format, and the media type of the returned audio.</summary>
    internal static (string Header, string MediaType) OutputFormat(string? format) => format?.Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "mp3" or "audio/mpeg" or "audio/mp3" => ("audio-24khz-96kbitrate-mono-mp3", "audio/mpeg"),
        "opus" or "audio/ogg" or "audio/opus" => ("ogg-24khz-16bit-mono-opus", "audio/ogg"),
        _ => ("raw-24khz-16bit-mono-pcm", SpeechAudio.PcmMediaType(SpeechAudio.DefaultSampleRate)),
    };

    /// <summary>SSML turn: Azure voice, text and content language.</summary>
    internal sealed record SsmlTurn(string Voice, string Text, string? Language);

    /// <summary>
    /// SSML document: a turn is a <c>voice</c> element; content in a language other than that of the voice goes in <c>lang xml:lang</c>;
    /// speed is <c>prosody rate</c> (a percentage relative to normal).
    /// </summary>
    internal static string Ssml(IReadOnlyList<SsmlTurn> turns, string? language, double? speed)
    {
        var lang = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
        var ssml = new StringBuilder()
            .Append("<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xmlns:mstts=\"https://www.w3.org/2001/mstts\" xml:lang=\"")
            .Append(SecurityElement.Escape(lang ?? "en-US"))
            .Append("\">");
        var rate = speed is { } s && Math.Abs(s - 1) > 0.001
            ? ((s - 1) * 100).ToString("+0;-0", CultureInfo.InvariantCulture) + "%"
            : null;
        foreach (var turn in turns)
        {
            // XML has no form for most control characters (a PDF or a terminal log can bring one), and one of them makes the whole document invalid.
            var text = SecurityElement.Escape(string.Concat(turn.Text.Select(c => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c) ? c : ' ')).Trim());
            var turnLang = string.IsNullOrWhiteSpace(turn.Language) ? lang : turn.Language.Trim();
            ssml.Append("<voice name=\"").Append(SecurityElement.Escape(turn.Voice)).Append("\">");
            if (rate is not null)
            {
                ssml.Append("<prosody rate=\"").Append(rate).Append("\">");
            }

            if (turnLang is not null && !turn.Voice.StartsWith(turnLang + "-", StringComparison.OrdinalIgnoreCase))
            {
                ssml.Append("<lang xml:lang=\"").Append(SecurityElement.Escape(turnLang)).Append("\">").Append(text).Append("</lang>");
            }
            else
            {
                ssml.Append(text);
            }

            if (rate is not null)
            {
                ssml.Append("</prosody>");
            }

            ssml.Append("</voice>");
        }

        return ssml.Append("</speak>").ToString();
    }

    /// <summary>Text characters in application SSML (without markup, an entity counts as one character), which is how Azure bills.</summary>
    internal static long CountSsmlCharacters(string ssml) => WebUtility.HtmlDecode(Tags().Replace(ssml, "")).Trim().Length;

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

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
/// Azure AI Speech fast transcription (Fast Transcription REST API <c>/speechtotext/transcriptions:transcribe</c>,
/// <c>api-version=2025-10-15</c>). Accepts recordings from browsers and phones (<c>audio/webm</c>, <c>audio/mp4</c>,
/// <c>audio/ogg</c>, <c>audio/mpeg</c>, <c>audio/wav</c>, <c>audio/flac</c>) in a multipart request (<c>audio</c> + JSON
/// <c>definition</c>) and accounts for the recording length from the <c>durationMilliseconds</c> field
/// (<see cref="ZiarnoKeys.AudioDurationMs"/>). Processing takes place in the region of the resource (e.g. <c>swedencentral</c> in the EU).
/// </summary>
internal sealed class AzureSpeechSpeechToTextClient(AzureSpeechSettings settings, IHttpClientFactory httpClientFactory)
    : ISpeechToTextClient
{
    private static readonly Dictionary<string, string> DefaultLocales = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pl"] = "pl-PL",
        ["en"] = "en-US",
        ["de"] = "de-DE",
        ["fr"] = "fr-FR",
        ["es"] = "es-ES",
        ["it"] = "it-IT",
        ["uk"] = "uk-UA",
        ["cs"] = "cs-CZ",
        ["sk"] = "sk-SK",
        ["nl"] = "nl-NL",
        ["pt"] = "pt-PT",
        ["sv"] = "sv-SE",
        ["nb"] = "nb-NO",
        ["no"] = "nb-NO",
        ["da"] = "da-DK",
        ["fi"] = "fi-FI",
        ["ro"] = "ro-RO",
        ["hu"] = "hu-HU",
        ["ja"] = "ja-JP",
        ["ko"] = "ko-KR",
        ["zh"] = "zh-CN",
    };

    private const int MaxUploadBytes = 250 * 1024 * 1024;
    private const long MaxDurationMs = 922_337_203_685L; // fits safely in TimeSpan.FromMilliseconds

    public async Task<SpeechToTextResponse> GetTextAsync(Stream audioSpeechStream, SpeechToTextOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audioSpeechStream);
        var model = options?.ModelId ?? "azure-speech";
        var z = options as ZiarnoSpeechToTextOptions;

        byte[] audioBytes;
        int audioLength;
        using (var buffer = new MemoryStream())
        {
            var chunk = new byte[16_384];
            while (true)
            {
                var read = await audioSpeechStream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (buffer.Length + read > MaxUploadBytes)
                {
                    throw new LlmException(LlmErrorKind.ContextTooLong,
                        $"{settings.ProviderName} ({model}): the recording exceeds the Azure Fast Transcription limit of {MaxUploadBytes} bytes.",
                        settings.ProviderName, model);
                }

                buffer.Write(chunk, 0, read);
            }

            if (buffer.Length == 0)
            {
                throw new ArgumentException("Ziarno.OpenAI: empty recording for Azure Speech transcription.", nameof(audioSpeechStream));
            }

            if (buffer.TryGetBuffer(out var segment) && segment.Offset == 0 && segment.Array is not null)
            {
                audioBytes = segment.Array;
                audioLength = segment.Count;
            }
            else
            {
                audioBytes = buffer.ToArray();
                audioLength = audioBytes.Length;
            }
        }

        string cleanMediaType;
        MediaTypeHeaderValue parsedMediaType;
        if (!string.IsNullOrWhiteSpace(z?.MediaType))
        {
            cleanMediaType = z.MediaType.Split(';')[0].Trim();
            if (!MediaTypeHeaderValue.TryParse(cleanMediaType, out parsedMediaType!))
            {
                throw new LlmException(LlmErrorKind.InvalidRequest,
                    $"{settings.ProviderName} ({model}): invalid MIME type of the recording '{z.MediaType}'.",
                    settings.ProviderName, model);
            }
        }
        else
        {
            cleanMediaType = SpeechAudio.SniffMediaType(audioBytes.AsSpan(0, audioLength));
            parsedMediaType = new MediaTypeHeaderValue(cleanMediaType);
        }

        var definitionJson = DefinitionJson(options?.SpeechLanguage, z?.Prompt, settings.ProfanityFilterMode, settings.EnhancedMode);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(audioBytes, 0, audioLength);
        file.Headers.ContentType = parsedMediaType;
        form.Add(file, "audio", "audio." + SpeechAudio.Extension(cleanMediaType));
        form.Add(new StringContent(definitionJson, new UTF8Encoding(false), "application/json"), "definition");

        using var request = new HttpRequestMessage(HttpMethod.Post, settings.TranscriptionUri) { Content = form };
        request.Headers.Add("Ocp-Apim-Subscription-Key", settings.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd("ziarno");

        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string errorBody;
            try
            {
                errorBody = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (LlmException)
            {
                errorBody = "";
            }

            throw Error((int)response.StatusCode, response, errorBody, settings.ProviderName, model);
        }

        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        return ProviderHttp.ParseJson(payload, settings.ProviderName, model, root => Parse(root, model));
    }

    /// <summary>
    /// JSON of the Fast Transcription <c>definition</c> field (no network access, so it can be tested). Short ISO-639-1 codes (e.g.
    /// <c>pl</c>, <c>en</c>) are converted to BCP-47 tags (<c>pl-PL</c>, <c>en-US</c>); full tags (e.g. <c>en-GB</c>) pass unchanged.
    /// The hint (<paramref name="prompt"/>) goes to <c>enhancedMode.prompt</c> only when <c>Settings:EnhancedMode=true</c> (standard
    /// Fast Transcription does not use a free-form prompt, and <c>phraseList</c> has known regional limitations).
    /// </summary>
    internal static string DefinitionJson(string? speechLanguage, string? prompt, string? profanityFilterMode, bool enhancedMode)
    {
        var definition = new JsonObject();
        var locales = ParseLocales(speechLanguage);
        if (locales.Count > 0)
        {
            var array = new JsonArray();
            foreach (var locale in locales)
            {
                array.AddNode(JsonValue.Create(locale));
            }

            definition["locales"] = array;
        }

        if (!string.IsNullOrWhiteSpace(profanityFilterMode))
        {
            definition["profanityFilterMode"] = profanityFilterMode;
        }

        if (enhancedMode)
        {
            var enhanced = new JsonObject
            {
                ["enabled"] = true,
                ["task"] = "transcribe",
            };
            if (!string.IsNullOrWhiteSpace(prompt))
            {
                enhanced["prompt"] = new JsonArray().AddNode(JsonValue.Create(prompt.Trim()));
            }

            definition["enhancedMode"] = enhanced;
        }

        return definition.ToJsonString();
    }

    /// <summary>Normalizes a language or a list of languages (e.g. <c>pl</c>, <c>pl-PL,en-US</c>) to unique BCP-47 codes.</summary>
    internal static IReadOnlyList<string> ParseLocales(string? speechLanguage)
    {
        if (string.IsNullOrWhiteSpace(speechLanguage))
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in speechLanguage.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = NormalizeLocale(raw);
            if (normalized is not null && seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    internal static string? NormalizeLocale(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().Replace('_', '-');
        return DefaultLocales.TryGetValue(trimmed, out var mapped) ? mapped : trimmed;
    }

    /// <summary>Fast Transcription JSON response → text and recording length in <see cref="ZiarnoKeys.AudioDurationMs"/>.</summary>
    internal static SpeechToTextResponse Parse(string payload, string model) =>
        ProviderHttp.ParseJson(payload, "azure-speech", model, root => Parse(root, model));

    private static SpeechToTextResponse Parse(JsonElement root, string model)
    {
        var text = ExtractText(root);
        var response = new SpeechToTextResponse(text) { ModelId = model };
        if (root.TryGetProperty("durationMilliseconds", out var durationElement) && durationElement.ValueKind == JsonValueKind.Number)
        {
            long? ms = null;
            if (durationElement.TryGetInt64(out var l) && l >= 0 && l <= MaxDurationMs)
            {
                ms = l;
            }
            else if (durationElement.TryGetDouble(out var d) && double.IsFinite(d) && d >= 0 && d <= MaxDurationMs)
            {
                ms = (long)Math.Round(d);
            }

            if (ms is { } validMs)
            {
                response.Usage = new UsageDetails { AdditionalCounts = new() { [ZiarnoKeys.AudioDurationMs] = validMs } };
                response.StartTime = TimeSpan.Zero;
                response.EndTime = TimeSpan.FromMilliseconds(validMs);
            }
        }

        return response;
    }

    private static string ExtractText(JsonElement root)
    {
        if (root.TryGetProperty("combinedPhrases", out var combined) && combined.ValueKind == JsonValueKind.Array)
        {
            var lines = new List<(long? Channel, string Text)>();
            foreach (var item in combined.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var piece = ResponsesParser.String(item, "text")?.Trim();
                if (!string.IsNullOrEmpty(piece))
                {
                    lines.Add((ResponsesParser.Long(item, "channel"), piece));
                }
            }

            if (lines.Count > 0)
            {
                var distinctChannels = lines.Select(l => l.Channel).Where(c => c is not null).Distinct().Count();
                return string.Join(distinctChannels > 1 ? "\n" : " ", lines.Select(l => l.Text));
            }
        }

        if (root.TryGetProperty("phrases", out var phrases) && phrases.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var item in phrases.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var piece = ResponsesParser.String(item, "text")?.Trim();
                if (!string.IsNullOrEmpty(piece))
                {
                    parts.Add(piece);
                }
            }

            if (parts.Count > 0)
            {
                return string.Join(" ", parts);
            }
        }

        return "";
    }

    /// <summary>Azure Fast Transcription HTTP error (JSON <c>{ "code", "message" }</c> or <c>{ "error": { "code", "message" } }</c>).</summary>
    internal static LlmException Error(int status, HttpResponseMessage response, string body, string provider, string model)
    {
        string? code = null;
        string? message = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var obj = doc.RootElement.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object
                        ? nested
                        : doc.RootElement;
                    code = ResponsesParser.String(obj, "code");
                    message = ResponsesParser.String(obj, "message");
                }
            }
            catch (JsonException)
            {
            }
        }

        var kind = code?.ToLowerInvariant() switch
        {
            "toomanyrequests" or "ratelimitexceeded" => LlmErrorKind.RateLimited,
            "quotaexceeded" or "insufficientquota" => LlmErrorKind.QuotaExhausted,
            "payloadtoolarge" or "audiotoolong" => LlmErrorKind.ContextTooLong,
            "invalidrequest" or "invalidargument" or "unsupportedmediaformat" => LlmErrorKind.InvalidRequest,
            _ => ProviderHttp.KindForStatus(status),
        };
        var detail = !string.IsNullOrWhiteSpace(message)
            ? ProviderHttp.Shorten(message)
            : !string.IsNullOrWhiteSpace(body)
                ? ProviderHttp.Shorten(body)
                : response.ReasonPhrase ?? "";
        var codeSuffix = string.IsNullOrWhiteSpace(code) ? "" : $" {code}";
        return new LlmException(kind, $"{provider} ({model}) {status}{codeSuffix}: {detail}", provider, model, status, code,
            ProviderHttp.RetryAfter(response.Headers))
        {
            ProviderMessage = message,
        };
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

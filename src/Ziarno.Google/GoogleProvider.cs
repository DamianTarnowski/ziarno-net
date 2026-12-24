using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Provider of type <c>Vertex</c> — Gemini in Google Vertex AI over raw HTTP, with a token from an ADC file or an explicit application source.
/// <para>Settings (<c>Providers:x:Settings</c>):</para>
/// <list type="bullet">
/// <item><c>ProjectId</c> — GCP project (default: <c>quota_project_id</c> from the ADC file),</item>
/// <item><c>Location</c> — <c>global</c> (default), the <c>eu</c> or <c>us</c> multi-region (<c>aiplatform.{eu|us}.rep.googleapis.com</c>;
/// among others <c>gemini-4-carbon</c>, <c>gemini-3.5-flash-lite</c> and <c>gemini-3.8-live</c> work there with EU data residency) or
/// a single region, e.g. <c>europe-central2</c>,</item>
/// <item><c>CredentialsPath</c> — ADC file (environment variables are expanded, e.g. <c>%APPDATA%</c>; default:
/// <c>GOOGLE_APPLICATION_CREDENTIALS</c> or the user's gcloud file),</item>
/// <item><c>TokenSource</c> — <c>File</c> (default, the ADC file) or <c>Application</c>:
/// the application's <see cref="IGoogleAccessTokenSource"/> singleton, without reading ADC; requires an explicit <c>ProjectId</c>.</item>
/// <item><c>HeadersTimeoutSeconds</c> (120), <c>StreamIdleTimeoutSeconds</c> (300),</item>
/// <item>realtime voice: <c>LiveLocation</c> — Gemini Live location (default: <c>Location</c>; Live does not work in
/// <c>global</c>: <c>eu</c> and <c>us</c> → <c>aiplatform.{eu|us}.rep.googleapis.com</c>, region → <c>{region}-aiplatform.googleapis.com</c>),
/// <c>LiveEndpoint</c> (full ws/wss address instead of the computed one), <c>LiveThinking</c> (false — gemini-3.8-live rejects
/// <c>thinkingConfig</c>: Vertex "project is not allowlisted", Gemini API "Thinking level is not supported"; true for models that
/// accept it, e.g. gemini-3.1-flash-live-preview), <c>LiveCompressionTriggerTokens</c> (24000; 0 — no sliding window),
/// <c>LiveCompressionTargetTokens</c> (12000).</item>
/// </list>
/// <para>Images: Gemini Image models through <c>generateContent</c> (generation and editing).</para>
/// <para>Type <c>GeminiApi</c> — Gemini API (AI Studio) with a key (<c>ApiKey</c>, header <c>x-goog-api-key</c>; <c>Endpoint</c> changes
/// the base address <c>https://generativelanguage.googleapis.com/v1beta</c>): chat (<c>generateContent</c>, SSE streaming, tools with
/// thought signatures, structured output, thinking, Google Search, context cache), embeddings (<c>embedContent</c> /
/// <c>batchEmbedContents</c>), token counting, speech synthesis, images, realtime voice (Live) and ephemeral browser tokens
/// (<c>ai.RealtimeBrowser</c>; <c>AuthTokensEndpoint</c> changes the <c>v1beta/auth_tokens</c> address). The settings
/// <c>HeadersTimeoutSeconds</c>, <c>StreamIdleTimeoutSeconds</c>, <c>CacheInstructionsAboveChars</c>, <c>CacheTtlSeconds</c> and <c>Live…</c>
/// work as in Vertex. Daily limits (<c>…PerDay…</c> in <c>QuotaFailure</c>) give <see cref="LlmErrorKind.QuotaExhausted"/> with
/// <see cref="LlmException.QuotaResetAt"/>: no retries, and the circuit breaker stays open until the limit resets.</para>
/// </summary>
public sealed class GoogleProvider : IZiarnoProvider
{
    private readonly IGoogleAccessTokenSource? _applicationSource;
    private readonly GoogleAccessTokens _tokens;

    /// <summary>Provider that authenticates with an ADC file or a Gemini API key.</summary>
    public GoogleProvider(IHttpClientFactory httpClientFactory) : this(httpClientFactory, null) { }

    /// <summary>
    /// Provider with an optional application token source. DI selects this constructor when a source is registered;
    /// only a Vertex provider with <c>Settings:TokenSource=Application</c> uses it.
    /// </summary>
    public GoogleProvider(IHttpClientFactory httpClientFactory, IGoogleAccessTokenSource? accessTokenSource)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _applicationSource = accessTokenSource;
        _tokens = new GoogleAccessTokens(httpClientFactory, time: null, accessTokenSource);
    }

    public const string VertexType = "Vertex";

    /// <summary>Gemini API (AI Studio) with a key — chat, embeddings, speech, images and realtime voice.</summary>
    public const string GeminiApiType = "GeminiApi";

    /// <summary>Live address in the Gemini API (v1beta).</summary>
    public const string GeminiApiLiveEndpoint =
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    public IReadOnlyCollection<string> Types { get; } = [VertexType, GeminiApiType];

    private static bool IsGeminiApi(ProviderOptions options) => string.Equals(options.Type, GeminiApiType, StringComparison.OrdinalIgnoreCase);

    internal static bool UsesApplicationTokens(ProviderOptions options) =>
        options.Settings.TryGetValue("TokenSource", out var source) && string.Equals(source, "Application", StringComparison.OrdinalIgnoreCase);

    internal const string TokenSourceError = "Settings:TokenSource must be File or Application.";
    internal const string ApplicationProjectError = "Settings:TokenSource=Application requires an explicit Settings:ProjectId (ASCII, no whitespace).";

    internal static bool HasKnownTokenSource(ProviderOptions options) =>
        !options.Settings.TryGetValue("TokenSource", out var source) || string.IsNullOrEmpty(source)
        || string.Equals(source, "File", StringComparison.OrdinalIgnoreCase) || UsesApplicationTokens(options);

    internal static bool IsUsableApplicationProject(string? project)
    {
        if (string.IsNullOrEmpty(project)) return false;
        foreach (var character in project) if (character is <= ' ' or >= '\u007f') return false;
        return true;
    }

    // In file mode, missing credentials are reported here; application mode requires a source in DI but does not query it during validation.
    // The explicit project in application mode is checked by Validate; it is not taken from the unused ADC file.
    public IEnumerable<string> ValidateCredentials(string name, ProviderOptions options)
    {
        if (IsGeminiApi(options))
        {
            if (string.IsNullOrWhiteSpace(options.ApiKey))
            {
                yield return $"no ApiKey (Gemini API key) — set it in user-secrets or in the environment variable Ziarno__Providers__{name}__ApiKey.";
            }

            yield break;
        }

        // An unknown mode is a structural error reported by Validate, not a reason to fall back to the ADC file.
        if (!HasKnownTokenSource(options)) yield break;

        if (UsesApplicationTokens(options))
        {
            if (_applicationSource is null)
            {
                yield return "Settings:TokenSource=Application requires an IGoogleAccessTokenSource singleton in DI.";
            }

            yield break;
        }

        var path = CredentialsPath(options);
        if (!File.Exists(path))
        {
            yield return $"Google credentials file not found ({path}) — set Settings:CredentialsPath or GOOGLE_APPLICATION_CREDENTIALS.";
        }
    }

    public IEnumerable<string> Validate(string name, ProviderOptions options)
    {
        if (options.Settings.TryGetValue("LiveEndpoint", out var live) && live.Length > 0
            && !(Uri.TryCreate(live, UriKind.Absolute, out var uri) && uri.Scheme is "ws" or "wss"))
        {
            yield return $"Settings:LiveEndpoint \"{live}\" is not a ws:// or wss:// address.";
        }

        if (IsGeminiApi(options))
        {
            if (!string.IsNullOrWhiteSpace(options.Endpoint)
                && !(Uri.TryCreate(options.Endpoint.Trim(), UriKind.Absolute, out var address) && address.Scheme is "http" or "https"))
            {
                yield return $"Endpoint '{options.Endpoint}' is not an HTTP/HTTPS address (it starts with https://).";
            }

            yield break;
        }

        if (!HasKnownTokenSource(options))
        {
            yield return TokenSourceError;
            yield break;
        }

        if (UsesApplicationTokens(options))
        {
            if (!options.Settings.TryGetValue("ProjectId", out var projectId) || !IsUsableApplicationProject(projectId))
            {
                yield return ApplicationProjectError;
            }

            yield break;
        }

        var path = CredentialsPath(options);
        if (!File.Exists(path))
        {
            yield break;
        }

        var project = options.Settings.TryGetValue("ProjectId", out var id) && id.Length > 0 ? id : GoogleAccessTokens.QuotaProject(path);
        if (string.IsNullOrWhiteSpace(project))
        {
            yield return "Settings:ProjectId is missing and the ADC file has no quota_project_id.";
        }
    }

    private static string CredentialsPath(ProviderOptions options) =>
        options.Settings.TryGetValue("CredentialsPath", out var configured) && configured.Length > 0
            ? Environment.ExpandEnvironmentVariables(configured)
            : GoogleAccessTokens.DefaultCredentialsPath();

    /// <summary>HTTP settings: Vertex (ADC) or the Gemini API (key).</summary>
    private static VertexSettings Settings(ProviderContext context) =>
        IsGeminiApi(context.Options) ? VertexSettings.GeminiApi(context) : VertexSettings.From(context);

    public IChatClient CreateChatClient(ProviderContext context) => CreateChatClient(context, preserveUsagePresence: true);

    private IChatClient CreateChatClient(ProviderContext context, bool preserveUsagePresence) => new GeminiChatClient(
        Settings(context),
        _tokens,
        context.Services.GetRequiredService<IHttpClientFactory>(),
        context.Services.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Ziarno.Google"), preserveUsagePresence);

    /// <summary>
    /// Token counting: <c>countTokens</c>, free of charge; Vertex allows 3000 requests per minute, the Gemini API takes the content of the whole
    /// call in <c>generateContentRequest</c> (it also counts tool schemas, so the count equals usage).
    /// </summary>
    public bool SupportsTokenCounting(ProviderOptions options) => true;

    public ITokenCountProvider CreateTokenCountProvider(ProviderContext context) =>
        new GeminiTokenCountProvider(Settings(context), _tokens, context.Services.GetRequiredService<IHttpClientFactory>(), CreateChatClient(context));

    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ProviderContext context, EmbeddingRoute route) =>
        new VertexEmbeddingGenerator(Settings(context), route, _tokens, context.Services.GetRequiredService<IHttpClientFactory>());

    /// <summary>
    /// Gemini TTS speech synthesis: Vertex and the Gemini API, native dialog of exactly two speakers (<c>multiSpeakerVoiceConfig</c>),
    /// 24 kHz PCM/WAV output. A long dialog is split into chunks of <c>Settings:TtsMaxChars</c> characters (default 4000); lines are sent as
    /// parts with <c>speechMetadata</c> (gemini-3.8-flash-tts), or with <c>Settings:TtsDialogFormat: lines</c> as a single text of
    /// "Speaker: line" rows (2.5, 3.1).
    /// </summary>
    public SpeechCapabilities? TextToSpeechCapabilities(ProviderOptions options) =>
        new(["wav", "pcm"], MinDialogSpeakers: 2, MaxDialogSpeakers: 2,
            MaxCharactersPerRequest: options.Settings.TryGetValue("TtsMaxChars", out var max)
                && int.TryParse(max, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var chars) && chars > 0
                ? chars : 4000);

    public ITextToSpeechClient CreateTextToSpeechClient(ProviderContext context) => new GeminiTextToSpeechClient(
        IsGeminiApi(context.Options) ? GeminiSpeechEndpoint.GeminiApi(context) : GeminiSpeechEndpoint.Vertex(VertexSettings.From(context), _tokens),
        context.Services.GetRequiredService<IHttpClientFactory>(),
        string.Equals(context.Setting("TtsDialogFormat"), "lines", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Images with Gemini Image models: Vertex and the Gemini API, one image per request, editing with source images in the content (no
    /// mask), png/jpeg, resolution (<c>imageSize</c>), no quality setting and no transparent background. A size in pixels cannot be
    /// requested: Gemini receives the aspect ratio and the resolution and picks the pixels itself (e.g. 1264×848 for a 3:2 poster).
    /// </summary>
    public ImageCapabilities? ImageCapabilities(ProviderOptions options) =>
        new(["png", "jpeg"], MaxImagesPerRequest: 1, Edit: true, MaxInputImages: 14, Resolution: true, ExactSize: false);

    public IImageGenerator CreateImageGenerator(ProviderContext context) => new GeminiImageGenerator(
        IsGeminiApi(context.Options) ? GeminiSpeechEndpoint.GeminiApi(context) : GeminiSpeechEndpoint.Vertex(VertexSettings.From(context), _tokens),
        context.Services.GetRequiredService<IHttpClientFactory>());

    /// <summary>
    /// Video: Gemini Omni 1.2 Flash (Interactions API: 3–15 s, 360p–4K, first frame, audio) and Veo 3.1
    /// (<c>predictLongRunning</c>: 4–8 s, 720p–4K, up to 4 clips, <c>negativePrompt</c>, <c>seed</c>). Any other model (e.g. a chat model)
    /// gives null, that is a validation error of the video task at startup instead of guessed capabilities.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
    public VideoCapabilities? VideoCapabilities(ProviderOptions options, string? modelId = null) =>
        modelId is not null && modelId.StartsWith("veo-", StringComparison.OrdinalIgnoreCase)
            ? new(["720p", "1080p", "4K"], ["16:9", "9:16"], MinDurationSeconds: 4, MaxDurationSeconds: 8, MaxVideosPerRequest: 4, StartImage: true, Audio: true, NegativePrompt: true)
            {
                Durations = modelId.StartsWith("veo-2", StringComparison.OrdinalIgnoreCase) ? null : [4, 6, 8],
            }
            : modelId is not null && modelId.Contains("omni", StringComparison.OrdinalIgnoreCase)
                ? new(["360p", "480p", "720p", "1080p", "4K"], ["16:9", "9:16", "4:3", "3:4", "1:1"], MinDurationSeconds: 3, MaxDurationSeconds: 15, MaxVideosPerRequest: 1, StartImage: true, Audio: true, NegativePrompt: false, BilledByTokens: true)
                : null;

    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
    public IVideoProvider CreateVideoProvider(ProviderContext context) =>
        GoogleVideoProvider.Create(context, _tokens, context.Services.GetRequiredService<IHttpClientFactory>());

    /// <summary>Transcription with a Gemini model through <c>generateContent</c> with the audio — Vertex and the Gemini API.</summary>
    public bool SupportsSpeechToText(ProviderOptions options) => true;

    public ISpeechToTextClient CreateSpeechToTextClient(ProviderContext context) =>
        new GeminiSpeechToTextClient(CreateChatClient(context, preserveUsagePresence: false), context.Name);

    /// <summary>Gemini Live: Vertex (ADC) and the Gemini API (key).</summary>
    public bool SupportsRealtime(ProviderOptions options) => true;

    /// <summary>Gemini Live transcribes input and output itself; transcription tokens are part of the model usage (text output).</summary>
    public bool HasBuiltInRealtimeTranscription(ProviderOptions options) => true;

    public IEnumerable<string> ValidateRealtime(string name, ProviderOptions options)
    {
        if (options.Settings.TryGetValue("LiveEndpoint", out var live) && live.Length > 0)
        {
            yield break;
        }

        if (IsGeminiApi(options))
        {
            if (HasOwnHost(options))
            {
                yield return "Endpoint has its own address, so voice needs its WebSocket address in Settings:LiveEndpoint (ws:// or wss://).";
            }

            yield break;
        }

        if (string.Equals(LiveLocation(options), "global", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Gemini Live does not work in the global location — set Settings:LiveLocation (e.g. \"eu\" for gemini-3.8-live, " +
                "\"us-central1\" or \"europe-west4\" for gemini-live-2.5-flash-native-audio).";
        }
    }

    public IRealtimeClient CreateRealtimeClient(ProviderContext context)
    {
        var logger = context.Services.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Ziarno.Google.Realtime")
            ?? (Microsoft.Extensions.Logging.ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var settings = new GeminiLiveSettings(
            context.Setting("LiveThinking", false),
            Math.Max(context.Setting("LiveCompressionTriggerTokens", 24_000), 0),
            context.Setting("LiveCompressionTargetTokens", 12_000), context.Setting("LiveResumption", true));
        var custom = context.Setting("LiveEndpoint") is { Length: > 0 } configured ? new Uri(configured) : null;
        _ = PrivateNetworkHttp.TryParseProviderPolicy(context.Options, out var privatePolicy, out _);
        if (IsGeminiApi(context.Options))
        {
            var key = context.Options.ApiKey ?? "";
            return new GeminiLiveClient(
                new GeminiLiveEndpoint(
                    context.Name,
                    custom ?? OwnLiveAddress(context),
                    model => model.StartsWith("models/", StringComparison.Ordinal) ? model : "models/" + model,
                    (socket, _) =>
                    {
                        socket.SetRequestHeader("x-goog-api-key", key);
                        return Task.CompletedTask;
                    },
                    settings,
                    privatePolicy) { KeepsFirstSetup = true },
                logger);
        }

        var vertex = VertexSettings.From(context);
        var location = LiveLocation(context.Options);
        if (custom is null && string.Equals(location, "global", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Ziarno.Google: Gemini Live does not work in the global location — set Providers:{context.Name}:Settings:LiveLocation (e.g. eu).");
        }

        return new GeminiLiveClient(
            new GeminiLiveEndpoint(
                context.Name,
                custom ?? LiveUri(location),
                model => model.StartsWith("projects/", StringComparison.Ordinal)
                    ? model
                    : $"projects/{vertex.ProjectId}/locations/{location}/publishers/google/models/{model}",
                async (socket, cancellationToken) =>
                {
                    var token = await _tokens.GetTokenAsync(vertex, cancellationToken).ConfigureAwait(false);
                    socket.SetRequestHeader("Authorization", "Bearer " + token);
                    socket.SetRequestHeader("x-goog-user-project", vertex.ProjectId);
                },
                settings),
            logger);
    }

    /// <summary>The configured address is not Google's: the key belongs to that host only.</summary>
    private static bool HasOwnHost(ProviderOptions options) =>
        !string.IsNullOrWhiteSpace(options.Endpoint)
        && !(Uri.TryCreate(options.Endpoint.Trim(), UriKind.Absolute, out var address)
            && string.Equals(address.Host, "generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase));

    private static Uri OwnLiveAddress(ProviderContext context) => HasOwnHost(context.Options)
        ? throw new InvalidOperationException(
            $"Ziarno.Google: provider \"{context.Name}\" has its own Endpoint, so voice needs Settings:LiveEndpoint (ws:// or wss://).")
        : new Uri(GeminiApiLiveEndpoint);

    /// <summary>Only the Gemini API issues ephemeral browser tokens; Vertex has none.</summary>
    public bool SupportsRealtimeBrowser(ProviderOptions options) => IsGeminiApi(options);

    public IRealtimeBrowserProvider CreateRealtimeBrowserProvider(ProviderContext context)
    {
        if (!IsGeminiApi(context.Options))
        {
            throw new NotSupportedException(
                $"Ziarno.Google: provider \"{context.Name}\" of type Vertex does not issue ephemeral browser tokens — use type GeminiApi or a server session.");
        }

        var settings = new GeminiLiveSettings(
            context.Setting("LiveThinking", false),
            Math.Max(context.Setting("LiveCompressionTriggerTokens", 24_000), 0),
            context.Setting("LiveCompressionTargetTokens", 12_000), context.Setting("LiveResumption", true));
        var live = context.Setting("LiveEndpoint") is { Length: > 0 } configured ? new Uri(configured) : OwnLiveAddress(context);
        var tokenAddress = context.Setting("AuthTokensEndpoint") is { Length: > 0 } tokens ? tokens
            : HasOwnHost(context.Options)
                ? throw new InvalidOperationException(
                    $"Ziarno.Google: provider \"{context.Name}\" has its own Endpoint, so browser tokens need Settings:AuthTokensEndpoint; the key does not go to Google's address.")
                : GeminiLiveBrowser.AuthTokensEndpoint;
        return new GeminiLiveBrowser(
            context.Name,
            context.Options.ApiKey ?? "",
            new Uri(tokenAddress),
            GeminiLiveBrowser.ConstrainedUri(live),
            settings,
            context.Services.GetRequiredService<IHttpClientFactory>(),
            context.Services.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Ziarno.Google.Realtime")
                ?? (Microsoft.Extensions.Logging.ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    /// <summary>Live location: <c>LiveLocation</c>, or <c>Location</c> when it is not set (default global, which is a validation error).</summary>
    internal static string LiveLocation(ProviderOptions options) =>
        (options.Settings.TryGetValue("LiveLocation", out var live) && !string.IsNullOrWhiteSpace(live) ? live
        : options.Settings.TryGetValue("Location", out var location) && !string.IsNullOrWhiteSpace(location) ? location
        : "global").Trim().ToLowerInvariant();

    /// <summary>
    /// Vertex AI host for a location: <c>global</c> → <c>aiplatform.googleapis.com</c>, multi-regions <c>eu</c> and <c>us</c> →
    /// <c>aiplatform.{eu|us}.rep.googleapis.com</c> (<c>gemini-4-carbon</c> chat, <c>countTokens</c> and Gemini Live voice),
    /// a single region → <c>{region}-aiplatform.googleapis.com</c>.
    /// </summary>
    internal static string VertexHost(string location)
    {
        var lower = location.Trim().ToLowerInvariant();
        return lower switch
        {
            "" or "global" => "aiplatform.googleapis.com",
            "eu" or "us" => $"aiplatform.{lower}.rep.googleapis.com",
            _ => $"{lower}-aiplatform.googleapis.com",
        };
    }

    /// <summary>
    /// Vertex Live address: the <c>eu</c>/<c>us</c> multi-regions have separate hosts (<c>aiplatform.eu.rep.googleapis.com</c>, verified
    /// with gemini-3.8-live in November 2026), regions use <c>{region}-aiplatform.googleapis.com</c>.
    /// </summary>
    internal static Uri LiveUri(string location) =>
        new($"wss://{VertexHost(location)}/ws/google.cloud.aiplatform.v1.LlmBidiService/BidiGenerateContent");

    public ModelCapabilityProfile? GetChatModelCapabilities(ProviderOptions options, string modelId, DateTimeOffset? asOf = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var isGeminiApi = IsGeminiApi(options);
        var isVertex = string.Equals(options.Type, VertexType, StringComparison.OrdinalIgnoreCase);
        if ((!isGeminiApi && !isVertex) || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmed = modelId.Trim();
        var shortId = GeminiRequest.ShortModelId(trimmed).ToString().ToLowerInvariant();
        if (IsNonChatModel(shortId))
        {
            return null;
        }

        var isGemini2 = GeminiRequest.IsGemini2(trimmed);
        var isGemini4 = GeminiRequest.IsGemini4(trimmed);
        var supportsMinimal = isGemini2 || GeminiRequest.SupportsMinimalThinking(trimmed);
        var supportsExtraHigh = isGemini2 || GeminiRequest.SupportsExtraHighThinking(trimmed);

        return new ModelCapabilityProfile
        {
            ProviderType = isGeminiApi ? GeminiApiType : VertexType,
            ModelId = trimmed,
            SupportsReasoning = true,
            SupportsMaxEffort = false,
            SupportsExtraHighEffort = supportsExtraHigh,
            SupportsMinimalThinking = supportsMinimal,
            MinReasoning = supportsMinimal ? null : ReasoningEffort.Low,
            SupportsRefusalFallback = false,
            SupportsFastSpeed = false,
            RequiresFastSpeedBeta = false,
            SupportsPreservedThinking = false,
            RejectsForcedToolChoice = false,
            SupportsDynamicWebSearch = false,
            SupportsStrictTools = false,
            SupportsCustomSampling = !isGemini4,
            SupportsPromptCaching = true,
            SupportsTokenCounting = SupportsTokenCounting(options),
            SupportsBatch = false,
        };

        static bool IsNonChatModel(string id) =>
            id.StartsWith("veo-", StringComparison.Ordinal)
            || id.StartsWith("gemini-embedding-", StringComparison.Ordinal)
            || id.Contains("-tts", StringComparison.Ordinal)
            || id.Contains("-live", StringComparison.Ordinal)
            || id.Contains("-image", StringComparison.Ordinal)
            || id.Contains("-transcribe", StringComparison.Ordinal);
    }
}


/// <summary>
/// Settings of Gemini calls over HTTP — Vertex (ADC, project, location) or the Gemini API with a key
/// (<see cref="ApiBase"/> not null; address <c>{ApiBase}models/{model}:{method}</c>, header <c>x-goog-api-key</c>).
/// The name comes from Vertex because the chat client, embeddings, token counter, cache and speech synthesis all carry this same record.
/// </summary>
internal sealed record VertexSettings(
    string ProviderName,
    string ProjectId,
    string Location,
    string CredentialsPath,
    TimeSpan RequestTimeout,
    TimeSpan HeadersTimeout,
    TimeSpan StreamIdleTimeout,
    int? CacheInstructionsAboveChars = null,
    int CacheTtlSeconds = 600,
    string? ApiKey = null,
    Uri? ApiBase = null,
    bool UseApplicationTokens = false)
{
    /// <summary>Default Gemini API address (v1beta, which has <c>parametersJsonSchema</c>, <c>responseJsonSchema</c> and <c>thinkingConfig</c>).</summary>
    public const string GeminiApiDefaultBase = "https://generativelanguage.googleapis.com/v1beta";

    public static VertexSettings From(ProviderContext context)
    {
        if (!GoogleProvider.HasKnownTokenSource(context.Options))
        {
            throw new LlmException(LlmErrorKind.InvalidRequest, "Google: " + GoogleProvider.TokenSourceError, provider: context.Name);
        }

        var applicationTokens = GoogleProvider.UsesApplicationTokens(context.Options);
        if (applicationTokens && !GoogleProvider.IsUsableApplicationProject(context.Setting("ProjectId")))
        {
            throw new LlmException(LlmErrorKind.InvalidRequest, "Google: " + GoogleProvider.ApplicationProjectError, provider: context.Name);
        }

        var path = applicationTokens ? "" : context.Setting("CredentialsPath") is { Length: > 0 } configured
            ? Environment.ExpandEnvironmentVariables(configured)
            : GoogleAccessTokens.DefaultCredentialsPath();
        var project = context.Setting("ProjectId") is { Length: > 0 } id ? id : applicationTokens ? "" : GoogleAccessTokens.QuotaProject(path) ?? "";
        var location = context.Setting("Location");
        var normalizedLocation = !string.IsNullOrWhiteSpace(location) ? location.Trim().ToLowerInvariant() : "global";
        return new VertexSettings(
            context.Name,
            project,
            normalizedLocation,
            path,
            TimeSpan.FromSeconds(context.Options.TimeoutSeconds ?? 600),
            TimeSpan.FromSeconds(context.Setting("HeadersTimeoutSeconds", 120)),
            TimeSpan.FromSeconds(context.Setting("StreamIdleTimeoutSeconds", 300)),
            context.Setting("CacheInstructionsAboveChars", 0) is > 0 and var chars ? chars : null,
            context.Setting("CacheTtlSeconds", 600),
            UseApplicationTokens: applicationTokens);
    }

    /// <summary>Gemini API with a key: the provider's <c>Endpoint</c> changes the base address (tests, proxy); the rest is as in Vertex.</summary>
    public static VertexSettings GeminiApi(ProviderContext context) => new(
        context.Name,
        "",
        "global",
        "",
        TimeSpan.FromSeconds(context.Options.TimeoutSeconds ?? 600),
        TimeSpan.FromSeconds(context.Setting("HeadersTimeoutSeconds", 120)),
        TimeSpan.FromSeconds(context.Setting("StreamIdleTimeoutSeconds", 300)),
        context.Setting("CacheInstructionsAboveChars", 0) is > 0 and var chars ? chars : null,
        context.Setting("CacheTtlSeconds", 600),
        context.Options.ApiKey ?? "",
        new Uri((context.Options.Endpoint?.Trim() is { Length: > 0 } custom ? custom : GeminiApiDefaultBase).TrimEnd('/') + "/"));

    /// <summary>Whether this is the Gemini API (key) and not Vertex (ADC).</summary>
    public bool IsGeminiApi => ApiBase is not null;

    /// <summary>System name for metadata and traces (OpenTelemetry <c>gen_ai.system</c> convention).</summary>
    public string SystemName => IsGeminiApi ? "gcp.gemini" : "gcp.vertex_ai";

    public string Host => ApiBase?.Authority ?? GoogleProvider.VertexHost(Location);

    private string NormalizedLocation => string.IsNullOrWhiteSpace(Location) ? "global" : Location.Trim().ToLowerInvariant();

    public Uri ModelUri(string model, string method) => ApiBase is { } api
        ? new Uri(api, $"models/{Uri.EscapeDataString(model)}:{method}")
        : new Uri($"https://{Host}/v1/projects/{Uri.EscapeDataString(ProjectId)}/locations/{Uri.EscapeDataString(NormalizedLocation)}" +
            $"/publishers/google/models/{Uri.EscapeDataString(model)}:{method}");

    /// <summary>Full model name in request bodies (context cache, embedding batches).</summary>
    public string ModelResource(string model) => IsGeminiApi
        ? "models/" + model
        : $"projects/{ProjectId}/locations/{NormalizedLocation}/publishers/google/models/{model}";

    /// <summary>Address for creating an explicit context cache (<c>cachedContents</c>).</summary>
    public Uri CachedContentsUri => ApiBase is { } api
        ? new Uri(api, "cachedContents")
        : new Uri($"https://{Host}/v1/projects/{Uri.EscapeDataString(ProjectId)}/locations/{Uri.EscapeDataString(NormalizedLocation)}/cachedContents");

    public async Task<HttpRequestMessage> CreateRequestAsync(
        GoogleAccessTokens tokens, Uri uri, string jsonBody, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json"),
        };
        if (IsGeminiApi)
        {
            request.Headers.Add("x-goog-api-key", ApiKey);
            return request;
        }

        try
        {
            var token = await tokens.GetTokenAsync(this, cancellationToken).ConfigureAwait(false);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("X-Goog-User-Project", ProjectId);
            return request;
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }
}

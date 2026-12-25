using System.Net.Http.Headers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// Provider for the types <c>AzureOpenAI</c> (Azure AI Foundry, v1 endpoint, key or application token) and <c>OpenAI</c>
/// (api.openai.com, Bearer). Chat uses only the Responses API because gpt-6.1 models accept tools only there.
/// <para>Settings (<c>Providers:x:Settings</c>):</para>
/// <list type="bullet">
/// <item><c>Store</c> (false): whether the provider stores responses; when false, reasoning comes back as encrypted items,</item>
/// <item><c>LiteLlmResponsesRevision</c>: revision of the approved stateless <c>/responses</c> route through LiteLLM,</item>
/// <item><c>FixedEmbeddingDimensions</c> (false): the dimensions of an embedding route describe the expected response and are not sent in the request,</item>
/// <item><c>StrictTools</c> (true), <c>StrictSchemas</c> (true): strict mode for tool schemas and structured output,</item>
/// <item><c>HeadersTimeoutSeconds</c> (120), <c>StreamIdleTimeoutSeconds</c> (300): streaming timeouts,</item>
/// <item><c>HangupTimeoutSeconds</c> (15): timeout for hanging up a browser call (<c>realtime/calls/{id}/hangup</c>).</item>
/// </list>
/// <para>Realtime voice (<c>ai.Realtime</c>): Realtime GA over WebSocket with the same base address and key. Direct browser
/// connection (<c>ai.RealtimeBrowser</c>): <c>client_secrets</c> tokens, SDP exchange through <c>/realtime/calls</c>, side channel.</para>
/// <para>Speech: synthesis through <c>/audio/speech</c> and transcription through <c>/audio/transcriptions</c> for both types. The
/// <c>AzureSpeech</c> type is Azure AI Speech (synthesis with neural and HD voices through SSML, and the Fast Transcription REST API):
/// a regional <c>Endpoint</c> (e.g. <c>https://swedencentral.tts.speech.microsoft.com</c>, or that of a Foundry resource,
/// <c>https://&lt;resource&gt;.cognitiveservices.azure.com</c>) or <c>Settings:Region</c>, the key of a resource with Speech in <c>ApiKey</c>,
/// <c>Settings:SsmlMaxVoices</c> (40), <c>Settings:SsmlMaxChars</c> (5000), optionally <c>Settings:TranscriptionEndpoint</c>,
/// <c>Settings:TranscriptionApiVersion</c> (<c>2025-10-15</c>), <c>Settings:ProfanityFilterMode</c> (<c>None</c>/<c>Masked</c>/<c>Removed</c>/<c>Tags</c>)
/// and <c>Settings:EnhancedMode</c> (<c>false</c>).</para>
/// <para>Images: <c>/images/generations</c> and <c>/images/edits</c> for OpenAI and Azure OpenAI (the deployment name, e.g.
/// <c>gpt-image-1.5-eu</c>, goes in <c>Model</c>).</para>
/// </summary>
public sealed class OpenAIProvider : IZiarnoProvider
{
    public const string AzureType = "AzureOpenAI";
    public const string OpenAIType = "OpenAI";

    /// <summary>Azure AI Speech: synthesis with neural and HD voices through SSML, and Fast Transcription; no chat.</summary>
    public const string AzureSpeechType = "AzureSpeech";

    private readonly IAzureOpenAIAccessTokenSource? _applicationTokens;

    public OpenAIProvider() : this(null)
    {
    }

    public OpenAIProvider(IAzureOpenAIAccessTokenSource? applicationTokens) => _applicationTokens = applicationTokens;

    public IReadOnlyCollection<string> Types { get; } = [AzureType, OpenAIType, AzureSpeechType];

    internal static bool UsesApplicationTokens(ProviderOptions options) =>
        options.Settings.TryGetValue("TokenSource", out var source) && string.Equals(source, "Application", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSecureApplicationEndpoint(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var endpoint) && endpoint.Scheme == Uri.UriSchemeHttps
        && endpoint.UserInfo.Length == 0 && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0;

    private static bool IsAzureSpeech(ProviderOptions options) => string.Equals(options.Type, AzureSpeechType, StringComparison.OrdinalIgnoreCase);

    public IEnumerable<string> Validate(string name, ProviderOptions options)
    {
        if (options.Settings.TryGetValue("FixedEmbeddingDimensions", out var fixedDimensions) && !bool.TryParse(fixedDimensions, out _))
        {
            yield return "Settings:FixedEmbeddingDimensions must be a Boolean value.";
        }

        if (options.Settings.TryGetValue("TokenSource", out var source)
            && !string.Equals(source, "ApiKey", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(source, "Application", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Settings:TokenSource supports ApiKey or Application.";
        }

        if (!IsAzureSpeech(options) && !UsesApplicationTokens(options) && !string.IsNullOrWhiteSpace(options.Endpoint)
            && !(Uri.TryCreate(options.Endpoint.Trim(), UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https"))
        {
            yield return $"Endpoint '{options.Endpoint}' is not an HTTP/HTTPS address (it starts with https://).";
        }

        if (UsesApplicationTokens(options))
        {
            if (!string.Equals(options.Type, AzureType, StringComparison.OrdinalIgnoreCase))
            {
                yield return "Settings:TokenSource=Application is available for AzureOpenAI only.";
            }
            else if (!IsSecureApplicationEndpoint(options.Endpoint))
            {
                yield return "Settings:TokenSource=Application requires an HTTPS Endpoint without user info, query or fragment.";
            }
        }

        if (IsAzureSpeech(options))
        {
            var hasRegion = options.Settings.TryGetValue("Region", out var region) && !string.IsNullOrWhiteSpace(region);
            if (string.IsNullOrWhiteSpace(options.Endpoint) && !hasRegion)
            {
                yield return "missing Endpoint (e.g. https://swedencentral.tts.speech.microsoft.com) or Settings:Region.";
            }
            else if (!string.IsNullOrWhiteSpace(options.Endpoint)
                && (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpointUri) || endpointUri.Scheme is not ("http" or "https")))
            {
                yield return $"Endpoint '{options.Endpoint}' is not an HTTP/HTTPS address.";
            }

            if (hasRegion && !AzureSpeechSettings.IsValidRegion(region!.Trim()))
            {
                yield return $"Settings:Region '{region}' is not a valid Azure region name (ASCII letters, digits, hyphen).";
            }

            if (options.Settings.TryGetValue("TranscriptionEndpoint", out var sttEndpoint) && !string.IsNullOrWhiteSpace(sttEndpoint)
                && (!Uri.TryCreate(sttEndpoint, UriKind.Absolute, out var sttUri) || sttUri.Scheme is not ("http" or "https")))
            {
                yield return $"Settings:TranscriptionEndpoint '{sttEndpoint}' is not an HTTP/HTTPS address.";
            }

            if (options.Settings.TryGetValue("TranscriptionApiVersion", out var apiVersion) && !string.IsNullOrWhiteSpace(apiVersion)
                && !AzureSpeechSettings.IsValidApiVersion(apiVersion.Trim()))
            {
                yield return $"Settings:TranscriptionApiVersion '{apiVersion}' contains characters that are not allowed.";
            }

            if (options.Settings.TryGetValue("ProfanityFilterMode", out var profanity) && !string.IsNullOrWhiteSpace(profanity)
                && !AzureSpeechSettings.IsValidProfanityMode(profanity))
            {
                yield return $"Settings:ProfanityFilterMode '{profanity}': allowed values are None, Masked, Removed, Tags.";
            }

            if (options.Settings.TryGetValue("SsmlMaxChars", out var maxCharsRaw) && !string.IsNullOrWhiteSpace(maxCharsRaw)
                && (!int.TryParse(maxCharsRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var maxChars) || maxChars <= 0))
            {
                yield return $"Settings:SsmlMaxChars '{maxCharsRaw}' must be a positive integer.";
            }

            if (options.Settings.TryGetValue("SsmlMaxVoices", out var maxVoicesRaw) && !string.IsNullOrWhiteSpace(maxVoicesRaw)
                && (!int.TryParse(maxVoicesRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var maxVoices) || maxVoices <= 0))
            {
                yield return $"Settings:SsmlMaxVoices '{maxVoicesRaw}' must be a positive integer.";
            }

            if (options.Settings.TryGetValue("EnhancedMode", out var enhancedRaw) && !string.IsNullOrWhiteSpace(enhancedRaw)
                && !bool.TryParse(enhancedRaw.Trim(), out _))
            {
                yield return $"Settings:EnhancedMode '{enhancedRaw}' must be a Boolean value (true/false).";
            }

            yield break;
        }

        if (string.Equals(options.Type, AzureType, StringComparison.OrdinalIgnoreCase) && !UsesApplicationTokens(options)
            && string.IsNullOrWhiteSpace(options.Endpoint))
        {
            yield return "missing Endpoint (e.g. https://<resource>.openai.azure.com).";
        }

        if (options.Settings.TryGetValue(ResponsesRouteBinding.RevisionSetting, out var revision))
        {
            if (string.IsNullOrWhiteSpace(revision) || !string.Equals(options.Type, OpenAIType, StringComparison.OrdinalIgnoreCase)
                || !Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var address)
                || !address.AbsolutePath.TrimEnd('/').EndsWith("/v1", StringComparison.Ordinal)
                || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0
                || !(address.Scheme == "https" || (address.Scheme == "http" && address.IsLoopback)))
            {
                yield return "Settings:LiteLlmResponsesRevision requires an explicit gateway /v1 address and the OpenAI provider type.";
            }

            if (options.Settings.TryGetValue("Store", out var store) && (!bool.TryParse(store, out var stores) || stores))
            {
                yield return "Settings:LiteLlmResponsesRevision requires Store=false.";
            }
        }
    }

    // The key is checked separately from the structure: with FailOnMissingCredentials = false, a missing key only disables this provider's models.
    public IEnumerable<string> ValidateCredentials(string name, ProviderOptions options)
    {
        if (UsesApplicationTokens(options))
        {
            if (_applicationTokens is null)
            {
                yield return "Settings:TokenSource=Application requires a registered IAzureOpenAIAccessTokenSource singleton.";
            }

            yield break;
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            yield return $"missing ApiKey: set it in user secrets or in the environment variable Ziarno__Providers__{name}__ApiKey.";
        }
    }

    public IChatClient CreateChatClient(ProviderContext context) => IsAzureSpeech(context.Options)
        ? throw new NotSupportedException($"Ziarno.OpenAI: provider '{context.Name}' of type AzureSpeech supports speech only (ai.TextToSpeech and ai.SpeechToText).")
        : new ResponsesChatClient(
            OpenAISettings.From(context, _applicationTokens),
            context.Services.GetRequiredService<IHttpClientFactory>(),
            context.Services.GetRequiredService<ILoggerFactory>().CreateLogger<ResponsesChatClient>());

    /// <summary>
    /// Synthesis: OpenAI and Azure OpenAI use <c>/audio/speech</c> (dialog turns are sent separately and Ziarno joins them); Azure Speech
    /// uses SSML with a voice per turn (native dialog, any number of speakers, split into parts according to the request limits).
    /// </summary>
    public SpeechCapabilities? TextToSpeechCapabilities(ProviderOptions options) => IsAzureSpeech(options)
        ? new SpeechCapabilities(["wav", "pcm", "mp3", "opus"], MinDialogSpeakers: 2, MaxDialogSpeakers: int.MaxValue, Ssml: true,
            MaxCharactersPerRequest: Setting(options, "SsmlMaxChars", 5000), MaxTurnsPerRequest: Setting(options, "SsmlMaxVoices", 40))
        : new SpeechCapabilities(["wav", "pcm", "mp3", "opus"], MaxCharactersPerRequest: OpenAITextToSpeechClient.MaxCharacters);

    public ITextToSpeechClient CreateTextToSpeechClient(ProviderContext context) => IsAzureSpeech(context.Options)
        ? new AzureSpeechTextToSpeechClient(AzureSpeechSettings.From(context), context.Services.GetRequiredService<IHttpClientFactory>())
        : new OpenAITextToSpeechClient(OpenAISettings.From(context, _applicationTokens), context.Services.GetRequiredService<IHttpClientFactory>());

    /// <summary>Transcription: OpenAI and Azure OpenAI (<c>/audio/transcriptions</c>) and Azure Speech (Fast Transcription, <c>/speechtotext/transcriptions:transcribe</c>).</summary>
    public bool SupportsSpeechToText(ProviderOptions options) => true;

    public ISpeechToTextClient CreateSpeechToTextClient(ProviderContext context) => IsAzureSpeech(context.Options)
        ? new AzureSpeechSpeechToTextClient(AzureSpeechSettings.From(context), context.Services.GetRequiredService<IHttpClientFactory>())
        : new OpenAISpeechToTextClient(OpenAISettings.From(context, _applicationTokens), context.Services.GetRequiredService<IHttpClientFactory>());

    /// <summary>
    /// Images: OpenAI and Azure OpenAI use <c>/images/generations</c> and <c>/images/edits</c> (up to 10 images per request, up to 16
    /// source images, mask, transparent background in png/webp, quality). Azure Speech has no images.
    /// </summary>
    public ImageCapabilities? ImageCapabilities(ProviderOptions options) => IsAzureSpeech(options)
        ? null
        : new ImageCapabilities(["png", "jpeg", "webp"], MaxImagesPerRequest: 10, Edit: true, Mask: true, TransparentBackground: true,
            MaxInputImages: 16, Quality: true);

    public IImageGenerator CreateImageGenerator(ProviderContext context) => IsAzureSpeech(context.Options)
        ? throw new NotSupportedException($"Ziarno.OpenAI: provider '{context.Name}' of type AzureSpeech does not generate images.")
        : new OpenAIImageGenerator(OpenAISettings.From(context, _applicationTokens), context.Services.GetRequiredService<IHttpClientFactory>());

    private static int Setting(ProviderOptions options, string key, int fallback) =>
        options.Settings.TryGetValue(key, out var value) && int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : fallback;

    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ProviderContext context, EmbeddingRoute route) =>
        new OpenAIEmbeddingGenerator(OpenAISettings.From(context, _applicationTokens), route, context.Services.GetRequiredService<IHttpClientFactory>());

    /// <summary>
    /// Ziarno supports the OpenAI Batch API (Files API, <c>/v1/batches</c> and <c>/v1/responses</c> lines).
    /// Batches on Azure OpenAI require a Global Batch or Data Zone Batch deployment and are not supported by Ziarno.
    /// </summary>
    public string? BatchUnsupportedReason(ProviderOptions options) =>
        IsAzureSpeech(options) ? "Azure Speech has neither chat nor a Batch API"
        : string.Equals(options.Type, AzureType, StringComparison.OrdinalIgnoreCase)
            ? "Azure OpenAI Batch requires a Global Batch or Data Zone Batch deployment, which Ziarno does not support"
        : options.Settings.TryGetValue(ResponsesRouteBinding.RevisionSetting, out var revision) && !string.IsNullOrWhiteSpace(revision)
            ? "a pinned LiteLLM route (Settings:LiteLlmResponsesRevision) cannot confirm batch results for a follow-up conversation"
            : null;

    public IBatchProvider CreateBatchProvider(ProviderContext context) =>
        new OpenAIBatchProvider(
            OpenAISettings.From(context, _applicationTokens),
            context.Services.GetRequiredService<IHttpClientFactory>(),
            CreateChatClient(context));

    /// <summary>
    /// Token counting: OpenAI uses <c>/v1/responses/input_tokens</c>. Azure OpenAI v1 does not have this endpoint (as of November 2026)
    /// and Azure Speech has no chat; there the counter works locally.
    /// </summary>
    public bool SupportsTokenCounting(ProviderOptions options) => string.Equals(options.Type, OpenAIType, StringComparison.OrdinalIgnoreCase);

    public ITokenCountProvider CreateTokenCountProvider(ProviderContext context) =>
        new OpenAITokenCountProvider(OpenAISettings.From(context, _applicationTokens), context.Services.GetRequiredService<IHttpClientFactory>(), CreateChatClient(context));

    /// <summary>Moderation: OpenAI only (<c>/v1/moderations</c>, <c>omni-moderation-latest</c>); Azure OpenAI and Azure Speech do not have this endpoint.</summary>
    public bool SupportsModeration(ProviderOptions options) => string.Equals(options.Type, OpenAIType, StringComparison.OrdinalIgnoreCase);

    public IModerationProvider CreateModerationProvider(ProviderContext context) =>
        new OpenAIModerationProvider(OpenAISettings.From(context, _applicationTokens), context.Services.GetRequiredService<IHttpClientFactory>());

    /// <summary>Realtime GA: both OpenAI and Azure (v1 endpoint).</summary>
    public bool SupportsRealtime(ProviderOptions options) => !IsAzureSpeech(options);

    public IRealtimeClient CreateRealtimeClient(ProviderContext context) =>
        new OpenAIRealtimeClient(
            OpenAISettings.From(context, _applicationTokens),
            context.Services.GetRequiredService<ILoggerFactory>().CreateLogger<OpenAIRealtimeClient>(),
            (OpenAIRealtimeBrowser)CreateRealtimeBrowserProvider(context));

    /// <summary>Direct browser connection: ephemeral tokens, SDP exchange, side channel; OpenAI and Azure.</summary>
    public bool SupportsRealtimeBrowser(ProviderOptions options) => !IsAzureSpeech(options);

    public IRealtimeBrowserProvider CreateRealtimeBrowserProvider(ProviderContext context) =>
        new OpenAIRealtimeBrowser(
            OpenAISettings.From(context, _applicationTokens),
            context.Services.GetRequiredService<IHttpClientFactory>(),
            context.Services.GetRequiredService<ILoggerFactory>().CreateLogger<OpenAIRealtimeBrowser>());

    public ModelCapabilityProfile? GetChatModelCapabilities(ProviderOptions options, string modelId, DateTimeOffset? asOf = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var isAzure = string.Equals(options.Type, AzureType, StringComparison.OrdinalIgnoreCase);
        var isOpenAi = string.Equals(options.Type, OpenAIType, StringComparison.OrdinalIgnoreCase);
        if ((!isAzure && !isOpenAi) || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmed = modelId.Trim();
        var normalized = trimmed.ToLowerInvariant();
        if (IsNonChatModel(normalized))
        {
            return null;
        }

        var strictTools = !options.Settings.TryGetValue("StrictTools", out var strictRaw)
            || !bool.TryParse(strictRaw, out var strictParsed)
            || strictParsed;
        var requiresLowReasoning = OpenAIModels.RequiresReasoning(normalized);

        return new ModelCapabilityProfile
        {
            ProviderType = isAzure ? AzureType : OpenAIType,
            ModelId = trimmed,
            SupportsReasoning = true,
            SupportsMaxEffort = OpenAIModels.IsGpt6(normalized),
            SupportsExtraHighEffort = true,
            SupportsMinimalThinking = !requiresLowReasoning,
            MinReasoning = requiresLowReasoning ? ReasoningEffort.Low : null,
            SupportsRefusalFallback = false,
            SupportsFastSpeed = false,
            RequiresFastSpeedBeta = false,
            SupportsPreservedThinking = false,
            RejectsForcedToolChoice = false,
            SupportsDynamicWebSearch = false,
            SupportsStrictTools = strictTools,
            SupportsCustomSampling = !requiresLowReasoning, // Terra and Luna: only with reasoning "none"
            SupportsPromptCaching = true,
            SupportsTokenCounting = SupportsTokenCounting(options),
            SupportsBatch = BatchUnsupportedReason(options) is null,
        };

        static bool IsNonChatModel(string id) =>
            id.StartsWith("omni-moderation", StringComparison.Ordinal)
            || id.StartsWith("text-embedding-", StringComparison.Ordinal)
            || id.StartsWith("gpt-image-", StringComparison.Ordinal)
            || id.StartsWith("chatgpt-image-", StringComparison.Ordinal)
            || id.StartsWith("gpt-realtime-", StringComparison.Ordinal)
            || id.StartsWith("gpt-live-", StringComparison.Ordinal)
            || id.StartsWith("whisper-", StringComparison.Ordinal)
            || id.StartsWith("tts-", StringComparison.Ordinal)
            || id.Contains("-transcribe", StringComparison.Ordinal)
            || id.Contains("-tts", StringComparison.Ordinal);
    }
}

/// <summary>Settings of one provider after the configuration has been read.</summary>
internal sealed record OpenAISettings(
    string ProviderName,
    bool IsAzure,
    Uri BaseUri,
    string ApiKey,
    bool Store,
    bool StrictTools,
    bool StrictSchemas,
    TimeSpan RequestTimeout,
    TimeSpan HeadersTimeout,
    TimeSpan StreamIdleTimeout)
{
    public bool UsesApplicationTokens { get; init; }

    internal string? ResponsesScope { get; init; }

    internal bool FixedEmbeddingDimensions { get; init; }

    public PrivateNetworkPolicyOptions? PrivateNetworkPolicy { get; init; }

    private IAzureOpenAIAccessTokenSource? ApplicationTokens { get; init; }

    public static OpenAISettings From(ProviderContext context, IAzureOpenAIAccessTokenSource? applicationTokens = null)
    {
        var options = context.Options;
        var isAzure = string.Equals(options.Type, OpenAIProvider.AzureType, StringComparison.OrdinalIgnoreCase);
        var useApplicationTokens = OpenAIProvider.UsesApplicationTokens(options);
        if (useApplicationTokens && (!isAzure || !OpenAIProvider.IsSecureApplicationEndpoint(options.Endpoint)))
        {
            throw new ArgumentException("An application token requires an AzureOpenAI provider with an HTTPS address.", nameof(context));
        }

        _ = PrivateNetworkHttp.TryParseProviderPolicy(options, out var privatePolicy, out _);

        var endpoint = (options.Endpoint?.Trim() is { Length: > 0 } custom ? custom : isAzure ? "" : "https://api.openai.com/v1").TrimEnd('/');
        if (isAzure && !endpoint.EndsWith("/openai/v1", StringComparison.OrdinalIgnoreCase))
        {
            endpoint += "/openai/v1";
        }

        var address = new Uri(endpoint + "/");
        return new OpenAISettings(
            context.Name,
            isAzure,
            address,
            options.ApiKey ?? "",
            context.Setting("Store", false),
            context.Setting("StrictTools", true),
            context.Setting("StrictSchemas", true),
            TimeSpan.FromSeconds(options.TimeoutSeconds ?? 600),
            TimeSpan.FromSeconds(context.Setting("HeadersTimeoutSeconds", 120)),
            TimeSpan.FromSeconds(context.Setting("StreamIdleTimeoutSeconds", 300)))
        {
            HangupTimeout = TimeSpan.FromSeconds(Math.Max(1, context.Setting("HangupTimeoutSeconds", 15))),
            UsesApplicationTokens = useApplicationTokens,
            PrivateNetworkPolicy = privatePolicy,
            ApplicationTokens = applicationTokens,
            ResponsesScope = ResponsesRouteBinding.ForProvider(context.Setting(ResponsesRouteBinding.RevisionSetting), address, options.ApiKey ?? ""),
            FixedEmbeddingDimensions = context.Setting("FixedEmbeddingDimensions", false),
        };
    }

    /// <summary>
    /// Timeout for hanging up a browser call (<c>POST realtime/calls/{id}/hangup</c>): <c>Settings:HangupTimeoutSeconds</c> (15 s). It is
    /// separate from the provider's <c>TimeoutSeconds</c> (600 s), because an unanswered hangup would otherwise block for that long.
    /// </summary>
    public TimeSpan HangupTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Provider name in the OpenTelemetry GenAI convention.</summary>
    public string TelemetryName => IsAzure ? "azure.ai.openai" : "openai";

    public async ValueTask<HttpRequestMessage> CreateRequestAsync(string path, string jsonBody, bool stream, CancellationToken cancellationToken)
    {
        var request = await CreateRequestAsync(HttpMethod.Post, path,
            new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json"), cancellationToken).ConfigureAwait(false);
        if (stream)
        {
            request.Headers.Accept.ParseAdd("text/event-stream");
        }

        return request;
    }

    public async ValueTask<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, new Uri(BaseUri, path)) { Content = content };
        try
        {
            if (IsAzure && !UsesApplicationTokens)
            {
                request.Headers.Add("api-key", ApiKey);
            }
            else
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                    await GetBearerTokenAsync(cancellationToken).ConfigureAwait(false));
            }

            return request;
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    public async ValueTask<string> GetBearerTokenAsync(CancellationToken cancellationToken)
    {
        if (!UsesApplicationTokens)
        {
            return ApiKey;
        }

        var source = ApplicationTokens ?? throw new LlmException(LlmErrorKind.Unauthorized,
            "No Azure OpenAI token source is registered in DI.", ProviderName);
        string token;
        try
        {
            token = await source.GetAccessTokenAsync(ProviderName, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LlmException error)
        {
            throw new LlmException(error.Kind, "The Azure OpenAI token source reported an error.", ProviderName,
                statusCode: error.StatusCode, retryAfter: error.RetryAfter);
        }
        catch (Exception)
        {
            throw new LlmException(LlmErrorKind.Unavailable, "The Azure OpenAI token source is unavailable.", ProviderName);
        }

        if (!IsBearerToken(token))
        {
            throw new LlmException(LlmErrorKind.Unauthorized, "The Azure OpenAI token source returned an invalid Bearer token.", ProviderName);
        }

        return token;
    }

    private static bool IsBearerToken(string? token)
    {
        var body = token.AsSpan().TrimEnd('=');
        if (body.IsEmpty)
        {
            return false;
        }

        foreach (var c in body)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '_' or '~' or '+' or '/'))
            {
                return false;
            }
        }

        return true;
    }
}

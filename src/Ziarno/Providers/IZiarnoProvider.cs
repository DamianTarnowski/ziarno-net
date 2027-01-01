using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>
/// Provider plug-in. Packages such as <c>Ziarno.OpenAI</c> and <c>Ziarno.Ollama</c> register their types; an application can add
/// its own provider the same way. A provider returns a plain <see cref="IChatClient"/> — Ziarno selects the model through
/// <see cref="ChatOptions.ModelId"/>, and the core adds retries, cost tracking and failover.
/// </summary>
public interface IZiarnoProvider
{
    /// <summary>Supported values of <see cref="ProviderOptions.Type"/> (for example <c>AzureOpenAI</c>, <c>OpenAI</c>).</summary>
    IReadOnlyCollection<string> Types { get; }

    /// <summary>
    /// Structural errors in the provider configuration (missing endpoint, invalid format) — checked at startup, always stop startup.
    /// Report missing credentials in <see cref="ValidateCredentials"/> (a provider that reports them here stops startup even with
    /// <see cref="ZiarnoOptions.FailOnMissingCredentials"/> = false).
    /// </summary>
    IEnumerable<string> Validate(string name, ProviderOptions options) => [];

    /// <summary>
    /// Missing credentials (API key, credentials file) — checked at startup. Stops startup when
    /// <see cref="ZiarnoOptions.FailOnMissingCredentials"/> = true (the default); when false, the models of this provider are
    /// not configured (<see cref="ModelState.NotConfigured"/>) and tasks go to their fallback models.
    /// </summary>
    IEnumerable<string> ValidateCredentials(string name, ProviderOptions options) => [];

    /// <summary>
    /// Chat client of the provider. Ziarno creates one per provider and timeout setting, shares it between tasks and owns it: it is disposed with
    /// the application's container, like every client from the other <c>Create…</c> methods that implements <see cref="IDisposable"/>. Do not
    /// return an object that something else disposes.
    /// <para>
    /// Retries, the fallback model, the state of the model and the records of failures work only with <see cref="LlmException"/>: throw it with the kind
    /// that fits (<see cref="LlmErrorKind.RateLimited"/> with <see cref="LlmException.RetryAfter"/>, <see cref="LlmErrorKind.Unauthorized"/> and so on).
    /// Exceptions of <see cref="HttpClient"/>, of a JSON reader and a timeout are translated for you by their type and HTTP status. A stream that ends
    /// before the answer is complete has to throw too, because an ordinary end means a complete answer.
    /// </para>
    /// <para>
    /// Report tokens in <see cref="ChatResponse.Usage"/>, and in a stream in <see cref="UsageContent"/>: costs and budgets come from them. Without them
    /// the cost of a model with prices is an estimate from the length of the texts. <see cref="ProviderOptions.TimeoutSeconds"/> is enforced for a whole
    /// answer; limits for a stream are up to the client.
    /// </para>
    /// </summary>
    IChatClient CreateChatClient(ProviderContext context);

    /// <summary>
    /// Embedding generator for one entry of <c>Ziarno:Embeddings</c>, always called with the model of <paramref name="route"/>. Ziarno owns and
    /// disposes it, as in <see cref="CreateChatClient"/>.
    /// </summary>
    IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ProviderContext context, EmbeddingRoute route) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' does not support embeddings.");

    /// <summary>
    /// Why a provider of this type (with this configuration) does not support the Batch API; null — it does
    /// (<see cref="CreateBatchProvider"/>). Checked when the batch client is created (<c>ai.Batch(task)</c>), so that missing support is
    /// a clear <see cref="NotSupportedException"/> with a reason rather than an HTTP error on submission.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    string? BatchUnsupportedReason(ProviderOptions options) => $"a provider of type '{options.Type}' has no Batch API in Ziarno";

    /// <summary>The provider's Batch API — called only when <see cref="BatchUnsupportedReason"/> returns null.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    IBatchProvider CreateBatchProvider(ProviderContext context) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' does not support the Batch API.");

    /// <summary>
    /// Speech synthesis: what the provider can do (formats, native dialog, SSML, request limits); null — no synthesis. Checked at
    /// startup for the models of <c>Speech:TextToSpeech</c> tasks.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    SpeechCapabilities? TextToSpeechCapabilities(ProviderOptions options) => null;

    /// <summary>
    /// Speech synthesis client. Ziarno selects the model through <see cref="TextToSpeechOptions.ModelId"/>, the provider's voice through
    /// <see cref="TextToSpeechOptions.VoiceId"/> and the format (<c>wav</c>/<c>pcm</c>/<c>mp3</c>/<c>opus</c>) through
    /// <see cref="TextToSpeechOptions.AudioFormat"/>; the rest is in <see cref="ZiarnoTextToSpeechOptions"/>. Native dialog goes through
    /// <see cref="IDialogTextToSpeechClient"/> obtained from <c>GetService</c>. Errors are <see cref="LlmException"/>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    ITextToSpeechClient CreateTextToSpeechClient(ProviderContext context) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' does not support speech synthesis.");

    /// <summary>Whether a provider of this type transcribes speech (<see cref="CreateSpeechToTextClient"/>) — checked at startup.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    bool SupportsSpeechToText(ProviderOptions options) => false;

    /// <summary>
    /// Transcription client: the model comes through <see cref="SpeechToTextOptions.ModelId"/>, the language through
    /// <see cref="SpeechToTextOptions.SpeechLanguage"/>, the recording type and the hint in <see cref="ZiarnoSpeechToTextOptions"/>. Usage is
    /// reported in <see cref="SpeechToTextResponse.Usage"/> (tokens, or duration in <see cref="ZiarnoKeys.AudioDurationMs"/>).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    ISpeechToTextClient CreateSpeechToTextClient(ProviderContext context) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' does not support speech transcription.");

    /// <summary>
    /// Whether a provider of this type has a moderation classifier (<see cref="CreateModerationProvider"/>) — OpenAI
    /// <c>/v1/moderations</c>; checked when the client is created (<c>ai.ModerationModel(alias)</c>).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    bool SupportsModeration(ProviderOptions options) => false;

    /// <summary>The provider's moderation classifier — called only when <see cref="SupportsModeration"/> returns true.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    IModerationProvider CreateModerationProvider(ProviderContext context) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' has no moderation classifier.");

    /// <summary>
    /// Images: what the provider can do (formats, editing, mask, number of images per request); null — no images. Checked at
    /// startup for the models of <c>Images:Tasks</c> tasks.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    ImageCapabilities? ImageCapabilities(ProviderOptions options) => null;

    /// <summary>
    /// Image generator. Ziarno selects the model through <see cref="ImageGenerationOptions.ModelId"/>, the number of images
    /// (at most <see cref="ImageCapabilities.MaxImagesPerRequest"/>) through <see cref="ImageGenerationOptions.Count"/> and the format through
    /// <see cref="ImageGenerationOptions.MediaType"/>; size, aspect ratio, quality, background, mask and the rest are in
    /// <see cref="ZiarnoImageGenerationOptions"/> (always this class). The request is an edit when
    /// <see cref="ImageGenerationRequest.OriginalImages"/> is not empty. Images are returned as <see cref="DataContent"/>, usage in
    /// <see cref="ImageGenerationResponse.Usage"/> (image tokens in <see cref="ZiarnoKeys.ImageInputTokens"/> /
    /// <see cref="ZiarnoKeys.ImageOutputTokens"/>, the image count in <see cref="ZiarnoKeys.Images"/>). Errors are <see cref="LlmException"/>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    IImageGenerator CreateImageGenerator(ProviderContext context) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' does not support images.");

    /// <summary>
    /// Video: what the provider and the model can do (resolutions, aspect ratios, start frame, audio); null — no video generation.
    /// Checked at startup for the models of <c>Video:Tasks</c> tasks and before a candidate is selected.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
    VideoCapabilities? VideoCapabilities(ProviderOptions options, string? modelId = null) => null;

    /// <summary>The provider's video generator — long-running operations and a free model probe.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Video)]
    IVideoProvider CreateVideoProvider(ProviderContext context) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' does not support video generation.");

    /// <summary>
    /// Public capability profile of a chat model for the given provider configuration and model identifier —
    /// no reflection and no network calls. <see langword="null"/> for providers without chat or without a capability description.
    /// </summary>
    ModelCapabilityProfile? GetChatModelCapabilities(ProviderOptions options, string modelId, DateTimeOffset? asOf = null) => null;

    /// <summary>
    /// Whether a provider of this type counts input tokens through its own endpoint (<see cref="CreateTokenCountProvider"/>). Without it
    /// the token counter (<c>ai.Tokens(task).CountAsync</c>) returns an estimate with <c>Exact = false</c>.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    bool SupportsTokenCounting(ProviderOptions options) => false;

    /// <summary>Exact input token counting — called only when <see cref="SupportsTokenCounting"/> returns true.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    ITokenCountProvider CreateTokenCountProvider(ProviderContext context) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' does not count tokens.");

    /// <summary>
    /// Whether a provider of this type supports realtime voice (<see cref="CreateRealtimeClient"/>) — checked at startup, so that a
    /// voice task on a provider without realtime stops startup instead of failing on the first conversation.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    bool SupportsRealtime(ProviderOptions options) => false;

    /// <summary>
    /// Provider configuration errors that concern realtime voice only (for example Vertex: Live does not work in the <c>global</c>
    /// location) — checked at startup for providers used in voice tasks; they always stop startup.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    IEnumerable<string> ValidateRealtime(string name, ProviderOptions options) => [];

    /// <summary>
    /// Whether the session model transcribes the user's speech itself (Gemini Live: transcription is included in the model's token price) —
    /// a voice task then needs no separate transcription model for this provider (<c>Transcription:Model</c>/<c>Fallback</c>).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    bool HasBuiltInRealtimeTranscription(ProviderOptions options) => false;

    /// <summary>
    /// Client for realtime voice sessions. Ziarno selects the model through <see cref="RealtimeSessionOptions.Model"/> (the provider's
    /// identifier); settings outside Microsoft.Extensions.AI arrive in <see cref="ZiarnoRealtimeSessionOptions"/>. Report a failure to
    /// establish the session (connection refused, configuration rejected) as <see cref="LlmException"/> — Ziarno then tries
    /// the next model of the task. Ziarno enforces the setup timeout with the cancellation token.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    IRealtimeClient CreateRealtimeClient(ProviderContext context) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' does not support realtime voice.");

    /// <summary>
    /// Whether the provider issues credentials for a browser that connects to it directly (ephemeral tokens, SDP exchange).
    /// Vertex does not issue ephemeral tokens, so its models are skipped here.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    bool SupportsRealtimeBrowser(ProviderOptions options) => false;

    /// <summary>Ephemeral tokens, SDP exchange and hang-up for a browser that connects directly.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
    IRealtimeBrowserProvider CreateRealtimeBrowserProvider(ProviderContext context) =>
        throw new NotSupportedException($"A provider of type '{context.Options.Type}' does not issue browser credentials (realtime).");
}

/// <summary>
/// For a browser that connects to the provider directly: the session configuration arrives already merged with the task (the same
/// builder as for a server session), and the provider turns it into a token request or an SDP exchange. Errors are
/// <see cref="LlmException"/> (Ziarno then tries the next model of the task).
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
public interface IRealtimeBrowserProvider
{
    /// <summary>Ephemeral token with a locked (Gemini) or initial (OpenAI) session configuration.</summary>
    Task<RealtimeClientSecret> CreateClientSecretAsync(RealtimeBrowserRequest request, CancellationToken cancellationToken);

    /// <summary>Server-side SDP exchange; a provider without WebRTC throws <see cref="NotSupportedException"/>.</summary>
    Task<RealtimeCallAnswer> CreateCallAsync(RealtimeBrowserRequest request, string offerSdp, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The provider does not support SDP exchange (WebRTC).");

    /// <summary>Hangs up the browser's connection.</summary>
    Task HangupCallAsync(string callId, string modelId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The provider does not support hanging up calls (WebRTC).");
}

/// <summary>Request for browser credentials.</summary>
/// <param name="Model">The task's model on which the conversation is to be created.</param>
/// <param name="Options">Session options merged with the task configuration (as when a server session is established).</param>
/// <param name="TokenLifetime">How long the token allows a connection to be started (OpenAI).</param>
/// <param name="SessionLifetime">Gemini: how long messages may be sent (the task's time limit; 0 — 30 min).</param>
/// <param name="NewSessionWindow">Gemini: how long the token allows a new session to be started.</param>
/// <param name="SafetyIdentifier">Hash of the end user's identifier (OpenAI <c>OpenAI-Safety-Identifier</c>) or null.</param>
[System.Diagnostics.CodeAnalysis.Experimental("MEAI001")]
public sealed record RealtimeBrowserRequest(
    RealtimeModelRoute Model,
    ZiarnoRealtimeSessionOptions Options,
    TimeSpan TokenLifetime,
    TimeSpan SessionLifetime,
    TimeSpan NewSessionWindow,
    string? SafetyIdentifier)
{
    /// <summary>
    /// Gemini: conversation resumption handle (<c>sessionResumptionUpdate.newHandle</c>) — a new token with the handle in the locked
    /// <c>setup</c>; null — a new conversation. A provider without resumption rejects a request with a handle
    /// (<see cref="NotSupportedException"/>).
    /// </summary>
    public string? ResumeHandle { get; init; }
}

/// <summary>Everything a provider needs to build a client.</summary>
public sealed record ProviderContext(string Name, ProviderOptions Options, IServiceProvider Services)
{
    /// <summary>Text setting from <see cref="ProviderOptions.Settings"/>.</summary>
    public string? Setting(string key) => Options.Settings.TryGetValue(key, out var value) ? value : null;

    public bool Setting(string key, bool fallback) =>
        Options.Settings.TryGetValue(key, out var value) && bool.TryParse(value, out var parsed) ? parsed : fallback;

    public int Setting(string key, int fallback) =>
        Options.Settings.TryGetValue(key, out var value)
        && int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    /// <summary>Name of the HTTP client in <c>IHttpClientFactory</c> — the application can add its own handlers to it.</summary>
    public string HttpClientName => HttpClientNameFor(Name);

    public static string HttpClientNameFor(string providerName) => "ziarno-" + providerName;
}

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Providers;

namespace Ziarno.Ollama;

/// <summary>
/// Provider of type <c>Ollama</c> — native API (<c>/api/chat</c>, <c>/api/embed</c>), e.g. a machine in the local network.
/// <para>Settings (<c>Providers:x:Settings</c>): <c>KeepAlive</c> (e.g. <c>30m</c>), <c>HeadersTimeoutSeconds</c> (180 —
/// the first call loads the model into memory), <c>StreamIdleTimeoutSeconds</c> (300), <c>PrivateNetwork</c> (<c>true</c> —
/// blocks public addresses and IMDS metadata after DNS resolution, disables redirects and proxies).</para>
/// <para>Type <c>WhisperCpp</c> — a local whisper.cpp server (<c>POST /inference</c>), speech transcription only: free
/// and private, e.g. <c>http://localhost:11435</c>; mark its models with <c>Local: true</c>.</para>
/// </summary>
public sealed class OllamaProvider : IZiarnoProvider
{
    public const string Type = "Ollama";

    /// <summary>Local whisper.cpp server — speech transcription.</summary>
    public const string WhisperCppType = "WhisperCpp";

    /// <summary>Local piper.http_server — synthesis with a single voice.</summary>
    public const string PiperType = "Piper";

    public IReadOnlyCollection<string> Types { get; } = [Type, WhisperCppType, PiperType];

    private static bool IsPiper(ProviderOptions options) => string.Equals(options.Type, PiperType, StringComparison.OrdinalIgnoreCase);

    private static bool IsWhisper(ProviderOptions options) => string.Equals(options.Type, WhisperCppType, StringComparison.OrdinalIgnoreCase);

    public IEnumerable<string> Validate(string name, ProviderOptions options)
    {
        if (IsPiper(options) && !IsHttpUri(options.Endpoint))
        {
            yield return "Piper requires an HTTP(S) Endpoint of your own voice server.";
        }
        else if (IsWhisper(options) && !IsHttpUri(options.Endpoint))
        {
            yield return "WhisperCpp requires a valid HTTP(S) Endpoint of a whisper.cpp server (e.g. http://localhost:11435).";
        }
        else if (!IsPiper(options) && !IsWhisper(options) && !string.IsNullOrWhiteSpace(options.Endpoint) && !IsHttpUri(options.Endpoint))
        {
            yield return $"invalid HTTP(S) Endpoint of provider \"{name}\".";
        }

        if (options.TimeoutSeconds is { } timeoutSeconds && (timeoutSeconds <= 0 || timeoutSeconds > 86_400))
        {
            yield return "TimeoutSeconds must be in the range 1–86400 s.";
        }

        foreach (var settingName in new[] { "HeadersTimeoutSeconds", "StreamIdleTimeoutSeconds" })
        {
            if (options.Settings.TryGetValue(settingName, out var raw) && !string.IsNullOrWhiteSpace(raw)
                && (!int.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed <= 0 || parsed > 86_400))
            {
                yield return $"{settingName} must be an integer in the range 1–86400 s.";
            }
        }
    }

    private static bool IsHttpUri(string? endpoint) =>
        Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    public IChatClient CreateChatClient(ProviderContext context) => IsWhisper(context.Options) || IsPiper(context.Options)
        ? throw new NotSupportedException($"Ziarno.Ollama: provider \"{context.Name}\" handles speech only, not chat.")
        : new OllamaChatClient(OllamaSettings.From(context), context.Services.GetRequiredService<IHttpClientFactory>());

    public SpeechCapabilities? TextToSpeechCapabilities(ProviderOptions options) => IsPiper(options) ? new(["wav", "pcm"]) : null;

    public ITextToSpeechClient CreateTextToSpeechClient(ProviderContext context) => IsPiper(context.Options)
        ? new PiperTextToSpeechClient(OllamaSettings.From(context), context.Services.GetRequiredService<IHttpClientFactory>())
        : throw new NotSupportedException("This provider does not support speech synthesis.");

    public bool SupportsSpeechToText(ProviderOptions options) => IsWhisper(options);

    public ISpeechToTextClient CreateSpeechToTextClient(ProviderContext context) =>
        new WhisperCppSpeechToTextClient(OllamaSettings.From(context), context.Services.GetRequiredService<IHttpClientFactory>());

    public IEmbeddingGenerator<string, Embedding<float>> CreateEmbeddingGenerator(ProviderContext context, EmbeddingRoute route) =>
        new OllamaEmbeddingGenerator(OllamaSettings.From(context), route, context.Services.GetRequiredService<IHttpClientFactory>());

    public ModelCapabilityProfile? GetChatModelCapabilities(ProviderOptions options, string modelId, DateTimeOffset? asOf = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.Equals(options.Type, Type, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        return new ModelCapabilityProfile
        {
            ProviderType = Type,
            ModelId = modelId.Trim(),
            SupportsReasoning = true,
            SupportsMaxEffort = false,
            SupportsExtraHighEffort = false,
            SupportsMinimalThinking = true,
            MinReasoning = null,
            SupportsRefusalFallback = false,
            SupportsFastSpeed = false,
            RequiresFastSpeedBeta = false,
            SupportsPreservedThinking = false,
            RejectsForcedToolChoice = false,
            SupportsDynamicWebSearch = false,
            SupportsStrictTools = false,
            SupportsCustomSampling = true,
            SupportsPromptCaching = false,
            SupportsTokenCounting = false,
            SupportsBatch = false,
        };
    }
}

internal sealed record OllamaSettings(
    string ProviderName,
    Uri BaseUri,
    string? ApiKey,
    string? KeepAlive,
    TimeSpan RequestTimeout,
    TimeSpan HeadersTimeout,
    TimeSpan StreamIdleTimeout)
{
    public static OllamaSettings From(ProviderContext context) => new(
        context.Name,
        new Uri((string.IsNullOrWhiteSpace(context.Options.Endpoint) ? "http://localhost:11434" : context.Options.Endpoint.Trim()).TrimEnd('/') + "/"),
        context.Options.ApiKey,
        context.Setting("KeepAlive"),
        TimeSpan.FromSeconds(context.Options.TimeoutSeconds ?? 600),
        TimeSpan.FromSeconds(context.Setting("HeadersTimeoutSeconds", 180)),
        TimeSpan.FromSeconds(context.Setting("StreamIdleTimeoutSeconds", 300)));

    public HttpRequestMessage CreateRequest(string path, string jsonBody)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, path))
        {
            Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrEmpty(ApiKey))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiKey);
        }

        return request;
    }
}

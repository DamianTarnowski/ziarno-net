using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Gemini API ephemeral tokens for the browser (Vertex does not issue them): <c>POST https://generativelanguage.googleapis.com/v1beta/auth_tokens</c>
/// with the key in <c>x-goog-api-key</c> and a locked <c>setup</c> from the task (built the same way as for a server session). The browser
/// connects to <c>…GenerativeService.BidiGenerateContentConstrained?access_token=…</c>; the address contains the token, so it is a secret.
/// Cost and tools do not pass through the server: usage reported by the browser is untrusted, the browser sends tool calls back to
/// <see cref="IZiarnoRealtimeBrowser.ExecuteToolAsync"/>, and the token's <c>expireTime</c> limits the call duration (task limit).
/// </summary>
internal sealed partial class GeminiLiveBrowser(
    string providerName,
    string apiKey,
    Uri authTokensUri,
    Uri constrainedUri,
    GeminiLiveSettings settings,
    IHttpClientFactory httpClientFactory,
    ILogger logger) : IRealtimeBrowserProvider
{
    public const string AuthTokensEndpoint = "https://generativelanguage.googleapis.com/v1beta/auth_tokens";

    /// <summary>Gemini also accepts 24 kHz, but browsers usually record at 16/48 kHz; 16 kHz is the format in the Live documentation.</summary>
    public const string InputAudioMediaType = "audio/pcm;rate=16000";

    public const string OutputAudioMediaType = "audio/pcm;rate=24000";

    public async Task<RealtimeClientSecret> CreateClientSecretAsync(RealtimeBrowserRequest request, CancellationToken cancellationToken)
    {
        if (!settings.Resumption && request.ResumeHandle is not null)
        {
            throw new NotSupportedException("Gemini Live: resumption is disabled. Create a new session without ResumeHandle.");
        }
        var model = request.Model.ModelId;
        var modelPath = ModelPath(model);
        // Resumption: the handle goes into the locked setup of a new token, because a token is single use and the old one cannot resume the call.
        var setup = GeminiLiveProtocol.Setup(request.Options, modelPath, settings, resumeHandle: request.ResumeHandle);
        var now = DateTimeOffset.UtcNow;
        var expires = now.Add(request.SessionLifetime);
        // The window for starting must not extend past the token's end (a short task limit, e.g. 30 s with a 60 s window).
        var newSession = now.Add(request.NewSessionWindow);
        var body = GeminiLiveProtocol.AuthTokenRequest(setup, expires, newSession < expires ? newSession : expires).ToJsonString();
        using var message = new HttpRequestMessage(HttpMethod.Post, authTokensUri)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        message.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(providerName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(http, message, TimeSpan.FromSeconds(30), providerName, model, cancellationToken)
            .ConfigureAwait(false);
        var text = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, providerName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var exception = GoogleErrors.FromHttp((int)response.StatusCode, response.Headers, text, providerName, model);
            LogFailed(logger, providerName, model, (int)response.StatusCode);
            throw exception;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("the realtime auth_tokens response", text.Length, ex, providerName, model, LlmErrorKind.Unknown);
        }

        using var parsed = document;
        var token = GeminiLiveProtocol.AuthToken(parsed.RootElement)
            ?? throw new LlmException(LlmErrorKind.Unknown, $"{providerName} ({model}) realtime: auth_tokens response without a token (name).", providerName, model);
        return new RealtimeClientSecret(
            token,
            expires,
            RealtimeBrowserTransport.GeminiWebSocket,
            ConnectUri(constrainedUri, token),
            request.Model.ModelAlias,
            request.Model.Provider,
            model)
        {
            // The provider takes the configuration from the token; the browser sends only the model (the first message is required) and, on
            // resumption, the handle too (the same as in the locked setup).
            Setup = new JsonObject
            {
                ["setup"] = settings.Resumption && request.ResumeHandle is { } handle
                    ? new JsonObject { ["model"] = modelPath, ["sessionResumption"] = new JsonObject { ["handle"] = handle } }
                    : new JsonObject { ["model"] = modelPath },
            },
            InputAudioMediaType = InputAudioMediaType,
            OutputAudioMediaType = OutputAudioMediaType,
        };
    }

    internal static string ModelPath(string model) => model.StartsWith("models/", StringComparison.Ordinal) ? model : "models/" + model;

    /// <summary>Address with the token; parameters of a custom <c>LiveEndpoint</c> (e.g. a proxy) are kept.</summary>
    internal static Uri ConnectUri(Uri constrained, string token)
    {
        var existing = constrained.Query.TrimStart('?');
        var access = "access_token=" + Uri.EscapeDataString(token);
        return new UriBuilder(constrained) { Query = existing.Length == 0 ? access : existing + "&" + access }.Uri;
    }

    /// <summary>Live address with a token: <c>…BidiGenerateContent</c> → <c>…BidiGenerateContentConstrained</c>.</summary>
    internal static Uri ConstrainedUri(Uri live)
    {
        var path = live.AbsolutePath;
        return path.EndsWith("BidiGenerateContent", StringComparison.Ordinal)
            ? new UriBuilder(live) { Path = path + "Constrained", Query = "" }.Uri
            : live;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}) realtime: browser token rejected ({Status})")]
    private static partial void LogFailed(ILogger logger, string provider, string model, int status);
}

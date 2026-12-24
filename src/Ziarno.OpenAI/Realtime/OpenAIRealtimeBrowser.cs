using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// Browser connecting directly to OpenAI / Azure OpenAI (behavior checked against the live services in November 2026):
/// <list type="bullet">
/// <item>ephemeral token: <c>POST {base}/realtime/client_secrets</c> (OpenAI <c>https://api.openai.com/v1/</c>, Azure GA
/// <c>https://&lt;resource&gt;/openai/v1/</c> with the <c>api-key</c> header), with <c>expires_after</c> and the full session including the
/// model in the body; the browser exchanges SDP at <c>{base}/realtime/calls</c> with <c>Authorization: Bearer ek_…</c>;</item>
/// <item>SDP exchange on the server: OpenAI accepts a multipart <c>POST {base}/realtime/calls</c> (<c>sdp</c> + <c>session</c>) with the
/// key; Azure accepts the multipart request only with an ephemeral token (the server issues one for itself); the response is 201 with
/// the SDP and the header <c>Location: /v1/realtime/calls/rtc_…</c>;</item>
/// <item>hangup: <c>POST {base}/realtime/calls/{id}/hangup</c> with the key (on Azure too; an ephemeral token gives 401).</item>
/// </list>
/// On Azure a token can be issued only for a deployed model, and the <c>webrtcfilter=on</c> filter in the browser address removes
/// function call events, so Ziarno does not add it.
/// </summary>
internal sealed partial class OpenAIRealtimeBrowser(OpenAISettings settings, IHttpClientFactory httpClientFactory, ILogger logger) : IRealtimeBrowserProvider
{
    /// <summary>Longest accepted SDP answer from the provider (usually 1–3 KB).</summary>
    private const int MaxAnswerChars = 64 * 1024;

    /// <summary>Address to which the browser sends the SDP offer with the ephemeral token.</summary>
    internal Uri CallsUri => new(settings.BaseUri, "realtime/calls");

    public async Task<RealtimeClientSecret> CreateClientSecretAsync(RealtimeBrowserRequest request, CancellationToken cancellationToken)
    {
        if (request.ResumeHandle is not null)
        {
            throw new NotSupportedException("OpenAI Realtime does not resume conversations by handle; a WebRTC conversation starts from the beginning.");
        }

        var model = request.Model.ModelId;
        var body = OpenAIRealtimeProtocol.ClientSecretRequest(request.Options, model, request.TokenLifetime).ToJsonString();
        using var message = await settings.CreateRequestAsync("realtime/client_secrets", body, stream: false, cancellationToken).ConfigureAwait(false);
        AddSafetyIdentifier(message, request.SafetyIdentifier);
        var text = await SendAsync(message, model, cancellationToken).ConfigureAwait(false);
        using var document = Parse(text, model);
        var secret = OpenAIRealtimeProtocol.ClientSecret(document.RootElement)
            ?? throw new LlmException(
                LlmErrorKind.Unknown,
                $"{settings.ProviderName} ({model}) realtime: the client_secrets response has no token (value).",
                settings.ProviderName,
                model);
        return new RealtimeClientSecret(
            secret.Value,
            secret.ExpiresAt ?? DateTimeOffset.UtcNow.Add(request.TokenLifetime),
            RealtimeBrowserTransport.WebRtc,
            CallsUri,
            request.Model.ModelAlias,
            request.Model.Provider,
            model);
    }

    public async Task<RealtimeCallAnswer> CreateCallAsync(RealtimeBrowserRequest request, string offerSdp, CancellationToken cancellationToken)
    {
        var model = request.Model.ModelId;
        using var message = new HttpRequestMessage(HttpMethod.Post, CallsUri) { Content = CallContent(request.Options, model, offerSdp) };
        if (settings.IsAzure)
        {
            // Azure (measured in November 2026): SDP exchange with the key → 401 "This operation requires ephemeral tokens
            // for authentication"; with a token and bare SDP (application/sdp) → 400 "Missing required parameter: 'session.type'".
            // An ephemeral token plus multipart with the session works; the server issues the token for itself and the token never leaves the server.
            var secret = await CreateClientSecretAsync(request with { TokenLifetime = TimeSpan.FromSeconds(60) }, cancellationToken).ConfigureAwait(false);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret.Token);
        }
        else
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }

        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/sdp"));
        AddSafetyIdentifier(message, request.SafetyIdentifier);
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(http, message, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        var text = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw Failure(response, text, model);
        }

        var callId = OpenAIRealtimeProtocol.CallIdFromLocation(response.Headers.Location?.OriginalString);
        if (callId is null || text.Length > MaxAnswerChars || !text.StartsWith("v=0", StringComparison.Ordinal))
        {
            throw new LlmException(
                LlmErrorKind.Unknown,
                $"{settings.ProviderName} ({model}) realtime: the SDP exchange response has no call identifier or no valid SDP " +
                $"(Location: {response.Headers.Location?.OriginalString ?? "none"}).",
                settings.ProviderName,
                model);
        }

        LogCallCreated(logger, settings.ProviderName, model, callId);
        return new RealtimeCallAnswer(text, callId, request.Model.ModelAlias, request.Model.Provider, model);
    }

    public async Task HangupCallAsync(string callId, string modelId, CancellationToken cancellationToken)
    {
        if (!OpenAIRealtimeProtocol.IsCallId(callId))
        {
            throw new ArgumentException($"Ziarno.OpenAI realtime: invalid call identifier '{callId}'.", nameof(callId));
        }

        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;

        // A separate, short timeout for the whole hangup: this is cleanup, not a model response, and the provider timeout (600 s) would keep
        // the caller (the hangup endpoint, the end of the side channel) waiting for 10 minutes when the provider does not respond.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(settings.HangupTimeout);
        try
        {
            using var message = await settings.CreateRequestAsync($"realtime/calls/{callId}/hangup", "{}", stream: false, limit.Token)
                .ConfigureAwait(false);
            using var response = await ProviderHttp.SendAsync(http, message, settings.HangupTimeout, settings.ProviderName, modelId, limit.Token)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            {
                // 404: the call has already ended (the browser disconnected or the provider closed it); the goal is achieved.
                return;
            }

            // The status has already arrived and the error body is needed only for the description; if it does not arrive before the timeout, the
            // status alone remains (otherwise a 500 just before the timeout would be reported as "no response").
            string text;
            try
            {
                text = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, modelId, limit.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or LlmException && !cancellationToken.IsCancellationRequested)
            {
                text = "";
            }

            throw Failure(response, text, modelId);
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.Timeout)
        {
            LogHangupTimeout(logger, settings.ProviderName, modelId, callId, (int)settings.HangupTimeout.TotalSeconds);
            throw;
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogHangupTimeout(logger, settings.ProviderName, modelId, callId, (int)settings.HangupTimeout.TotalSeconds);
            throw new LlmException(
                LlmErrorKind.Timeout,
                $"{settings.ProviderName} ({modelId}) realtime: hangup of {callId} got no response within {settings.HangupTimeout.TotalSeconds:0} s.",
                settings.ProviderName,
                modelId,
                innerException: ex);
        }
    }

    /// <summary>
    /// Body of the SDP exchange: multipart with the parts <c>sdp</c> (<c>application/sdp</c>) and <c>session</c> (<c>application/json</c>, the
    /// same session as in the ephemeral token).
    /// </summary>
    internal static MultipartFormDataContent CallContent(RealtimeSessionOptions options, string model, string offerSdp)
    {
        var sdp = new StringContent(offerSdp, Encoding.UTF8);
        sdp.Headers.ContentType = new MediaTypeHeaderValue("application/sdp");
        var session = new StringContent(OpenAIRealtimeProtocol.SessionWithModel(options, model).ToJsonString(), Encoding.UTF8);
        session.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return new MultipartFormDataContent { { sdp, "sdp" }, { session, "session" } };
    }

    private static void AddSafetyIdentifier(HttpRequestMessage message, string? identifier)
    {
        if (identifier is { Length: > 0 })
        {
            message.Headers.TryAddWithoutValidation("OpenAI-Safety-Identifier", identifier);
        }
    }

    private async Task<string> SendAsync(HttpRequestMessage message, string model, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await ProviderHttp.SendAsync(http, message, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        var text = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        return response.IsSuccessStatusCode ? text : throw Failure(response, text, model);
    }

    /// <summary>A response that is not JSON (e.g. a proxy error page) is a provider error, not a parser exception.</summary>
    private JsonDocument Parse(string text, string model)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("the realtime response", text.Length, ex, settings.ProviderName, model, LlmErrorKind.Unknown);
        }
    }

    private LlmException Failure(HttpResponseMessage response, string body, string model)
    {
        var exception = OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, body, settings.ProviderName, model);
        LogFailed(logger, settings.ProviderName, model, (int)response.StatusCode, exception.ProviderCode);
        return exception;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Provider} ({Model}) realtime: WebRTC call {CallId} established (SDP exchange on the server)")]
    private static partial void LogCallCreated(ILogger logger, string provider, string model, string callId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}) realtime: hangup of call {CallId} got no response within {Seconds} s (Settings:HangupTimeoutSeconds); the call may stay open at the provider until its own limit")]
    private static partial void LogHangupTimeout(ILogger logger, string provider, string model, string callId, int seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}) realtime: request for the browser rejected ({Status}, {Code})")]
    private static partial void LogFailed(ILogger logger, string provider, string model, int status, string? code);
}

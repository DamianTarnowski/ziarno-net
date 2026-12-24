using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// <see cref="IChatClient"/> for Gemini in Vertex AI and in the Gemini API with a key: <c>generateContent</c> /
/// <c>streamGenerateContent?alt=sse</c>; the differences between the two (address, authentication, request fields) are in
/// <see cref="VertexSettings"/> and <see cref="GeminiRequest.AdaptForGeminiApi"/>.
/// </summary>
internal sealed partial class GeminiChatClient(VertexSettings settings, GoogleAccessTokens tokens, IHttpClientFactory httpClientFactory,
    ILogger? logger = null, bool preserveUsagePresence = true)
    : IChatClient
{
    private readonly ChatClientMetadata _metadata = new(settings.SystemName, settings.ApiBase ?? new Uri($"https://{settings.Host}/"));
    private readonly GeminiContextCache _cache = new(settings, tokens, httpClientFactory, logger);
    private readonly ConcurrentDictionary<string, byte> _gemini4Warned = new(StringComparer.OrdinalIgnoreCase);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var body = Build(messages, options);
        var model = options!.ModelId!;
        using var response = await SendWithCacheAsync(body, model, "generateContent", settings.RequestTimeout, cancellationToken)
            .ConfigureAwait(false);
        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        return ProviderHttp.ParseJson(payload, settings.ProviderName, model,
            root => GeminiParser.Parse(root, settings.ProviderName, model, preserveUsagePresence));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var body = Build(messages, options);
        var model = options!.ModelId!;
        using var response = await SendWithCacheAsync(body, model, "streamGenerateContent?alt=sse", settings.HeadersTimeout, cancellationToken)
            .ConfigureAwait(false);

        // A gateway may answer with plain JSON (a whole response, or an array of its parts), which the reader of events would skip.
        var whole = string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);
        await using var stream = whole ? Stream.Null : await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var state = new GeminiStreamState(settings.ProviderName, model, preserveUsagePresence);
        await using var events = (whole
            ? ReadPartsAsync(response, model, cancellationToken)
            : StreamReaders.ReadServerSentEventsAsync(stream, settings.StreamIdleTimeout, settings.ProviderName, model, cancellationToken))
            .GetAsyncEnumerator(cancellationToken);
        var ended = false;
        var held = whole ? new List<ChatResponseUpdate>() : null;   // already here as a whole, so its usage is known before the caller can stop
        try
        {
            while (true)
            {
                IReadOnlyList<ChatResponseUpdate> updates;
                try
                {
                    if (!await events.MoveNextAsync().ConfigureAwait(false)) break;
                    updates = ProviderHttp.ParseStreamEvent(events.Current, settings.ProviderName, model, state.Apply);
                }
                catch (Exception ex)
                {
                    BilledUsage.Interrupted(ex, state.Received);
                    throw;
                }

                if (held is not null)
                {
                    held.AddRange(updates);
                    continue;
                }

                foreach (var update in updates)
                {
                    yield return update;
                }
            }

            foreach (var update in held ?? [])
            {
                yield return update;
            }

            var last = state.Complete();
            ended = true;
            yield return last;
        }
        finally
        {
            if (!ended) ProviderUsageProgress.StoppedAfter(state.Received);
        }
    }

    private async IAsyncEnumerable<string> ReadPartsAsync(HttpResponseMessage response, string model, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
        var array = payload.AsSpan().TrimStart().StartsWith("[");   // the shared reader takes an object only
        foreach (var part in ProviderHttp.ParseJson(array ? $"{{\"parts\":{payload}}}" : payload, settings.ProviderName, model, root =>
            array ? root.GetProperty("parts").EnumerateArray().Select(p => p.GetRawText()).ToList() : [root.GetRawText()]))
        {
            yield return part;
        }
    }

    private JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var body = GeminiRequest.Build(messages, options, settings.ProviderName, this);
        WarnGemini4Omissions(options, body);
        if (settings.IsGeminiApi)
        {
            GeminiRequest.AdaptForGeminiApi(body, settings.ProviderName);
        }

        return body;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(ChatClientMetadata) ? _metadata
        : serviceType == typeof(ModelTransportSupport) ? ModelTransportSupport.Complete
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }

    /// <summary>
    /// Sends the request with an explicit context cache: of a document (a part marked by the caller, from the second request on) or of the
    /// instructions (when enabled); if the cache was rejected or has expired, retries once without it.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithCacheAsync(
        JsonObject body, string model, string method, TimeSpan headersTimeout, CancellationToken cancellationToken)
    {
        // Copy for a retry without the cache, made only when some cache may be used (a large PDF is not copied needlessly;
        // Gemini 4 models do not accept explicit cachedContents, so they skip both the cloning and the /cachedContents call).
        var supportsCache = GeminiContextCache.SupportsExplicitCache(model);
        var document = supportsCache && GeminiContextCache.HasMarkers(body);
        JsonObject? original = null;
        if (supportsCache && (document || settings.CacheInstructionsAboveChars is not null))
        {
            original = (JsonObject)body.DeepClone();
            GeminiContextCache.StripMarkers(original);
        }

        var cacheName = document ? await _cache.ApplyDocumentAsync(model, body, cancellationToken).ConfigureAwait(false) : null;

        // A request with a document does not create a separate cache of the instructions alone: the second window will create a cache of the
        // instructions with the document, and the first one would stay unused and billed until the end of its lifetime.
        if (cacheName is null && supportsCache && !document && settings.CacheInstructionsAboveChars is not null)
        {
            cacheName = await _cache.ApplyAsync(model, body, cancellationToken).ConfigureAwait(false);
        }

        GeminiContextCache.StripMarkers(body);
        try
        {
            return await SendAsync(body.ToJsonString(), model, method, headersTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex) when (cacheName is not null && ex.Kind is LlmErrorKind.InvalidRequest
            && !string.Equals(ex.ProviderCode, LlmException.PrivateNetworkBlockedCode, StringComparison.Ordinal))
        {
            _cache.Invalidate(cacheName);
            return await SendAsync(original!.ToJsonString(), model, method, headersTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        string body, string model, string method, TimeSpan headersTimeout, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        var response = await SendRequestAsync(http, body, model, method, headersTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            string error;
            try
            {
                error = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (LlmException)
            {
                error = "";
            }

            throw GoogleErrors.FromHttp((int)response.StatusCode, response.Headers, error, settings.ProviderName, model);
        }
    }

    private async Task<HttpResponseMessage> SendRequestAsync(HttpClient http, string body, string model, string method, TimeSpan headersTimeout,
        CancellationToken cancellationToken)
    {
        var uri = settings.ModelUri(model, method);
        using var request = await settings.CreateRequestAsync(tokens, uri, body, cancellationToken).ConfigureAwait(false);
        var response = await ProviderHttp.SendAsync(http, request, headersTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!settings.UseApplicationTokens || !RejectsBearerToken(response))
            return response;

        try
        {
            // Vertex reports a rejected token. The application's token source may already have a renewed value.
            using var refreshed = await settings.CreateRequestAsync(tokens, uri, body, cancellationToken).ConfigureAwait(false);
            if (string.Equals(request.Headers.Authorization?.Parameter, refreshed.Headers.Authorization?.Parameter, StringComparison.Ordinal))
                return response;

            response.Dispose();
            return await ProviderHttp.SendAsync(http, refreshed, headersTimeout, settings.ProviderName, model, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static bool RejectsBearerToken(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.Unauthorized) return false;
        foreach (var challenge in response.Headers.WwwAuthenticate)
        {
            if (!string.Equals(challenge.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || challenge.Parameter is null)
                continue;
            foreach (Match parameter in BearerParameters().Matches(challenge.Parameter))
            {
                if (string.Equals(parameter.Groups["name"].Value, "error", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(parameter.Groups["value"].Value.Trim().Trim('"'), "invalid_token", StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    [GeneratedRegex("""(?:^|,)\s*(?<name>[\w-]+)\s*=\s*(?<value>"(?:[^"\\]|\\.)*"|[^,"]*)(?=\s*(?:,|$))""", RegexOptions.CultureInvariant)]
    private static partial Regex BearerParameters();

    /// <summary>
    /// The <c>gemini-4-*</c> family (currently carbon, argon and hydrogen on Vertex) gets a request without <c>temperature</c>/<c>topP</c>/<c>topK</c>
    /// and without explicit <c>cachedContents</c>. The rule works by prefix, because the Vertex model list does not say which parameters
    /// a model accepts. When the application set something that was omitted, a warning is logged once per model.
    /// </summary>
    private void WarnGemini4Omissions(ChatOptions? options, JsonObject body)
    {
        if (logger is null || options?.ModelId is not { } model || !GeminiRequest.IsGemini4(model))
        {
            return;
        }

        var omitted = new List<string>(4);
        if (options.Temperature is not null && body["generationConfig"]?["temperature"] is null)
        {
            omitted.Add("temperature");
        }

        if (options.TopP is not null && body["generationConfig"]?["topP"] is null)
        {
            omitted.Add("topP");
        }

        if (options.TopK is not null && body["generationConfig"]?["topK"] is null)
        {
            omitted.Add("topK");
        }

        if (settings.CacheInstructionsAboveChars is not null || GeminiContextCache.HasMarkers(body))
        {
            omitted.Add("cachedContents");
        }

        if (omitted.Count > 0 && _gemini4Warned.TryAdd(model, 0))
        {
            LogGemini4Omitted(logger, settings.ProviderName, model, string.Join(", ", omitted));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): gemini-4 family; omitting {Omitted} set by the application " +
        "(the model's default sampling and only the implicit prefix cache); to force a sampling parameter, use RawRepresentationFactory.")]
    private static partial void LogGemini4Omitted(ILogger logger, string provider, string model, string omitted);
}

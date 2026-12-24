using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Google video generation provider: Gemini Omni 1.2 Flash through the Interactions API (<c>interactions</c>, background work)
/// and Veo 3.1 through <c>predictLongRunning</c> / <c>fetchPredictOperation</c>. Also provides a free model metadata probe
/// for <c>ai.CheckAsync()</c>.
/// <para>
/// Starting is not idempotent: neither <c>predictLongRunning</c> nor the Interactions API accepts an idempotency key or a
/// <c>requestId</c> (Vertex and Gemini API documentation, as of November 2026). A start that may have been accepted (timeout
/// after sending, connection dropped during the response, gateway 502/504, unreadable 200 response) is therefore reported as
/// <see cref="VideoStartUncertainException"/>. Cancellation: the Interactions API has <c>POST …/interactions/{id}/cancel</c> (only for
/// background operations in progress); Veo operations cannot be canceled (Vertex has no <c>operations.cancel</c> for
/// <c>publishers/*/models/*/operations</c>, the Gemini API has only <c>get</c>/<c>list</c> for model operations).
/// </para>
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
internal sealed class GoogleVideoProvider(
    string providerName,
    VertexSettings settings,
    string? customEndpoint,
    string videoLocation,
    GoogleAccessTokens tokens,
    IHttpClientFactory httpClientFactory,
    long maxResponseBytes = GoogleVideoProvider.DefaultMaxResponseBytes) : IVideoProvider
{
    /// <summary>Default size limit for responses with clips (base64 in JSON): 512 MB, enough for 4 Veo 4K clips with a margin.</summary>
    public const long DefaultMaxResponseBytes = 512L * 1024 * 1024;

    public static GoogleVideoProvider Create(ProviderContext context, GoogleAccessTokens tokens, IHttpClientFactory httpClientFactory)
    {
        var isGeminiApi = string.Equals(context.Options.Type, GoogleProvider.GeminiApiType, StringComparison.OrdinalIgnoreCase);
        var settings = isGeminiApi ? VertexSettings.GeminiApi(context) : VertexSettings.From(context);
        var customEndpoint = context.Options.Endpoint is { Length: > 0 } ep ? ep.TrimEnd('/') : null;
        var configuredLocation = context.Setting("VideoLocation");
        var videoLocation = ResolveVideoLocation(configuredLocation, settings.Location);
        var maxMegabytes = context.Setting("VideoMaxResponseMegabytes", (int)(DefaultMaxResponseBytes / (1024 * 1024)));
        return new GoogleVideoProvider(
            context.Name, settings, customEndpoint, videoLocation, tokens, httpClientFactory, Math.Max(1L, maxMegabytes) * 1024L * 1024L);
    }

    internal static string ResolveVideoLocation(string? configuredVideoLocation, string providerLocation)
    {
        if (!string.IsNullOrWhiteSpace(configuredVideoLocation))
        {
            return configuredVideoLocation.Trim().ToLowerInvariant();
        }

        var normalized = providerLocation.Trim().ToLowerInvariant();
        return normalized switch
        {
            "" or "global" or "us" => "us-central1",
            "eu" => "europe-west4",
            _ => normalized,
        };
    }

    public Task<ProviderVideoState> StartAsync(ProviderVideoStartRequest request, CancellationToken cancellationToken) =>
        IsOmni(request.ModelId)
            ? StartOmniAsync(request, cancellationToken)
            : StartVeoAsync(request, cancellationToken);

    public Task<ProviderVideoState> GetAsync(string providerOperationId, string modelId, CancellationToken cancellationToken) =>
        IsOmni(modelId)
            ? GetOmniAsync(providerOperationId, modelId, cancellationToken)
            : GetVeoAsync(providerOperationId, modelId, cancellationToken);

    public async Task ProbeAsync(string modelId, CancellationToken cancellationToken)
    {
        Uri uri;
        if (settings.IsGeminiApi)
        {
            uri = new Uri(settings.ApiBase!, $"models/{Uri.EscapeDataString(modelId)}");
        }
        else
        {
            var host = customEndpoint ?? $"https://{(IsOmni(modelId) ? "aiplatform.googleapis.com" : GoogleProvider.VertexHost(videoLocation))}";
            uri = new Uri($"{host}/v1beta1/publishers/google/models/{Uri.EscapeDataString(modelId)}");
        }

        _ = await SendJsonAsync(HttpMethod.Get, uri, jsonBody: null, modelId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> CancelAsync(string providerOperationId, string modelId, CancellationToken cancellationToken)
    {
        if (!IsOmni(modelId))
        {
            return false;   // Veo: the provider does not offer operation cancellation
        }

        var baseUri = OmniInteractionsUri().ToString().TrimEnd('/');
        var uri = new Uri($"{baseUri}/{Uri.EscapeDataString(providerOperationId)}/cancel");
        _ = await SendJsonAsync(HttpMethod.Post, uri, "{}", modelId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal static string BuildOmniStartBody(ProviderVideoStartRequest request)
    {
        // Omni adds sound by default, and its documentation lists no parameters for sound or people, so the restrictions go into the prompt.
        var prompt = request.Prompt;
        if (request.Audio == false)
        {
            prompt += "\n\nSilent clip: no dialogue, no narration, no music, no sound effects.";
        }

        prompt += request.PersonGeneration?.Trim().ToLowerInvariant() switch
        {
            "dont_allow" or "disallow" => "\n\nDo not show any people, faces or silhouettes.",
            "allow_adult" => "\n\nIf people appear, show adults only, no children.",
            _ => "",
        };

        var content = new JsonArray();
        content.AddNode(new JsonObject
        {
            ["type"] = "text",
            ["text"] = prompt,
        });

        if (request.StartImage is { } image)
        {
            content.AddNode(new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(image.Data.Span),
                ["mime_type"] = ImageSizes.SniffMediaType(image.Data.Span) ?? image.MediaType?.Split(';')[0].Trim() ?? "image/png",
            });
        }

        var input = new JsonArray();
        input.AddNode(new JsonObject
        {
            ["type"] = "user_input",
            ["content"] = content,
        });

        var responseFormat = new JsonArray();
        responseFormat.AddNode(new JsonObject
        {
            ["type"] = "video",
            ["aspect_ratio"] = request.AspectRatio,
            ["resolution"] = request.Resolution,
            ["duration"] = $"{request.DurationSeconds}s",
        });

        var body = new JsonObject
        {
            ["model"] = request.ModelId,
            ["background"] = true,
            ["store"] = true,
            ["input"] = input,
            ["response_format"] = responseFormat,
            ["generation_config"] = new JsonObject
            {
                ["video_config"] = new JsonObject
                {
                    ["task"] = request.StartImage is null ? "text_to_video" : "image_to_video",
                },
            },
        };
        return body.ToJsonString();
    }

    internal static string BuildVeoStartBody(ProviderVideoStartRequest request, bool isGeminiApi = false)
    {
        var instance = new JsonObject
        {
            ["prompt"] = request.Prompt,
        };
        if (request.StartImage is { } image)
        {
            instance["image"] = new JsonObject
            {
                ["bytesBase64Encoded"] = Convert.ToBase64String(image.Data.Span),
                ["mimeType"] = ImageSizes.SniffMediaType(image.Data.Span) ?? image.MediaType?.Split(';')[0].Trim() ?? "image/png",
            };
        }

        var instances = new JsonArray();
        instances.AddNode(instance);

        var parameters = new JsonObject
        {
            ["sampleCount"] = Math.Clamp(request.Count, 1, 4),
            ["aspectRatio"] = request.AspectRatio,
            ["resolution"] = request.Resolution,
            ["durationSeconds"] = request.DurationSeconds,
        };
        if (request.Audio is { } audio && !isGeminiApi)   // the Gemini API refuses this field; its clips always have sound
        {
            parameters["generateAudio"] = audio;
        }

        if (!string.IsNullOrWhiteSpace(request.NegativePrompt))
        {
            parameters["negativePrompt"] = request.NegativePrompt;
        }

        if (!string.IsNullOrWhiteSpace(request.PersonGeneration))
        {
            var persons = request.PersonGeneration.Trim();
            parameters["personGeneration"] = isGeminiApi && string.Equals(persons, "disallow", StringComparison.OrdinalIgnoreCase) ? "dont_allow"
                : !isGeminiApi && string.Equals(persons, "dont_allow", StringComparison.OrdinalIgnoreCase) ? "disallow"
                : persons;
        }

        if (request.Seed is { } seed)
        {
            parameters["seed"] = seed;
        }

        var body = new JsonObject
        {
            ["instances"] = instances,
            ["parameters"] = parameters,
        };
        return body.ToJsonString();
    }

    internal static ProviderVideoState ParseOmniState(JsonNode root, string provider, string modelId, string? fallbackId = null)
    {
        var id = (string?)root["id"] ?? fallbackId
            ?? throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({modelId}): Interactions API response without an operation identifier.", provider, modelId);
        var statusText = ((string?)root["status"])?.Trim().ToLowerInvariant();
        if (statusText is "queued")
        {
            return new ProviderVideoState(id, VideoOperationStatus.Queued);
        }

        if (statusText is "in_progress" or "running" or "processing")
        {
            return new ProviderVideoState(id, VideoOperationStatus.InProgress);
        }

        // Every finished interaction can report usage, also one that failed.
        var usage = ParseOmniUsage(root["usage"]);
        if (statusText != "completed")
        {
            var errMsg = (string?)root["error"]?["message"] ?? $"Interactions API finished with status \"{statusText ?? "(none)"}\".";
            var errKind = statusText is "cancelled" ? LlmErrorKind.Unavailable
                : errMsg.Contains("safety", StringComparison.OrdinalIgnoreCase) || errMsg.Contains("filtered", StringComparison.OrdinalIgnoreCase)
                    ? LlmErrorKind.ContentFiltered
                : LlmErrorKind.ServerError;
            return new ProviderVideoState(
                id,
                VideoOperationStatus.Failed,
                Usage: usage,
                Error: new LlmException(errKind, $"{provider} ({modelId}): {errMsg}", provider, modelId));
        }

        var clips = new List<ProviderVideoClip>();
        LlmException? corrupted = null;
        foreach (var step in root["steps"]?.AsArray() ?? [])
        {
            foreach (var item in step?["content"]?.AsArray() ?? [])
            {
                if (!string.Equals((string?)item?["type"], "video", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if ((string?)item?["data"] is { Length: > 0 } base64)
                {
                    var mime = (string?)item?["mime_type"] ?? "video/mp4";
                    try
                    {
                        clips.Add(new ProviderVideoClip(DecodeBase64(base64, provider, modelId), mime));
                    }
                    catch (LlmException ex) when (usage is not null)
                    {
                        corrupted ??= ex;   // the reported usage is charged also when no clip can be read
                    }
                }
            }
        }

        if (clips.Count == 0)
        {
            return new ProviderVideoState(
                id,
                VideoOperationStatus.Failed,
                Usage: usage,
                Error: corrupted ?? new LlmException(LlmErrorKind.ContentFiltered, $"{provider} ({modelId}): the interaction finished without a video clip.", provider, modelId));
        }

        return new ProviderVideoState(id, VideoOperationStatus.Completed, Clips: clips, Usage: usage);
    }

    internal static UsageDetails? ParseOmniUsage(JsonNode? usageNode)
    {
        if (usageNode is not JsonObject usage)
        {
            return null;
        }

        var totalInput = (long?)usage["total_input_tokens"] ?? 0L;
        var totalOutput = (long?)usage["total_output_tokens"] ?? 0L;
        var thoughtTokens = (long?)usage["total_thought_tokens"] ?? 0L;
        var totalTokens = (long?)usage["total_tokens"] ?? (totalInput + totalOutput + thoughtTokens);

        var textInput = SumModality(usage["input_tokens_by_modality"], "text");
        var imageInput = SumModality(usage["input_tokens_by_modality"], "image");
        var audioInput = SumModality(usage["input_tokens_by_modality"], "audio");
        var videoOutput = SumModality(usage["output_tokens_by_modality"], "video");
        var audioOutput = SumModality(usage["output_tokens_by_modality"], "audio");

        var details = new UsageDetails
        {
            InputTokenCount = totalInput,
            InputTextTokenCount = textInput > 0 ? textInput : Math.Max(0L, totalInput - imageInput - audioInput),
            InputAudioTokenCount = audioInput > 0 ? audioInput : null,
            OutputTokenCount = totalOutput + thoughtTokens,
            ReasoningTokenCount = thoughtTokens > 0 ? thoughtTokens : null,
            OutputAudioTokenCount = audioOutput > 0 ? audioOutput : null,
            TotalTokenCount = totalTokens,
            AdditionalCounts = [],
        };

        if (imageInput > 0)
        {
            details.AdditionalCounts[ZiarnoKeys.ImageInputTokens] = imageInput;
        }

        if (videoOutput > 0)
        {
            details.AdditionalCounts[ZiarnoKeys.VideoOutputTokens] = videoOutput;
        }

        return details;
    }

    internal static ProviderVideoState ParseVeoState(
        JsonNode root, string provider, string modelId, string? fallbackId = null, IReadOnlyList<ProviderVideoClip>? downloaded = null)
    {
        var name = (string?)root["name"] ?? fallbackId
            ?? throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({modelId}): Veo operation response without the name field.", provider, modelId);
        var done = (bool?)root["done"] ?? false;
        if (!done)
        {
            return new ProviderVideoState(name, VideoOperationStatus.InProgress);
        }

        if (root["error"] is JsonObject errObj)
        {
            // google.rpc.Status — a gRPC code, not an HTTP status.
            return new ProviderVideoState(
                name,
                VideoOperationStatus.Failed,
                Error: GoogleErrors.FromOperationStatus(errObj, provider, modelId));
        }

        var response = root["response"]?["generateVideoResponse"] ?? root["response"];   // the Gemini API wraps the same fields
        var filtered = (int?)response?["raiMediaFilteredCount"] ?? 0;
        List<ProviderVideoClip> clips = [.. downloaded ?? []];
        foreach (var item in response?["videos"]?.AsArray() ?? [])
        {
            if ((string?)item?["bytesBase64Encoded"] is { Length: > 0 } base64)
            {
                var mime = (string?)item?["mimeType"] ?? "video/mp4";
                clips.Add(new ProviderVideoClip(DecodeBase64(base64, provider, modelId), mime));
            }
        }

        if (clips.Count == 0)
        {
            var reasons = response?["raiMediaFilteredReasons"]?.ToJsonString() ?? "";
            var kind = filtered > 0 ? LlmErrorKind.ContentFiltered : LlmErrorKind.ServerError;
            return new ProviderVideoState(
                name,
                VideoOperationStatus.Failed,
                FilteredCount: filtered,
                Error: new LlmException(
                    kind,
                    filtered > 0
                        ? $"{provider} ({modelId}): video rejected by the safety filter ({filtered}) {reasons}".Trim()
                        : $"{provider} ({modelId}): Veo operation response without video bytes (check the resolution or permissions).",
                    provider,
                    modelId));
        }

        return new ProviderVideoState(name, VideoOperationStatus.Completed, Clips: clips, FilteredCount: filtered);
    }

    private async Task<ProviderVideoState> StartOmniAsync(ProviderVideoStartRequest request, CancellationToken cancellationToken)
    {
        var uri = OmniInteractionsUri();
        var node = await SendJsonAsync(HttpMethod.Post, uri, BuildOmniStartBody(request), request.ModelId, cancellationToken, start: true)
            .ConfigureAwait(false);
        return ParseStarted(() => ParseOmniState(node, providerName, request.ModelId));
    }

    /// <summary>A 200 response to a start without an operation identifier: the provider may have accepted it, but the handle is unknown.</summary>
    private static ProviderVideoState ParseStarted(Func<ProviderVideoState> parse)
    {
        try
        {
            return parse();
        }
        catch (LlmException ex)
        {
            throw new VideoStartUncertainException(ex);
        }
    }

    private async Task<ProviderVideoState> GetOmniAsync(string providerOperationId, string modelId, CancellationToken cancellationToken)
    {
        var baseUri = OmniInteractionsUri().ToString().TrimEnd('/');
        var uri = new Uri($"{baseUri}/{Uri.EscapeDataString(providerOperationId)}");
        var node = await SendJsonAsync(HttpMethod.Get, uri, jsonBody: null, modelId, cancellationToken).ConfigureAwait(false);
        return ParseOmniState(node, providerName, modelId, providerOperationId);
    }

    private async Task<ProviderVideoState> StartVeoAsync(ProviderVideoStartRequest request, CancellationToken cancellationToken)
    {
        if (settings.IsGeminiApi && request.Audio == false)
        {
            throw new LlmException(LlmErrorKind.InvalidRequest,
                $"{providerName} ({request.ModelId}): the Gemini API makes Veo clips only with sound — use Vertex, or do not set Audio to false.", providerName, request.ModelId);
        }

        var uri = new Uri($"{VeoModelBaseUri(request.ModelId)}:predictLongRunning");
        var node = await SendJsonAsync(HttpMethod.Post, uri, BuildVeoStartBody(request, settings.IsGeminiApi), request.ModelId, cancellationToken, start: true)
            .ConfigureAwait(false);
        return ParseStarted(() => settings.IsGeminiApi && (string?)node["name"] is { } name && Samples(node).Count > 0
            ? new ProviderVideoState(name, VideoOperationStatus.InProgress)   // finished at once; the first check downloads the clips
            : ParseVeoState(node, providerName, request.ModelId));
    }

    private async Task<ProviderVideoState> GetVeoAsync(string providerOperationId, string modelId, CancellationToken cancellationToken)
    {
        if (settings.IsGeminiApi && !providerOperationId.StartsWith("projects/", StringComparison.Ordinal))
        {
            var getUri = OwnAddress(providerOperationId.TrimStart('/'), modelId, clip: false);
            var getNode = await SendJsonAsync(HttpMethod.Get, getUri, jsonBody: null, modelId, cancellationToken).ConfigureAwait(false);
            var clips = await DownloadClipsAsync(getNode, modelId, cancellationToken).ConfigureAwait(false);
            return ParseVeoState(getNode, providerName, modelId, providerOperationId, clips);
        }

        var fetchUri = new Uri($"{VeoModelBaseUri(modelId)}:fetchPredictOperation");
        var fetchBody = new JsonObject { ["operationName"] = providerOperationId }.ToJsonString();
        var node = await SendJsonAsync(HttpMethod.Post, fetchUri, fetchBody, modelId, cancellationToken).ConfigureAwait(false);
        return ParseVeoState(node, providerName, modelId, providerOperationId);
    }

    private static JsonArray Samples(JsonNode operation) => operation["response"]?["generateVideoResponse"]?["generatedSamples"] as JsonArray ?? [];

    /// <summary>The Gemini API gives the address of each clip instead of its bytes; reading it takes the same key.</summary>
    private async Task<List<ProviderVideoClip>> DownloadClipsAsync(JsonNode operation, string modelId, CancellationToken cancellationToken)
    {
        var clips = new List<ProviderVideoClip>();
        foreach (var sample in Samples(operation))
        {
            if ((string?)sample?["video"]?["uri"] is not { Length: > 0 } address)
            {
                continue;
            }

            var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(providerName));
            http.Timeout = Timeout.InfiniteTimeSpan;
            using var request = new HttpRequestMessage(HttpMethod.Get, OwnAddress(address, modelId, clip: true));
            request.Headers.Add("x-goog-api-key", settings.ApiKey);
            using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, providerName, modelId, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location
                && new Uri(request.RequestUri!, location) is { Scheme: "https" } storage
                && httpClientFactory is IHttpMessageHandlerFactory handlers)
            {
                // Google may hand the file over to its storage. The address there already contains the permission, so the key stays here, and so do
                // the headers and the handlers that the application gave to the client of the provider (a gateway may take its own key from them).
                // What remains is the connection itself, with its proxy, certificates and private network rules.
                response.Dispose();   // releases its connection, which may be the only one allowed to this address
                var chain = handlers.CreateHandler(ProviderContext.HttpClientNameFor(providerName));
                using var plain = new HttpClient(ConnectionOf(chain), disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
                using var redirected = new HttpRequestMessage(HttpMethod.Get, storage);
                using var stored = await ProviderHttp.SendAsync(plain, redirected, settings.RequestTimeout, providerName, modelId, cancellationToken).ConfigureAwait(false);
                clips.Add(await ReadClipAsync(stored, modelId, cancellationToken).ConfigureAwait(false));
                GC.KeepAlive(chain);   // the factory closes the connection when nobody holds the chain any more
                continue;
            }

            clips.Add(await ReadClipAsync(response, modelId, cancellationToken).ConfigureAwait(false));
        }

        return clips;
    }

    /// <summary>The handler that opens connections, at the end of the chain that the application may have extended.</summary>
    internal static HttpMessageHandler ConnectionOf(HttpMessageHandler chain)
    {
        while (chain is DelegatingHandler { InnerHandler: { } inner })
        {
            chain = inner;
        }

        return chain;
    }

    private async Task<ProviderVideoClip> ReadClipAsync(HttpResponseMessage response, string modelId, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var error = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, providerName, modelId, cancellationToken).ConfigureAwait(false);
            throw GoogleErrors.FromHttp((int)response.StatusCode, response.Headers, error, providerName, modelId);
        }

        return new ProviderVideoClip(
            await ReadLimitedAsync(response, modelId, cancellationToken).ConfigureAwait(false), response.Content.Headers.ContentType?.MediaType ?? "video/mp4");
    }

    /// <summary>The key goes only to the provider: neither an operation identifier from a forged handle nor a clip address may send it to another server.</summary>
    private Uri OwnAddress(string address, string modelId, bool clip)
    {
        // Files can have another path on the same server (Google: /download/v1beta/…), an operation cannot.
        if (Uri.TryCreate(settings.ApiBase!, address, out var uri)
            && (settings.ApiBase!.IsBaseOf(uri)
                || (clip && Uri.Compare(settings.ApiBase!, uri, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0)))
        {
            return uri;
        }

        throw new LlmException(LlmErrorKind.InvalidRequest, $"{providerName} ({modelId}): the address of the video is outside the configured provider.", providerName, modelId);
    }

    private Uri OmniInteractionsUri()
    {
        if (settings.IsGeminiApi)
        {
            return new Uri(settings.ApiBase!, "interactions");
        }

        var host = customEndpoint ?? "https://aiplatform.googleapis.com";
        return new Uri($"{host}/v1beta1/projects/{Uri.EscapeDataString(settings.ProjectId)}/locations/global/interactions");
    }

    private string VeoModelBaseUri(string modelId)
    {
        if (settings.IsGeminiApi)
        {
            return new Uri(settings.ApiBase!, $"models/{Uri.EscapeDataString(modelId)}").ToString();
        }

        var host = customEndpoint ?? $"https://{GoogleProvider.VertexHost(videoLocation)}";
        return $"{host}/v1/projects/{Uri.EscapeDataString(settings.ProjectId)}/locations/{Uri.EscapeDataString(videoLocation)}/publishers/google/models/{Uri.EscapeDataString(modelId)}";
    }

    /// <summary>
    /// JSON request with the response read limited to <c>maxResponseBytes</c>. On start (<paramref name="start"/>), errors after which it is
    /// unknown whether the provider accepted the request are reported as <see cref="VideoStartUncertainException"/>; a plain
    /// <see cref="LlmException"/> then means "certainly not accepted" (an error response, or no connection before sending).
    /// </summary>
    private async Task<JsonNode> SendJsonAsync(
        HttpMethod method, Uri uri, string? jsonBody, string modelId, CancellationToken cancellationToken, bool start = false)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        if (settings.IsGeminiApi)
        {
            request.Headers.Add("x-goog-api-key", settings.ApiKey);
        }
        else
        {
            var token = await tokens.GetTokenAsync(settings, cancellationToken).ConfigureAwait(false);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("X-Goog-User-Project", settings.ProjectId);
        }

        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(providerName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        HttpResponseMessage response;
        try
        {
            response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, providerName, modelId, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex) when (start && !FailedBeforeSending(ex))
        {
            throw new VideoStartUncertainException(ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;

            // A 502/504 gateway may have forwarded the start and not received a response, so it is unknown whether it was accepted.
            // Nor is it known what a server that redirects has done with the request.
            var uncertainStatus = start && status is 502 or 504 or (>= 300 and < 400);
            if (!response.IsSuccessStatusCode)
            {
                // The shared reader also keeps the address of a redirect, which may hold a signature, out of the message.
                var details = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, providerName, modelId, cancellationToken).ConfigureAwait(false);
                var error = GoogleErrors.FromHttp(status, response.Headers, details, providerName, modelId);
                throw uncertainStatus ? new VideoStartUncertainException(error) : error;
            }

            byte[] payload;
            try
            {
                payload = await ReadLimitedAsync(response, modelId, cancellationToken).ConfigureAwait(false);
            }
            catch (LlmException ex) when (start)
            {
                throw new VideoStartUncertainException(ex);
            }

            try
            {
                return JsonNode.Parse(payload)
                    ?? throw new LlmException(LlmErrorKind.ServerError, $"{providerName} ({modelId}): empty JSON response.", providerName, modelId);
            }
            catch (JsonException ex)
            {
                var error = ProviderHttp.InvalidJson("the video response", payload.Length, ex, providerName, modelId);
                throw start ? new VideoStartUncertainException(error) : error;
            }
            catch (LlmException ex) when (start)
            {
                throw new VideoStartUncertainException(ex);
            }
        }
    }

    /// <summary>
    /// A connection error that certainly happened before the request was sent (host name, connecting, TLS), so the start
    /// certainly did not reach the provider. A timeout or a drop during the exchange is ambiguous.
    /// </summary>
    internal static bool FailedBeforeSending(LlmException error)
    {
        if (error.Kind == LlmErrorKind.BudgetExceeded
            && string.Equals(error.ProviderCode, LlmException.TransportAttemptLimitCode, StringComparison.Ordinal))
        {
            return true;
        }

        if (error.Kind != LlmErrorKind.Unavailable || error.StatusCode is not null)
        {
            return false;
        }

        for (var inner = error.InnerException; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError }:
                    return true;
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.HostUnreachable or SocketError.NetworkUnreachable }:
                    return true;
            }
        }

        return false;
    }

    /// <summary>Reads the body with a size limit, so that a base64 clip cannot take an arbitrary amount of memory.</summary>
    private async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, string modelId, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > maxResponseBytes)
        {
            throw TooLarge(modelId, declared);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(settings.RequestTimeout);
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var buffer = new MemoryStream();
                var chunk = new byte[81_920];
                int read;
                while ((read = await stream.ReadAsync(chunk, limit.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > maxResponseBytes)
                    {
                        throw TooLarge(modelId, null);
                    }

                    buffer.Write(chunk, 0, read);
                }

                return buffer.ToArray();
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(
                LlmErrorKind.Timeout,
                $"{providerName}: the response body did not arrive within {settings.RequestTimeout.TotalSeconds:0} s ({modelId}).",
                providerName,
                modelId,
                innerException: ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException($"{providerName}: reading the response was canceled.", ex, cancellationToken);
            }

            throw new LlmException(
                LlmErrorKind.Unavailable,
                $"{providerName}: connection dropped while receiving the response ({ex.Message}).",
                providerName,
                modelId,
                innerException: ex);
        }
    }

    private LlmException TooLarge(string modelId, long? declared) =>
        new(
            LlmErrorKind.InvalidRequest,
            $"{providerName} ({modelId}): the response with the video clip exceeds the limit of {maxResponseBytes / (1024 * 1024)} MB" +
            $"{(declared is { } size ? $" ({size / (1024 * 1024)} MB)" : "")} — increase the provider's Settings:VideoMaxResponseMegabytes " +
            "or request fewer clips or a lower resolution.",
            providerName,
            modelId);

    private static byte[] DecodeBase64(string base64, string provider, string modelId)
    {
        try
        {
            return Convert.FromBase64String(base64);
        }
        catch (FormatException ex)
        {
            throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({modelId}): corrupted base64 video data.", provider, modelId, innerException: ex);
        }
    }

    private static long SumModality(JsonNode? list, string modality) =>
        list?.AsArray()
            .Where(n => string.Equals((string?)n?["modality"], modality, StringComparison.OrdinalIgnoreCase))
            .Sum(n => (long?)n?["tokens"] ?? 0L) ?? 0L;

    private static bool IsOmni(string modelId) => modelId.Contains("omni", StringComparison.OrdinalIgnoreCase);
}

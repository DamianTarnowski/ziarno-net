using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Batch;
using Ziarno.Providers;

namespace Ziarno.Anthropic;

/// <summary>
/// Message Batches API: <c>POST /v1/messages/batches</c> with <c>requests[]</c> (<c>custom_id</c> + <c>params</c>), status from
/// <c>GET /v1/messages/batches/{id}</c>, JSONL results from <c>…/results</c>, cancellation through <c>…/cancel</c>. <c>params</c> is the
/// body of an ordinary call (<see cref="AnthropicRequest.Build"/>) without streaming and without the server-side fallback (batches reject
/// <c>stream</c> and <c>fallbacks</c>); a <c>succeeded</c> result goes through the same parser as a chat response.
/// On <c>net11.0</c> the JSONL results are read as a stream with the native <c>topLevelValues: true</c> option of <see cref="JsonSerializer"/>.
/// </summary>
internal sealed class AnthropicBatchProvider(AnthropicSettings settings, IHttpClientFactory httpClientFactory, IChatClient chatClient) : IBatchProvider
{
    /// <summary>Batch body limit (256 MB).</summary>
    internal const long MaxBodyBytes = 256L * 1024 * 1024;

    public int MaxRequests => 100_000;

    /// <summary>One batch request: <c>params</c> as in an ordinary non-streaming call, without <c>fallbacks</c> and without <c>speed</c>.</summary>
    internal static JsonObject Request(ProviderBatchRequest request, AnthropicSettings settings, IChatClient? client) => new()
    {
        ["custom_id"] = request.CustomId,
        ["params"] = AnthropicRequest.Build(request.Messages, request.Options, settings, stream: false, useFallback: false, client, allowSpeed: false),
    };

    public async Task<ProviderBatch> SubmitAsync(string modelId, IReadOnlyList<ProviderBatchRequest> requests, string task, CancellationToken cancellationToken)
    {
        using var payloadStream = new BoundedBatchStream(
            MaxBodyBytes,
            totalBytes => new LlmException(
                LlmErrorKind.ContextTooLong,
                $"{settings.ProviderName} ({modelId}): the batch is {totalBytes / (1024 * 1024)} MB, the limit is 256 MB; split it.",
                settings.ProviderName,
                modelId));

        using (var writer = new Utf8JsonWriter(payloadStream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("requests");
            foreach (var request in requests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Request(request, settings, chatClient).WriteTo(writer);
                writer.Flush();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var content = new ByteArrayContent(payloadStream.GetBuffer(), 0, checked((int)payloadStream.Length));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return Parse(await SendJsonAsync(HttpMethod.Post, Batches(), content, modelId, cancellationToken).ConfigureAwait(false));
    }

    public async Task<ProviderBatch> GetAsync(string batchId, string modelId, CancellationToken cancellationToken) =>
        Parse(await SendJsonAsync(HttpMethod.Get, Batches(batchId), null, modelId, cancellationToken).ConfigureAwait(false));

    public async Task<ProviderBatch> CancelAsync(string batchId, string modelId, CancellationToken cancellationToken) =>
        Parse(await SendJsonAsync(HttpMethod.Post, Batches(batchId, "/cancel"), null, modelId, cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<ProviderBatchResult>> GetResultsAsync(ProviderBatch batch, string modelId, CancellationToken cancellationToken)
    {
        // The address comes from the configuration (Endpoint), not from results_url in the response: the path is the same
        // (/v1/messages/batches/{id}/results), and the API key is never sent to an address given in a response body (an intermediary, another
        // host). Results are read as a stream on both target frameworks, without the 64 MiB limit.
        var uri = Batches(batch.Id, "/results");
        return await ReadJsonlResultsStreamAsync(uri, modelId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Batch object → unified status. Anthropic reports <c>ended</c> for every ending: after cancellation (<c>cancel_initiated_at</c>) it maps
    /// to <see cref="BatchStatus.Cancelled"/>, with expired requests to <see cref="BatchStatus.Expired"/>, otherwise to
    /// <see cref="BatchStatus.Completed"/>.
    /// </summary>
    internal static ProviderBatch Parse(JsonNode root)
    {
        var counts = root["request_counts"];
        int Count(string name) => (int)AnthropicParser.Long(counts?[name]);
        var (processing, succeeded, errored, canceled, expired) =
            (Count("processing"), Count("succeeded"), Count("errored"), Count("canceled"), Count("expired"));
        var cancelInitiated = AnthropicParser.Str(root["cancel_initiated_at"]) is not null;
        var status = AnthropicParser.Str(root["processing_status"]) switch
        {
            "in_progress" => BatchStatus.InProgress,
            "canceling" => BatchStatus.Cancelling,
            "ended" when cancelInitiated => BatchStatus.Cancelled,
            "ended" when expired > 0 => BatchStatus.Expired,
            "ended" => BatchStatus.Completed,
            var other => throw new LlmException(LlmErrorKind.ServerError, $"Message Batches API: unknown batch status \"{other}\"."),
        };
        return new ProviderBatch(
            AnthropicParser.Str(root["id"]) ?? throw new LlmException(LlmErrorKind.ServerError, "Message Batches API: batch without an identifier."),
            status,
            new BatchCounts(processing + succeeded + errored + canceled + expired, succeeded, errored + canceled + expired, processing))
        {
            CreatedAt = Time(root["created_at"]),
            EndedAt = Time(root["ended_at"]),
            ExpiresAt = Time(root["expires_at"]),
        };
    }

    /// <summary>
    /// Result lines: <c>succeeded</c> → response from the chat parser (an ending that is an error, such as a truncated tool call, becomes a
    /// request error); <c>errored</c> → error with the type reported by the API (not charged); <c>canceled</c> and <c>expired</c> are not charged.
    /// </summary>
    internal static IEnumerable<ProviderBatchResult> ParseResults(string jsonl, string provider, string model)
    {
        foreach (var line in jsonl.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            yield return ParseResultLine(document.RootElement, provider, model);
        }
    }

    /// <summary>One line of the results. A line that cannot be read is a failed item, so it does not take the other paid results away.</summary>
    private static ProviderBatchResult ParseResultLine(JsonElement line, string provider, string model)
    {
        try
        {
            return ProviderHttp.ParseJson(line.GetRawText(), provider, model, root => ParseResultElement(root, provider, model));
        }
        catch (LlmException ex) when (Str(line, "custom_id") is { Length: > 0 } id)
        {
            return new ProviderBatchResult(id, BatchItemOutcome.Failed, null, ex) { Chargeability = BatchChargeability.PotentiallyBillable };
        }
    }

    internal static ProviderBatchResult ParseResultElement(JsonElement root, string provider, string model)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): a Message Batches API result line is not a JSON object.", provider, model);
        }

        var id = Str(root, "custom_id") ?? "";
        var result = root.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object ? res : default;
        var resultType = Str(result, "type");
        switch (resultType)
        {
            case "succeeded" when result.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object:
                AnthropicSegment? segment = null;
                try
                {
                    segment = AnthropicSegment.FromMessage(message, provider, model);
                    var parsed = AnthropicChatClient.BuildResponse([segment], provider, model);
                    ProviderBatchUsage.MarkRawMetrics(parsed, message, anthropic: true);
                    return new ProviderBatchResult(id, BatchItemOutcome.Succeeded, parsed, null)
                    {
                        Chargeability = BatchChargeability.PotentiallyBillable,
                    };
                }
                catch (LlmException ex)
                {
                    // An answer that cannot be used (for example cut off in a tool call) was generated and is charged for.
                    return new ProviderBatchResult(id, BatchItemOutcome.Failed, null, BilledUsage.Attach(ex, segment is null ? null : AnthropicChatClient.SegmentUsage(segment)))
                    {
                        Chargeability = BatchChargeability.PotentiallyBillable,
                    };
                }

            case "canceled":
                return new ProviderBatchResult(
                    id, BatchItemOutcome.Cancelled, null,
                    new LlmException(LlmErrorKind.Unknown, $"{provider} ({model}): the batch was cancelled before the request was processed.", provider, model, providerCode: "canceled"))
                {
                    Chargeability = BatchChargeability.NotChargeable,
                };

            case "expired":
                return new ProviderBatchResult(
                    id, BatchItemOutcome.Expired, null,
                    new LlmException(LlmErrorKind.Timeout, $"{provider} ({model}): the request expired before it was processed (24-hour batch window).", provider, model, providerCode: "expired"))
                {
                    Chargeability = BatchChargeability.NotChargeable,
                };

            default:
                // errored: {"type":"error","error":{"type":"invalid_request_error","message":…}}, or the error object alone.
                var error = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object
                    ? err
                    : default;
                var inner = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object
                    ? nested
                    : error;
                var errorType = Str(inner, "type");
                return new ProviderBatchResult(
                    id, BatchItemOutcome.Failed, null,
                    AnthropicErrors.FromBatchError(errorType, Str(inner, "message"), provider, model))
                {
                    Chargeability = resultType switch
                    {
                        "errored" when !string.IsNullOrWhiteSpace(errorType) => BatchChargeability.NotChargeable,
                        "succeeded" => BatchChargeability.PotentiallyBillable,
                        _ => BatchChargeability.Unknown,
                    },
                };
        }
    }

    private async Task<List<ProviderBatchResult>> ReadJsonlResultsStreamAsync(Uri uri, string model, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = settings.CreateRequest(HttpMethod.Get, uri, null);
        using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string errorBody;
            try
            {
                errorBody = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
            }
            catch (LlmException)
            {
                errorBody = "";
            }

            throw AnthropicErrors.FromHttp((int)response.StatusCode, response.Headers, errorBody, settings.ProviderName, model);
        }

        var results = new List<ProviderBatchResult>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(settings.RequestTimeout);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
#if NET11_0_OR_GREATER
            await foreach (var element in JsonSerializer.DeserializeAsyncEnumerable(
                stream,
                AnthropicBatchJsonContext.Default.JsonElement,
                topLevelValues: true,
                limit.Token).ConfigureAwait(false))
            {
                results.Add(ParseResultLine(element, settings.ProviderName, model));
            }
#else
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024, leaveOpen: true);
            while (await reader.ReadLineAsync(limit.Token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                using var document = JsonDocument.Parse(line);
                results.Add(ParseResultLine(document.RootElement, settings.ProviderName, model));
            }
#endif
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("a line of the Message Batches API results", null, ex, settings.ProviderName, model);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(
                LlmErrorKind.Timeout,
                $"{settings.ProviderName}: the response body did not arrive within {settings.RequestTimeout.TotalSeconds:0} s ({model}).",
                settings.ProviderName,
                model,
                innerException: ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException($"{settings.ProviderName}: reading the response was cancelled.", ex, cancellationToken);
            }

            if (limit.IsCancellationRequested)
            {
                throw new LlmException(
                    LlmErrorKind.Timeout,
                    $"{settings.ProviderName}: the response body did not arrive within {settings.RequestTimeout.TotalSeconds:0} s ({model}).",
                    settings.ProviderName,
                    model,
                    innerException: ex);
            }

            throw new LlmException(
                LlmErrorKind.Unavailable,
                $"{settings.ProviderName}: the connection was lost while receiving the response ({ex.Message}).",
                settings.ProviderName,
                model,
                innerException: ex);
        }

        return results;
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private Uri Batches(string? id = null, string suffix = "") =>
        new(settings.BaseUri, "v1/messages/batches" + (id is null ? "" : "/" + Uri.EscapeDataString(id)) + suffix);

    private static DateTimeOffset? Time(JsonNode? node) =>
        AnthropicParser.Str(node) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value) ? value : null;

    private async Task<JsonNode> SendJsonAsync(HttpMethod method, Uri uri, HttpContent? content, string model, CancellationToken cancellationToken)
    {
        var payload = await SendStringAsync(method, uri, content, model, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(payload) ?? throw new JsonException("empty response");
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("the Message Batches API response", payload.Length, ex, settings.ProviderName, model);
        }
    }

    private async Task<string> SendStringAsync(HttpMethod method, Uri uri, HttpContent? content, string model, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = settings.CreateRequest(method, uri, content);
        using var response = await ProviderHttp.SendAsync(http, request, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        string body;
        try
        {
            body = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException) when (!response.IsSuccessStatusCode)
        {
            body = "";
        }

        if (!response.IsSuccessStatusCode)
        {
            throw AnthropicErrors.FromHttp((int)response.StatusCode, response.Headers, body, settings.ProviderName, model);
        }

        return body;
    }

    private sealed class BoundedBatchStream(long maxBytes, Func<long, Exception> onOverflow) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Position + count > maxBytes)
            {
                throw onOverflow(Position + count);
            }

            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Position + buffer.Length > maxBytes)
            {
                throw onOverflow(Position + buffer.Length);
            }

            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            if (Position + 1 > maxBytes)
            {
                throw onOverflow(Position + 1);
            }

            base.WriteByte(value);
        }
    }
}

#if NET11_0_OR_GREATER
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class AnthropicBatchJsonContext : JsonSerializerContext;
#endif

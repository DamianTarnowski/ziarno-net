using System.Buffers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Batch;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// OpenAI Batch API: a JSONL file with <c>{"custom_id","method":"POST","url":"/v1/responses","body"}</c> lines uploaded through the
/// Files API (<c>purpose: batch</c>), a batch created with <c>POST /v1/batches</c> and a 24 h window, state from
/// <c>GET /v1/batches/{id}</c>, and results from the <c>output_file_id</c> file (responses, including HTTP errors of individual
/// requests) and the <c>error_file_id</c> file (expired, cancelled, rejected). The body of a line is exactly the body of a regular
/// call (<see cref="ResponsesRequest.Build"/> without streaming), and a result line goes through the same parser as a chat
/// response (<see cref="ResponsesParser.Parse"/>). On <c>net11.0</c> JSONL is written and read as a stream through the native
/// <c>topLevelValues: true</c> of <see cref="JsonSerializer"/>.
/// </summary>
internal sealed class OpenAIBatchProvider(OpenAISettings settings, IHttpClientFactory httpClientFactory, IChatClient chatClient) : IBatchProvider
{
    /// <summary>Batch API input file limit (200 MB).</summary>
    internal const long MaxFileBytes = 200L * 1024 * 1024;

    private const string Endpoint = "/v1/responses";

    public int MaxRequests => 50_000;

    /// <summary>JSONL line of the batch; the body is the same as in a regular non-streaming call.</summary>
    internal static JsonObject Line(ProviderBatchRequest request, OpenAISettings settings, IChatClient? client) => new()
    {
        ["custom_id"] = request.CustomId,
        ["method"] = "POST",
        ["url"] = Endpoint,
        ["body"] = ResponsesRequest.Build(request.Messages, request.Options, settings, stream: false, client),
    };

    /// <summary>
    /// JSONL file of the batch: one JSON line per request, terminated with <c>\n</c>. On <c>net11.0</c> it uses the streaming
    /// <see cref="JsonSerializer"/> with <c>topLevelValues: true</c>, on <c>net10.0</c> it writes line by line
    /// (<see cref="WriteJsonlLines"/>). Both paths produce the same lines, which a test verifies.
    /// </summary>
    internal static async Task WriteJsonlAsync(
        Stream target, IReadOnlyList<ProviderBatchRequest> requests, OpenAISettings settings, IChatClient? client, CancellationToken cancellationToken)
    {
#if NET11_0_OR_GREATER
        await JsonSerializer.SerializeAsyncEnumerable(
            target,
            EnumerateWireLinesAsync(requests, settings, client, cancellationToken),
            OpenAIBatchJsonContext.Default.OpenAIBatchWireLine,
            topLevelValues: true,
            cancellationToken).ConfigureAwait(false);
#else
        await Task.CompletedTask.ConfigureAwait(false);
        WriteJsonlLines(target, requests, settings, client, cancellationToken);
#endif
    }

    /// <summary>JSONL line by line (<see cref="Line"/> + <c>\n</c>): the <c>net10.0</c> path and the comparison reference for <c>net11.0</c>.</summary>
    internal static void WriteJsonlLines(
        Stream target, IReadOnlyList<ProviderBatchRequest> requests, OpenAISettings settings, IChatClient? client, CancellationToken cancellationToken)
    {
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (var writer = new Utf8JsonWriter(target))
            {
                Line(request, settings, client).WriteTo(writer);
            }

            target.WriteByte((byte)'\n');
        }
    }

    public async Task<ProviderBatch> SubmitAsync(string modelId, IReadOnlyList<ProviderBatchRequest> requests, string task, CancellationToken cancellationToken)
    {
        using var payloadStream = new BoundedBatchStream(
            MaxFileBytes,
            totalBytes => new LlmException(
                LlmErrorKind.ContextTooLong,
                $"{settings.ProviderName} ({modelId}): the batch file is {totalBytes / (1024 * 1024)} MB and the limit is 200 MB; split the batch.",
                settings.ProviderName,
                modelId));

        await WriteJsonlAsync(payloadStream, requests, settings, chatClient, cancellationToken).ConfigureAwait(false);

        var file = new ByteArrayContent(payloadStream.GetBuffer(), 0, checked((int)payloadStream.Length));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/jsonl");
        using var form = new MultipartFormDataContent
        {
            { new StringContent("batch"), "purpose" },
            { file, "file", "ziarno-batch.jsonl" },
        };
        using var uploaded = await SendJsonAsync(HttpMethod.Post, "files", form, modelId, cancellationToken).ConfigureAwait(false);
        var fileId = ResponsesParser.String(uploaded.RootElement, "id")
            ?? throw new LlmException(LlmErrorKind.ServerError, $"{settings.ProviderName} ({modelId}): the Files API returned no file identifier.", settings.ProviderName, modelId);

        var body = new JsonObject
        {
            ["input_file_id"] = fileId,
            ["endpoint"] = Endpoint,
            ["completion_window"] = "24h",
            ["metadata"] = new JsonObject { ["ziarno_task"] = task },
        };
        using var created = await SendJsonAsync(
            HttpMethod.Post, "batches", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), modelId, cancellationToken).ConfigureAwait(false);
        return ParseBatch(created.RootElement);
    }

    public async Task<ProviderBatch> GetAsync(string batchId, string modelId, CancellationToken cancellationToken)
    {
        using var document = await SendJsonAsync(HttpMethod.Get, "batches/" + Uri.EscapeDataString(batchId), null, modelId, cancellationToken).ConfigureAwait(false);
        return ParseBatch(document.RootElement);
    }

    public async Task<ProviderBatch> CancelAsync(string batchId, string modelId, CancellationToken cancellationToken)
    {
        using var document = await SendJsonAsync(
            HttpMethod.Post, $"batches/{Uri.EscapeDataString(batchId)}/cancel", null, modelId, cancellationToken).ConfigureAwait(false);
        return ParseBatch(document.RootElement);
    }

    public async Task<IReadOnlyList<ProviderBatchResult>> GetResultsAsync(ProviderBatch batch, string modelId, CancellationToken cancellationToken)
    {
        var files = batch.State as BatchFiles ?? new BatchFiles(null, null);
        var results = new List<ProviderBatchResult>();
        foreach (var fileId in new[] { files.Output, files.Errors })
        {
            if (fileId is null)
            {
                continue;
            }

            var path = $"files/{Uri.EscapeDataString(fileId)}/content";
            await ReadJsonlResultsStreamAsync(path, modelId, results, cancellationToken).ConfigureAwait(false);
        }

        return results;
    }

    /// <summary>Batch object → unified state; the result file identifiers go to <see cref="ProviderBatch.State"/>.</summary>
    internal static ProviderBatch ParseBatch(JsonElement root)
    {
        var counts = root.TryGetProperty("request_counts", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        var total = (int)(ResponsesParser.Long(counts, "total") ?? 0);
        var completed = (int)(ResponsesParser.Long(counts, "completed") ?? 0);
        var failed = (int)(ResponsesParser.Long(counts, "failed") ?? 0);
        var status = ResponsesParser.String(root, "status") switch
        {
            "validating" => BatchStatus.Validating,
            "in_progress" => BatchStatus.InProgress,
            "finalizing" => BatchStatus.Finalizing,
            "completed" => BatchStatus.Completed,
            "failed" => BatchStatus.Failed,
            "expired" => BatchStatus.Expired,
            "cancelling" => BatchStatus.Cancelling,
            "cancelled" => BatchStatus.Cancelled,
            var other => throw new LlmException(LlmErrorKind.ServerError, $"Batch API: unknown batch state '{other}'."),
        };
        return new ProviderBatch(
            ResponsesParser.String(root, "id") ?? throw new LlmException(LlmErrorKind.ServerError, "Batch API: the batch has no identifier."),
            status,
            new BatchCounts(total, completed, failed, Math.Max(0, total - completed - failed)))
        {
            CreatedAt = Time(root, "created_at"),
            EndedAt = Time(root, "completed_at") ?? Time(root, "cancelled_at") ?? Time(root, "expired_at") ?? Time(root, "failed_at"),
            ExpiresAt = Time(root, "expires_at"),
            Error = Errors(root),
            State = new BatchFiles(ResponsesParser.String(root, "output_file_id"), ResponsesParser.String(root, "error_file_id")),
        };
    }

    /// <summary>
    /// Lines of the result file: <c>response.status_code</c> 200 → a response from the chat parser (a <c>failed</c> response or a
    /// truncated tool call → a request error, as in chat); another code → an HTTP error of the request; <c>error</c> without a response →
    /// expired (<c>batch_expired</c>), cancelled (<c>batch_cancelled</c>) or rejected.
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

    /// <summary>One line of the result file. A line that cannot be read is a failed item, so it does not take the other paid results away.</summary>
    private static ProviderBatchResult ParseResultLine(JsonElement line, string provider, string model)
    {
        try
        {
            return ProviderHttp.ParseJson(line.GetRawText(), provider, model, root => ParseResultElement(root, provider, model));
        }
        catch (LlmException ex) when (ResponsesParser.String(line, "custom_id") is { Length: > 0 } id)
        {
            return new ProviderBatchResult(id, BatchItemOutcome.Failed, null, ex) { Chargeability = BatchChargeability.PotentiallyBillable };
        }
    }

    internal static ProviderBatchResult ParseResultElement(JsonElement root, string provider, string model)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): a Batch API result line is not a JSON object.", provider, model);
        }

        var id = ResponsesParser.String(root, "custom_id") ?? "";
        var response = root.TryGetProperty("response", out var r) && r.ValueKind == JsonValueKind.Object ? r : default;
        if (response.ValueKind == JsonValueKind.Object)
        {
            var rawStatus = ResponsesParser.Long(response, "status_code");
            var status = rawStatus is >= 100 and <= 599 ? (int)rawStatus.Value : 0;
            var body = response.TryGetProperty("body", out var b) ? b : default;
            if (status is >= 200 and < 300 && body.ValueKind == JsonValueKind.Object)
            {
                try
                {
                    var parsed = ResponsesParser.Parse(body, provider, model);
                    ProviderBatchUsage.MarkRawMetrics(parsed, body, anthropic: false);
                    return new ProviderBatchResult(id, BatchItemOutcome.Succeeded, parsed, null)
                    {
                        Chargeability = BatchChargeability.PotentiallyBillable,
                    };
                }
                catch (LlmException ex)
                {
                    return new ProviderBatchResult(id, BatchItemOutcome.Failed, null, ex)
                    {
                        Chargeability = BatchChargeability.PotentiallyBillable,
                    };
                }
            }

            // Only an error status makes the body an error description; otherwise it may hold the model's answer and must not get into the message.
            var failure = status >= 300
                ? OpenAIErrors.FromHttp(status, (TimeSpan?)null, body.ValueKind == JsonValueKind.Undefined ? "" : body.GetRawText(), provider, model)
                : (body.ValueKind == JsonValueKind.Object ? ResponsesParser.Error(body, provider, model, binding: null) : null)
                    ?? new LlmException(
                        LlmErrorKind.ServerError, $"{provider} ({model}): the batch result has no usable response (status {status}).", provider, model, status == 0 ? null : status);
            return new ProviderBatchResult(id, BatchItemOutcome.Failed, null, failure)
            {
                Chargeability = status is >= 200 and < 300 ? BatchChargeability.PotentiallyBillable
                    : status == 0 ? BatchChargeability.Unknown : BatchChargeability.NotChargeable,
            };
        }

        var error = root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;
        var code = ResponsesParser.String(error, "code");
        var outcome = code switch
        {
            "batch_expired" => BatchItemOutcome.Expired,
            "batch_cancelled" or "batch_canceled" => BatchItemOutcome.Cancelled,
            _ => BatchItemOutcome.Failed,
        };
        var exception = outcome == BatchItemOutcome.Expired
            ? new LlmException(LlmErrorKind.Timeout, $"{provider} ({model}): the request expired before it was executed (24 h batch window).", provider, model, providerCode: code)
            : error.ValueKind == JsonValueKind.Object
                ? OpenAIErrors.FromErrorObject(error, provider, model)
                : new LlmException(LlmErrorKind.Unknown, $"{provider} ({model}): the batch result has neither a response nor an error.", provider, model);
        return new ProviderBatchResult(id, outcome, null, exception)
        {
            Chargeability = error.ValueKind == JsonValueKind.Object && !string.IsNullOrWhiteSpace(code)
                ? BatchChargeability.NotChargeable : BatchChargeability.Unknown,
        };
    }

#if NET11_0_OR_GREATER
    private static async IAsyncEnumerable<OpenAIBatchWireLine> EnumerateWireLinesAsync(
        IReadOnlyList<ProviderBatchRequest> requests,
        OpenAISettings settings,
        IChatClient? client,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        var buffer = new ArrayBufferWriter<byte>(4096);
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            buffer.Clear();
            var bodyNode = ResponsesRequest.Build(request.Messages, request.Options, settings, stream: false, client);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                bodyNode.WriteTo(writer);
            }

            using var doc = JsonDocument.Parse(buffer.WrittenMemory);
            yield return new OpenAIBatchWireLine(request.CustomId, "POST", Endpoint, doc.RootElement.Clone());
        }
    }
#endif

    /// <summary>Result file read as a stream, without the 64 MiB limit on a whole HTTP response (<c>topLevelValues: true</c> on .NET 11, line by line on .NET 10).</summary>
    internal static async Task<List<ProviderBatchResult>> ParseResultsAsync(Stream stream, string provider, string model, CancellationToken cancellationToken)
    {
        var results = new List<ProviderBatchResult>();
#if NET11_0_OR_GREATER
        await foreach (var element in JsonSerializer.DeserializeAsyncEnumerable(
            stream,
            OpenAIBatchJsonContext.Default.JsonElement,
            topLevelValues: true,
            cancellationToken).ConfigureAwait(false))
        {
            results.Add(ParseResultLine(element, provider, model));
        }
#else
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16 * 1024, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            results.Add(ParseResultLine(document.RootElement, provider, model));
        }
#endif

        return results;
    }

    private async Task ReadJsonlResultsStreamAsync(string path, string model, List<ProviderBatchResult> target, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = await settings.CreateRequestAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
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

            throw OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, errorBody, settings.ProviderName, model);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(settings.RequestTimeout);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            target.AddRange(await ParseResultsAsync(stream, settings.ProviderName, model, limit.Token).ConfigureAwait(false));
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("a line of the Batch API result file", null, ex, settings.ProviderName, model);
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
                $"{settings.ProviderName}: the connection was dropped while receiving the response ({ex.Message}).",
                settings.ProviderName,
                model,
                innerException: ex);
        }
    }

    private static string? Errors(JsonElement root)
    {
        if (!root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Object
            || !errors.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var messages = data.EnumerateArray()
            .Select(d => $"{ResponsesParser.String(d, "code")}: {ResponsesParser.String(d, "message")}{(ResponsesParser.Long(d, "line") is { } line ? $" (line {line})" : "")}")
            .ToList();
        return messages.Count == 0 ? null : string.Join("; ", messages);
    }

    private static DateTimeOffset? Time(JsonElement root, string name) =>
        ResponsesParser.Long(root, name) is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    private async Task<JsonDocument> SendJsonAsync(HttpMethod method, string path, HttpContent? content, string model, CancellationToken cancellationToken)
    {
        var payload = await SendStringAsync(method, path, content, model, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("the Batch API response", payload.Length, ex, settings.ProviderName, model);
        }
    }

    private async Task<string> SendStringAsync(HttpMethod method, string path, HttpContent? content, string model, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = await settings.CreateRequestAsync(method, path, content, cancellationToken).ConfigureAwait(false);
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
            throw OpenAIErrors.FromHttp((int)response.StatusCode, response.Headers, body, settings.ProviderName, model);
        }

        return body;
    }

    /// <summary>Result files of the batch (available for download once it ends).</summary>
    internal sealed record BatchFiles(string? Output, string? Errors);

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
internal sealed record OpenAIBatchWireLine(
    [property: JsonPropertyName("custom_id")] string CustomId,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("body")] JsonElement Body);

[JsonSerializable(typeof(OpenAIBatchWireLine))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class OpenAIBatchJsonContext : JsonSerializerContext;
#endif

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Ziarno.Providers;

/// <summary>Shared HTTP elements of providers: sending with a timeout, mapping of network errors and statuses, Retry-After.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class ProviderHttp
{
    /// <summary>
    /// Sends a request and waits for the response headers for at most <paramref name="headersTimeout"/>. With streaming, headers
    /// arrive immediately; without streaming, only after the whole response has been generated — in that case pass the timeout of the whole
    /// call. Turns network errors and timeouts into <see cref="LlmException"/>.
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http,
        HttpRequestMessage request,
        TimeSpan headersTimeout,
        string provider,
        string? model,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(headersTimeout);
        try
        {
            var targetUri = request.RequestUri is { IsAbsoluteUri: false } relative && http.BaseAddress is { IsAbsoluteUri: true } baseUri
                ? new Uri(baseUri, relative)
                : request.RequestUri;
            ModelTransportGuard.CheckBeforeSend(provider, model, targetUri);
            Pipeline.ModelTransportObservation.Attempt();
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(
                LlmErrorKind.Timeout,
                $"{provider}: no response within {headersTimeout.TotalSeconds:0} s ({model}).",
                provider,
                model,
                innerException: ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException)
        {
            // .NET can surface a raw SocketException (e.g. GetRemoteEndPoint on Linux), also while closing
            // a canceled connection. The cancellation reason takes precedence over classifying the network failure.
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException($"{provider}: call canceled.", ex, cancellationToken);
            }

            if (PrivateNetworkBlockedException.Find(ex) is { } blocked)
            {
                throw new LlmException(
                    LlmErrorKind.InvalidRequest,
                    $"{provider}: {blocked.Message}",
                    provider,
                    model,
                    providerCode: LlmException.PrivateNetworkBlockedCode,
                    innerException: ex);
            }

            if (timeout.IsCancellationRequested)
            {
                throw new LlmException(
                    LlmErrorKind.Timeout,
                    $"{provider}: no response within {headersTimeout.TotalSeconds:0} s ({model}).",
                    provider,
                    model,
                    innerException: ex);
            }

            throw new LlmException(
                LlmErrorKind.Unavailable,
                $"{provider}: connection failed ({ex.Message}).",
                provider,
                model,
                innerException: ex);
        }
    }

    /// <summary>Maximum size of a non-streaming HTTP response (64 MiB — consistent with the stream limit).</summary>
    private const int MaxResponseBytes = 64 * 1024 * 1024;

    /// <summary>
    /// Reads the response body with a time limit and a size limit (64 MiB). The headers have already arrived, but the connection can hang
    /// while the body is being transferred, or send an unbounded stream — without limits the call would wait forever or exhaust memory.
    /// </summary>
    /// <remarks>
    /// The body of an error only describes it. When it does not arrive in full, the result is empty, so that the status known from the headers
    /// still decides about a retry, the next model or the wait.
    /// </remarks>
    public static async Task<string> ReadStringAsync(
        HttpResponseMessage response,
        TimeSpan timeout,
        string provider,
        string? model,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return await ReadStringCoreAsync(response, timeout, provider, model, MaxResponseBytes, cancellationToken).ConfigureAwait(false);
        }

        if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } target)
        {
            // Only the server: the rest of the address, or a name before it, can be a signature or a key.
            var host = target.IsAbsoluteUri ? target.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped) : "another path";
            return new System.Text.Json.Nodes.JsonObject
            {
                ["error"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["message"] = $"The server redirects to {host}. Ziarno does not follow redirects, because the key would go there too. Set Endpoint to the final address.",
                },
            }.ToJsonString();
        }

        try
        {
            return await ReadStringCoreAsync(response, timeout < ErrorBodyTimeout ? timeout : ErrorBodyTimeout, provider, model, MaxResponseBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (LlmException)
        {
            return "";
        }
    }

    internal static async Task<string> ReadStringCoreAsync(
        HttpResponseMessage response,
        TimeSpan timeout,
        string provider,
        string? model,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            {
                throw new LlmException(
                    LlmErrorKind.ServerError,
                    $"{provider}: the response body exceeds the limit of {maxBytes} bytes ({model}).",
                    provider,
                    model);
            }

            // CopyToAsync (unlike ReadAsStreamAsync on custom HttpContent) passes limit.Token to
            // SerializeToStreamAsync and streams directly from the socket into the bounded buffer without buffering everything.
            using var bounded = new BoundedBufferStream(
                maxBytes,
                $"{provider}: the response body exceeds the limit of {maxBytes} bytes ({model}).",
                provider,
                model);
            await response.Content.CopyToAsync(bounded, limit.Token).ConfigureAwait(false);
            Pipeline.ModelTransportObservation.MarkResponseRead(response);
            // Repaired here once for every parser, also those of error bodies: half of an emoji must not replace the provider's error with a raw exception.
            return ZiarnoJson.ReplaceUnpairedSurrogates(bounded.DecodeString(ResolveEncoding(response.Content.Headers.ContentType?.CharSet)));
        }
        catch (LlmException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(
                LlmErrorKind.Timeout,
                $"{provider}: the response body did not arrive within {timeout.TotalSeconds:0} s ({model}).",
                provider,
                model,
                innerException: ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException($"{provider}: reading the response was canceled.", ex, cancellationToken);
            }

            if (limit.IsCancellationRequested)
            {
                throw new LlmException(
                    LlmErrorKind.Timeout,
                    $"{provider}: the response body did not arrive within {timeout.TotalSeconds:0} s ({model}).",
                    provider,
                    model,
                    innerException: ex);
            }

            throw new LlmException(
                LlmErrorKind.Unavailable,
                $"{provider}: connection lost while receiving the response ({ex.Message}).",
                provider,
                model,
                innerException: ex);
        }

        static Encoding ResolveEncoding(string? charSet)
        {
            if (string.IsNullOrWhiteSpace(charSet))
            {
                return Encoding.UTF8;
            }

            try
            {
                return Encoding.GetEncoding(charSet.Trim().Trim('"').Trim());
            }
            catch (ArgumentException)
            {
                return Encoding.UTF8;
            }
        }
    }

    private sealed class BoundedBufferStream(int maxBytes, string overflowMessage, string provider, string? model) : Stream
    {
        private readonly MemoryStream _buffer = new();
        private long _written;

        public string DecodeString(Encoding encoding)
        {
            _buffer.Position = 0;
            using var reader = new StreamReader(_buffer, encoding, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            return reader.ReadToEnd();
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > maxBytes - _written)
            {
                throw new LlmException(LlmErrorKind.ServerError, overflowMessage, provider, model);
            }

            _buffer.Write(buffer);
            _written += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            if (_written >= maxBytes)
            {
                throw new LlmException(LlmErrorKind.ServerError, overflowMessage, provider, model);
            }

            _buffer.WriteByte(value);
            _written++;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _buffer.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>Timeout for reading an error body — the response is short, so there is no point in waiting long.</summary>
    public static readonly TimeSpan ErrorBodyTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Default error kind for an HTTP status — providers refine it with the code from the error body.</summary>
    public static LlmErrorKind KindForStatus(int status) => status switch
    {
        // A redirect is not followed (the key would go along), so this address will not answer, while the fallback model may.
        >= 300 and < 400 => LlmErrorKind.ServerError,
        401 or 403 => LlmErrorKind.Unauthorized,
        402 => LlmErrorKind.QuotaExhausted,
        408 => LlmErrorKind.Timeout,
        409 or 424 or 499 => LlmErrorKind.ServerError,
        413 => LlmErrorKind.ContextTooLong,
        429 => LlmErrorKind.RateLimited,
        425 or 498 or 503 or 529 => LlmErrorKind.Unavailable,
        >= 400 and < 500 => LlmErrorKind.InvalidRequest,
        >= 500 => LlmErrorKind.ServerError,
        _ => LlmErrorKind.Unknown,
    };

    /// <summary>
    /// How long to wait before a retry: <c>retry-after-ms</c> (OpenAI/Azure), then <c>Retry-After</c> in seconds or as a date.
    /// </summary>
    public static TimeSpan? RetryAfter(HttpResponseHeaders headers, TimeProvider? time = null)
    {
        if (headers.TryGetValues("retry-after-ms", out var msValues)
            && double.TryParse(msValues.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)
            && double.IsFinite(ms) && ms >= 0 && ms < TimeSpan.MaxValue.TotalMilliseconds)
        {
            return TimeSpan.FromMilliseconds(ms);
        }

        if (headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
            }

            if (retryAfter.Date is { } date)
            {
                var wait = date - (time ?? TimeProvider.System).GetUtcNow();
                return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads a provider's non-streaming JSON response: an empty body, a truncated body, a gateway's HTML instead of JSON with status
    /// 200, a root that is not an object, or fields of an unexpected shape (<see cref="InvalidOperationException"/>,
    /// <see cref="KeyNotFoundException"/>, <see cref="FormatException"/> from <paramref name="parse"/>) end in an
    /// <see cref="LlmException"/> with <see cref="LlmErrorKind.ServerError"/> — a transient provider error that the pipeline retries,
    /// fails over to a fallback model, counts in the circuit breaker and records as an interrupted call. A raw parser exception would
    /// bypass all of that. An <see cref="LlmException"/> thrown by <paramref name="parse"/> (error in the body, content filter) passes
    /// through unchanged. The document lives only for the duration of <paramref name="parse"/> — the result must not hold a
    /// <see cref="JsonElement"/> without <c>Clone()</c>.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static T ParseJson<T>(string? payload, string provider, string? model, Func<JsonElement, T> parse)
    {
        ArgumentNullException.ThrowIfNull(parse);
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): empty response instead of JSON.", provider, model);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(ZiarnoJson.ReplaceUnpairedSurrogates(payload));
        }
        catch (JsonException ex)
        {
            throw InvalidJson("the response", payload.Length, ex, provider, model);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new LlmException(
                    LlmErrorKind.ServerError,
                    $"{provider} ({model}): the JSON response is not an object ({document.RootElement.ValueKind}).",
                    provider,
                    model);
            }

            try
            {
                return parse(document.RootElement);
            }
            catch (JsonException ex)
            {
                throw BilledUsage.Move(ex, InvalidJson("a part of the response", null, ex, provider, model));
            }
            catch (Exception ex) when (IsMalformed(ex))
            {
                throw BilledUsage.Move(ex, new LlmException(
                    LlmErrorKind.ServerError,
                    $"{provider} ({model}): response of an unexpected shape ({Describe(ex)}).",
                    provider,
                    model,
                    innerException: ex));
            }
        }
    }

    /// <summary>
    /// One stream event (SSE data or an NDJSON line) turned into updates by <paramref name="apply"/> — immediately and
    /// in full. Invalid JSON and fields of an unexpected shape give an <see cref="LlmException"/> with
    /// <see cref="LlmErrorKind.ServerError"/>, as in <see cref="ParseJson{T}"/>; an <see cref="LlmException"/> from <paramref name="apply"/>
    /// passes through unchanged. Intended for loops with <c>yield return</c>, where the call cannot be wrapped in a <c>catch</c> block.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static IReadOnlyList<T> ParseStreamEvent<T>(string data, string provider, string? model, Func<string, IEnumerable<T>> apply)
    {
        ArgumentNullException.ThrowIfNull(apply);
        try
        {
            return [.. apply(data)];
        }
        catch (JsonException ex)
        {
            throw InvalidJson("an event in the response stream", data?.Length, ex, provider, model);
        }
        catch (Exception ex) when (IsMalformed(ex))
        {
            throw new LlmException(
                LlmErrorKind.ServerError,
                $"{provider} ({model}): invalid event in the response stream ({Describe(ex)}).",
                provider,
                model,
                innerException: ex);
        }
    }

    /// <summary>
    /// The error for a provider response, or a part of it, that is not valid JSON. It carries the size and the position of the fault,
    /// never the text: exceptions reach logs and model health, and a successful response holds the model's answer.
    /// <see cref="JsonException.Message"/> can quote the text as well, so <see cref="Exception.InnerException"/> is a new
    /// <see cref="JsonException"/> with the position only.
    /// </summary>
    /// <param name="what">What could not be read, as the subject of a sentence, for example <c>the response</c>.</param>
    /// <param name="length">Length of the text in characters or bytes; null when it is not known.</param>
    /// <param name="exception">The parser's exception; only the position is taken from it.</param>
    /// <param name="provider">Provider name; null when the caller does not know it.</param>
    /// <param name="model">Model name; null when the caller does not know it.</param>
    /// <param name="kind">Kind of the error, by default the transient <see cref="LlmErrorKind.ServerError"/>.</param>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public static LlmException InvalidJson(
        string what, long? length, JsonException exception, string? provider, string? model, LlmErrorKind kind = LlmErrorKind.ServerError)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var details = new List<string>(2);
        if (length is { } size)
        {
            details.Add(string.Create(CultureInfo.InvariantCulture, $"length {size}"));
        }

        if (exception.LineNumber is { } line)
        {
            details.Add(string.Create(CultureInfo.InvariantCulture, $"error at line {line}, byte {exception.BytePositionInLine ?? 0}"));
        }

        var position = details.Count == 0 ? "" : $" ({string.Join(", ", details)})";
        return new LlmException(
            kind,
            $"{(provider is null ? "" : $"{provider} ({model}): ")}{what} is not valid JSON, truncated or not from the provider{position}.",
            provider,
            model,
            innerException: new JsonException($"Invalid JSON{position}.", path: null, exception.LineNumber, exception.BytePositionInLine));
    }

    /// <summary>What is wrong with the shape of a response. Messages about a wrong field type name only the types; others may quote the value.</summary>
    private static string Describe(Exception ex) => ex is InvalidOperationException ? ex.Message : ex.GetType().Name;

    /// <summary>
    /// Parser exceptions caused by the response: invalid JSON, reading a field of a different type than the API promises, a value out of range
    /// (<see cref="OverflowException"/>, a millisecond timestamp in <c>FromUnixTimeSeconds</c>) and a value that a MEAI content
    /// constructor does not accept (<see cref="ArgumentException"/>, for example an empty MIME type in <c>DataContent</c>).
    /// <see cref="ObjectDisposedException"/> (derived from <see cref="InvalidOperationException"/>) is a program bug, not a response error — it passes through.
    /// </summary>
    private static bool IsMalformed(Exception ex) =>
        ex is JsonException or KeyNotFoundException or FormatException or OverflowException or ArgumentException
        || (ex is InvalidOperationException && ex is not ObjectDisposedException);

    /// <summary>Beginning of a text for an error message (without flooding the logs with the whole response).</summary>
    public static string Shorten(string? text, int max = 400) =>
        string.IsNullOrWhiteSpace(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}

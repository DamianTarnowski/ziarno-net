using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace Ziarno.Providers;

/// <summary>
/// Size limits of a response stream: a single SSE event (or NDJSON line) and the whole stream of one call,
/// in characters. Without them a provider (or proxy) that sends an endless line would consume the process memory. The defaults
/// leave ample room for a base64 image in one event and for a very long response.
/// </summary>
/// <param name="MaxEventChars">Longest SSE event (the data of all <c>data:</c> lines) or NDJSON line.</param>
/// <param name="MaxStreamChars">Longest whole stream of one call (including SSE fields that the parser skips).</param>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record StreamLimits(int MaxEventChars = StreamLimits.DefaultMaxEventChars, long MaxStreamChars = StreamLimits.DefaultMaxStreamChars)
{
    /// <summary>8 Mi characters — a 1024×1024 image in base64 is about 2–3 million.</summary>
    public const int DefaultMaxEventChars = 8 * 1024 * 1024;

    /// <summary>64 Mi characters per call.</summary>
    public const long DefaultMaxStreamChars = 64L * 1024 * 1024;

    public static StreamLimits Default { get; } = new();
}

/// <summary>Reads response streams: Server-Sent Events (OpenAI, Anthropic, Vertex) and NDJSON (Ollama), with idle and size limits.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class StreamReaders
{
    /// <summary>
    /// Contents of the <c>data:</c> fields of consecutive SSE events (multiple lines of one event are joined with "\n"). <c>event:</c>
    /// fields and comments are skipped — each supported API also gives the event type in the data. Silence longer than
    /// <paramref name="idle"/> ends the read with a <see cref="LlmErrorKind.Timeout"/> error; an event or stream above
    /// <see cref="StreamLimits.Default"/> ends it with <see cref="LlmErrorKind.ServerError"/> (without the content in the message).
    /// A plain JSON object at the end of the stream (an error reported without the <c>data:</c> prefix) is returned like an event.
    /// </summary>
    public static IAsyncEnumerable<string> ReadServerSentEventsAsync(
        Stream stream, TimeSpan idle, string provider, string? model, CancellationToken cancellationToken) =>
        ReadServerSentEventsAsync(stream, idle, provider, model, StreamLimits.Default, cancellationToken);

    /// <inheritdoc cref="ReadServerSentEventsAsync(Stream, TimeSpan, string, string?, CancellationToken)"/>
    public static async IAsyncEnumerable<string> ReadServerSentEventsAsync(
        Stream stream,
        TimeSpan idle,
        string provider,
        string? model,
        StreamLimits limits,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new LineReader(stream, idle, provider, model, limits, cancellationToken);
        var data = new StringBuilder();
        var plain = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return ZiarnoJson.ReplaceUnpairedSurrogates(data.ToString());
                    data.Clear();
                }

                continue;
            }

            var isData = line.StartsWith("data:", StringComparison.Ordinal);
            if (isData && PlainError(plain) is { } error)
            {
                yield return error;   // before the end marker or whatever the gateway still adds
            }

            if (!isData && (plain.Length > 0 || line.StartsWith('{')))
            {
                // Gemini and some gateways report an error as plain JSON, without the prefix of an event.
                plain.Append(line).Append('\n');
                if (plain.Length > limits.MaxEventChars)
                {
                    throw reader.TooLarge("event", limits.MaxEventChars);
                }
            }

            if (isData)
            {
                plain.Clear();
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(line.AsSpan(5).TrimStart());
                if (data.Length > limits.MaxEventChars)
                {
                    throw reader.TooLarge("event", limits.MaxEventChars);
                }
            }
        }

        if (data.Length > 0)
        {
            yield return ZiarnoJson.ReplaceUnpairedSurrogates(data.ToString());
        }

        if (PlainError(plain) is { } last)
        {
            yield return last;
        }
    }

    /// <summary>
    /// A complete JSON object without the prefix of an event that reports an error. Another object is not an event of a stream: read as one, a whole
    /// answer would end the stream as a success without its text.
    /// </summary>
    private static string? PlainError(StringBuilder plain)
    {
        if (plain.Length == 0 || plain.ToString().TrimEnd() is not { Length: > 0 } body || !body.EndsWith('}')
            || !body.Contains("\"error\"", StringComparison.Ordinal))
        {
            return null;
        }

        body = ZiarnoJson.ReplaceUnpairedSurrogates(body);
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            var root = document.RootElement;
            return (root.TryGetProperty("error", out var error) && error.ValueKind is not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.False))
                || (root.TryGetProperty("type", out var type) && type.ValueKind == System.Text.Json.JsonValueKind.String && type.ValueEquals("error"))
                ? body
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Consecutive non-empty NDJSON lines, with idle and size limits as in <see cref="ReadServerSentEventsAsync(Stream, TimeSpan, string, string?, CancellationToken)"/>.</summary>
    public static IAsyncEnumerable<string> ReadJsonLinesAsync(
        Stream stream, TimeSpan idle, string provider, string? model, CancellationToken cancellationToken) =>
        ReadJsonLinesAsync(stream, idle, provider, model, StreamLimits.Default, cancellationToken);

    /// <inheritdoc cref="ReadJsonLinesAsync(Stream, TimeSpan, string, string?, CancellationToken)"/>
    public static async IAsyncEnumerable<string> ReadJsonLinesAsync(
        Stream stream,
        TimeSpan idle,
        string provider,
        string? model,
        StreamLimits limits,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new LineReader(stream, idle, provider, model, limits, cancellationToken);
        while (true)
        {
            var line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line is null)
            {
                yield break;
            }

            if (!string.IsNullOrWhiteSpace(line))
            {
                yield return ZiarnoJson.ReplaceUnpairedSurrogates(line);
            }
        }
    }

    /// <summary>
    /// Lines of the stream (terminated by <c>\n</c>, <c>\r\n</c> or <c>\r</c>) with limits on line length and total length. The idle limit
    /// counts from the last received bytes (not from the beginning of the line — a long line trickling in slowly is not silence).
    /// </summary>
    private sealed class LineReader(Stream stream, TimeSpan idle, string provider, string? model, StreamLimits limits, CancellationToken caller)
        : IDisposable
    {
        private readonly StreamReader _reader = new(stream, Encoding.UTF8);
        private CancellationTokenSource _idle = CancellationTokenSource.CreateLinkedTokenSource(caller);
        private readonly char[] _buffer = new char[8192];
        private readonly StringBuilder _line = new();
        private int _position;
        private int _length;
        private long _total;
        private bool _skipLineFeed;
        private bool _ended;

        public async ValueTask<string?> ReadLineAsync()
        {
            _line.Clear();
            while (true)
            {
                if (_position == _length)
                {
                    if (_ended || !await FillAsync().ConfigureAwait(false))
                    {
                        _ended = true;
                        return _line.Length > 0 ? _line.ToString() : null;
                    }
                }

                if (_skipLineFeed)
                {
                    _skipLineFeed = false;
                    if (_buffer[_position] == '\n')
                    {
                        _position++;
                        continue;
                    }
                }

                var span = _buffer.AsSpan(_position, _length - _position);
                var end = span.IndexOfAny('\n', '\r');
                if (end < 0)
                {
                    Append(span);
                    _position = _length;
                    continue;
                }

                Append(span[..end]);
                _skipLineFeed = span[end] == '\r';
                _position += end + 1;
                return _line.ToString();
            }
        }

        public LlmException TooLarge(string what, long limit) => new(
            LlmErrorKind.ServerError,
            string.Create(CultureInfo.InvariantCulture, $"{provider}: response stream {what} exceeds the limit of {limit} characters ({model})."),
            provider,
            model);

        private void Append(ReadOnlySpan<char> chars)
        {
            if (_line.Length + chars.Length > limits.MaxEventChars)
            {
                throw TooLarge("line", limits.MaxEventChars);
            }

            _line.Append(chars);
        }

        private async ValueTask<bool> FillAsync()
        {
            // If the previous read finished right at the limit and the timer fired before the finally block,
            // recreate the token source instead of leaving it permanently canceled.
            if (_idle.IsCancellationRequested && !caller.IsCancellationRequested)
            {
                _idle.Dispose();
                _idle = CancellationTokenSource.CreateLinkedTokenSource(caller);
            }

            _idle.CancelAfter(idle);
            try
            {
                _length = await _reader.ReadAsync(_buffer, _idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!caller.IsCancellationRequested)
            {
                throw new LlmException(
                    LlmErrorKind.Timeout,
                    string.Create(CultureInfo.InvariantCulture, $"{provider}: the response stream has been silent for more than {idle.TotalSeconds:0} s ({model})."),
                    provider,
                    model,
                    innerException: ex);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException)
            {
                if (caller.IsCancellationRequested)
                {
                    throw new OperationCanceledException($"{provider}: reading the stream was canceled.", ex, caller);
                }

                if (_idle.IsCancellationRequested)
                {
                    throw new LlmException(
                        LlmErrorKind.Timeout,
                        string.Create(CultureInfo.InvariantCulture, $"{provider}: the response stream has been silent for more than {idle.TotalSeconds:0} s ({model})."),
                        provider,
                        model,
                        innerException: ex);
                }

                throw new LlmException(
                    LlmErrorKind.Unavailable,
                    $"{provider}: the response stream was interrupted ({ex.Message}).",
                    provider,
                    model,
                    innerException: ex);
            }
            finally
            {
                // The idle timer measures only the time spent waiting for the network, not the time the consumer spends processing events.
                _idle.CancelAfter(Timeout.InfiniteTimeSpan);
            }

            _position = 0;
            _total += _length;
            if (_total > limits.MaxStreamChars)
            {
                throw TooLarge("total length", limits.MaxStreamChars);
            }

            return _length > 0;
        }

        public void Dispose()
        {
            _reader.Dispose();
            _idle.Dispose();
        }
    }
}

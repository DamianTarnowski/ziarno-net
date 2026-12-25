using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace Ziarno.Testing;

/// <summary>What to do with the connection after sending part of a stream or of the WebSocket messages (<see cref="FaultyReply"/>).</summary>
public enum StreamEnd
{
    /// <summary>Break the connection (RST): a network error on the client side, not a normal end.</summary>
    Drop,

    /// <summary>Keep the connection open without further data until the end of the test (silence in the middle of a stream).</summary>
    Hold,

    /// <summary>End normally (end of the HTTP response; for WebSocket, a close with code 1000).</summary>
    End,
}

/// <summary>
/// Reply of the local faulty provider (<see cref="FaultyProvider"/>) to one connection: silence, silence after headers, a broken
/// connection, a refusal with an HTTP code (400/401/429 with <c>Retry-After</c>/5xx), a recorded model response (complete or cut after N
/// stream events), or a WebSocket session. The test supplies the content of the model response from a recording of a real call,
/// never an invented one.
/// </summary>
public sealed class FaultyReply
{
    private FaultyReply(Kind kind) => What = kind;

    internal enum Kind
    {
        Silent,
        SilentAfterHeaders,
        Drop,
        Status,
        Body,
        Stream,
        WebSocket,
    }

    internal Kind What { get; }

    internal int StatusCode { get; private init; } = 200;

    internal string ContentType { get; private init; } = "application/json";

    internal byte[] Payload { get; private init; } = [];

    internal TimeSpan? RetryAfter { get; private init; }

    internal IReadOnlyList<string> Chunks { get; private init; } = [];

    internal int? BreakAfter { get; private init; }

    internal StreamEnd Then { get; private init; } = StreamEnd.End;

    internal TimeSpan ChunkDelay { get; private init; }

    internal int AfterClientMessages { get; private init; }

    internal WebSocketCloseStatus CloseStatus { get; private init; } = WebSocketCloseStatus.NormalClosure;

    internal string CloseDescription { get; private init; } = "end (FaultyProvider)";

    internal TimeSpan Delay { get; private init; }

    /// <summary>Accepts the connection, reads the request and stays silent until the end of the test (a hanging provider: timeout, failover).</summary>
    public static FaultyReply Silent() => new(Kind.Silent);

    /// <summary>
    /// Sends 200 headers and stays silent (a stream that started but never delivers its first chunk: the stream idle timeout,
    /// <c>StreamIdleTimeoutSeconds</c>).
    /// </summary>
    public static FaultyReply SilentAfterHeaders(string contentType = "text/event-stream") =>
        new(Kind.SilentAfterHeaders) { ContentType = contentType };

    /// <summary>Reads the request and breaks the connection (RST) without a response: a connection error (<c>Unavailable</c>, retried).</summary>
    public static FaultyReply Drop() => new(Kind.Drop);

    /// <summary>
    /// A response with an HTTP code and an error body (by default in the shape of an OpenAI error: <c>{"error":{"message","type","code"}}</c>);
    /// <paramref name="retryAfter"/> is the <c>Retry-After</c> header in seconds.
    /// </summary>
    public static FaultyReply Status(int status, string? body = null, TimeSpan? retryAfter = null, string contentType = "application/json")
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(status, 100);
        return new(Kind.Status)
        {
            StatusCode = status,
            ContentType = contentType,
            Payload = Encoding.UTF8.GetBytes(body ?? DefaultError(status)),
            RetryAfter = retryAfter,
        };
    }

    /// <summary>400: the request is rejected (no retries and no failover).</summary>
    public static FaultyReply BadRequest(string? body = null) => Status(400, body);

    /// <summary>401: invalid key (no retries; failover continues).</summary>
    public static FaultyReply Unauthorized(string? body = null) => Status(401, body);

    /// <summary>429: rate limit, optionally with <c>Retry-After</c>.</summary>
    public static FaultyReply RateLimited(TimeSpan? retryAfter = null, string? body = null) => Status(429, body, retryAfter);

    /// <summary>5xx: server error (retried).</summary>
    public static FaultyReply ServerError(int status = 500, string? body = null) => Status(status, body);

    /// <summary>The whole response at once (for example the recorded JSON of a model response, or a recorded stream in one piece).</summary>
    public static FaultyReply Body(string body, string contentType = "application/json") => Body(Encoding.UTF8.GetBytes(body), contentType);

    /// <summary>The whole response at once (bytes).</summary>
    public static FaultyReply Body(byte[] body, string contentType = "application/json")
    {
        ArgumentNullException.ThrowIfNull(body);
        return new(Kind.Body) { Payload = body, ContentType = contentType };
    }

    /// <summary>
    /// A recording from a file: <c>.sse</c> as an event stream (<see cref="Stream"/>), <c>.ndjson</c> as a stream of lines, anything else
    /// as a whole JSON response.
    /// </summary>
    public static FaultyReply FromFile(string path, int? breakAfter = null, StreamEnd then = StreamEnd.Drop)
    {
        var text = File.ReadAllText(path);
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".sse" => Stream(text, "text/event-stream", breakAfter, then),
            ".ndjson" or ".jsonl" => Stream(text, "application/x-ndjson", breakAfter, then),
            _ => breakAfter is null ? Body(text) : throw new ArgumentException("breakAfter is only for streams (.sse, .ndjson).", nameof(breakAfter)),
        };
    }

    /// <summary>
    /// A stream from a recording: SSE is split into events (blank line), NDJSON into lines. <paramref name="breakAfter"/> sends
    /// only the first N events and then applies <paramref name="then"/> (break, silence or a normal end); null sends the whole recording
    /// and ends normally. <paramref name="chunkDelay"/> is the pause between events (a stream that trickles more slowly than the round timeout).
    /// </summary>
    public static FaultyReply Stream(
        string recorded, string contentType = "text/event-stream", int? breakAfter = null, StreamEnd then = StreamEnd.Drop, TimeSpan? chunkDelay = null)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        if (breakAfter is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(breakAfter));
        }

        var normalized = recorded.Replace("\r\n", "\n", StringComparison.Ordinal);
        var sse = contentType.Contains("event-stream", StringComparison.OrdinalIgnoreCase);
        var chunks = sse
            ? normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(e => e + "\n\n").ToList()
            : normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l + "\n").ToList();
        return new(Kind.Stream)
        {
            ContentType = contentType,
            Chunks = chunks,
            BreakAfter = breakAfter,
            Then = breakAfter is null ? StreamEnd.End : then,
            ChunkDelay = chunkDelay ?? TimeSpan.Zero,
        };
    }

    /// <summary>
    /// A WebSocket session (realtime voice): accepts the upgrade, waits for <paramref name="afterClientMessages"/> client messages,
    /// sends <paramref name="messages"/> (recorded provider events; <paramref name="breakAfter"/> limits them to the first N), then applies
    /// <paramref name="then"/>. Without messages and with <see cref="StreamEnd.Hold"/> it is a socket that accepted the connection and stays
    /// silent (the session configuration acknowledgment timeout). Use <see cref="Status"/> to refuse the upgrade (for example 401) and
    /// <see cref="Drop"/> to break the connection.
    /// </summary>
    public static FaultyReply WebSocket(
        IEnumerable<string>? messages = null, int afterClientMessages = 0, int? breakAfter = null, StreamEnd then = StreamEnd.Hold)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterClientMessages);
        if (breakAfter is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(breakAfter));
        }

        return new(Kind.WebSocket)
        {
            Chunks = [.. messages ?? []],
            AfterClientMessages = afterClientMessages,
            BreakAfter = breakAfter,
            Then = then,
        };
    }

    /// <summary>
    /// Like <see cref="WebSocket"/>, but after the messages the provider closes the socket with the given code and description, for example
    /// code 1008 with <c>insufficient_quota</c> when the account has no funds left for a voice conversation.
    /// </summary>
    public static FaultyReply WebSocketClosed(
        WebSocketCloseStatus status, string description, IEnumerable<string>? messages = null, int afterClientMessages = 0)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentOutOfRangeException.ThrowIfNegative(afterClientMessages);
        return new(Kind.WebSocket)
        {
            Chunks = [.. messages ?? []],
            AfterClientMessages = afterClientMessages,
            Then = StreamEnd.End,
            CloseStatus = status,
            CloseDescription = description,
        };
    }

    /// <summary>The same reply after a pause (once the request has been read): a slow provider instead of a silent one.</summary>
    public FaultyReply After(TimeSpan delay) => new(What)
    {
        StatusCode = StatusCode,
        ContentType = ContentType,
        Payload = Payload,
        RetryAfter = RetryAfter,
        Chunks = Chunks,
        BreakAfter = BreakAfter,
        Then = Then,
        ChunkDelay = ChunkDelay,
        AfterClientMessages = AfterClientMessages,
        CloseStatus = CloseStatus,
        CloseDescription = CloseDescription,
        Delay = delay,
    };

    private static string DefaultError(int status)
    {
        var (type, code) = status switch
        {
            400 => ("invalid_request_error", "invalid_value"),
            401 => ("invalid_request_error", "invalid_api_key"),
            403 => ("invalid_request_error", "forbidden"),
            404 => ("invalid_request_error", "not_found"),
            429 => ("requests", "rate_limit_exceeded"),
            >= 500 => ("server_error", "server_error"),
            _ => ("invalid_request_error", "error"),
        };
        return "{\"error\":{\"message\":\"faulty provider response " + status.ToString(CultureInfo.InvariantCulture) +
            " (FaultyProvider)\",\"type\":\"" + type + "\",\"code\":\"" + code + "\"}}";
    }
}

/// <summary>A request received by <see cref="FaultyProvider"/>: connection number, method, path, headers, body; for WebSocket, the client messages.</summary>
public sealed class FaultyRequest
{
    private readonly List<string> _messages = [];

    internal FaultyRequest(int connection, string method, string path, IReadOnlyDictionary<string, string> headers, string body, bool webSocket)
    {
        Connection = connection;
        Method = method;
        Path = path;
        Headers = headers;
        Body = body;
        IsWebSocket = webSocket;
    }

    /// <summary>Connection number, starting at 1 (order of acceptance).</summary>
    public int Connection { get; }

    public string Method { get; }

    /// <summary>Path with the query (for example <c>/v1/responses</c>, <c>/v1/realtime?model=…</c>).</summary>
    public string Path { get; }

    /// <summary>Request headers (case-insensitive). Note: they contain the API key used by the test.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; }

    /// <summary>Request body (UTF-8); empty for WebSocket.</summary>
    public string Body { get; }

    public bool IsWebSocket { get; }

    /// <summary>Text messages sent by the client in a WebSocket session (in order).</summary>
    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (_messages)
            {
                return [.. _messages];
            }
        }
    }

    internal int AddMessage(string message)
    {
        lock (_messages)
        {
            _messages.Add(message);
            return _messages.Count;
        }
    }
}

/// <summary>Behavior after accepting more TCP connections than there are script steps.</summary>
public enum FaultyScriptExhaustion
{
    /// <summary>Repeat the last step; the default behavior of the constructor.</summary>
    RepeatLast = 0,

    /// <summary>Do not replay the last step: after reading an extra request, reply with a technical HTTP 400 and close the connection.</summary>
    FailOnExhaustion = 1,
}

/// <summary>
/// A local faulty LLM provider for application tests: an HTTP and WebSocket server on a <c>127.0.0.1</c> socket that
/// stays silent, stays silent after headers, breaks a stream after N events, replies 400/401/429 (with <c>Retry-After</c>)/5xx, or replays
/// a recording; it counts connections and stores request bodies. The application sets it as the provider's <c>Endpoint</c> in the Ziarno
/// configuration and checks failover, timeouts, retries and tool loop modes on the real pipeline, without substituting the model.
/// Successive TCP connections get successive replies from the script; by default the last one repeats. The reply is selected
/// when TCP is accepted, before HTTP is read, so a connection without a request also uses up a step. An explicit mode passed to
/// <see cref="Create"/> can refuse to replay once the script is exhausted:
/// <code>
/// await using var silent = new FaultyProvider(FaultyReply.Silent());
/// await using var once429 = new FaultyProvider(FaultyReply.RateLimited(TimeSpan.FromSeconds(1)), FaultyReply.FromFile("Fixtures/response.json"));
/// o.Providers["openai"] = new() { Type = "OpenAI", Endpoint = silent.Url, ApiKey = "test", TimeoutSeconds = 2 };
/// </code>
/// </summary>
public sealed class FaultyProvider : IAsyncDisposable, IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Socket> _held = [];
    private readonly List<FaultyRequest> _requests = [];
    private readonly List<Task> _handlers = [];
    private readonly FaultyReply[] _script;
    private static readonly FaultyReply ExhaustedReply = FaultyReply.BadRequest(
        """{"error":{"message":"FaultyProvider script exhausted.","type":"faulty_provider_error","code":"faulty_script_exhausted"}}""");
    private TaskCompletionSource? _received;
    private int _connections;
    private int _disposed;

    /// <summary>A server with a script: connection N gets reply N (the last one repeats).</summary>
    public FaultyProvider(params FaultyReply[] script) : this(script, FaultyScriptExhaustion.RepeatLast)
    {
    }

    /// <summary>
    /// A server with explicit behavior after the steps are exhausted. The public constructor still selects RepeatLast.
    /// FailOnExhaustion refuses instead of replaying a recording; the test must still call VerifyScriptComplete explicitly
    /// to detect excess traffic when the pipeline used a fallback provider.
    /// </summary>
    public static FaultyProvider Create(FaultyScriptExhaustion exhaustion, params FaultyReply[] script) => new(script, exhaustion);

    private FaultyProvider(FaultyReply[] script, FaultyScriptExhaustion exhaustion)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (script.Length == 0)
        {
            throw new ArgumentException("The script needs at least one reply.", nameof(script));
        }

        if (!Enum.IsDefined(exhaustion))
        {
            throw new ArgumentOutOfRangeException(nameof(exhaustion), exhaustion, "Unknown script exhaustion mode.");
        }

        _script = script;
        Exhaustion = exhaustion;
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>Address for the provider's <c>Endpoint</c>, for example <c>http://127.0.0.1:51234/</c>.</summary>
    public string Url => $"http://127.0.0.1:{Port}/";

    /// <summary>WebSocket address (<c>ws://127.0.0.1:port/</c>).</summary>
    public string WebSocketUrl => $"ws://127.0.0.1:{Port}/";

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Accepted connections (including broken ones and those that did not manage to send a request).</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>The immutable script exhaustion mode.</summary>
    public FaultyScriptExhaustion Exhaustion { get; }

    /// <summary>Number of declared script steps.</summary>
    public int ScriptLength => _script.Length;

    /// <summary>Steps selected at TCP accept, at most ScriptLength; includes connections whose HTTP request was never read.</summary>
    public int SelectedScriptSteps => Math.Min(Connections, ScriptLength);

    /// <summary>TCP connections beyond the number of steps, in both modes; this is not the number of HTTP requests read.</summary>
    public int ConnectionsBeyondScript => Math.Max(0, Connections - ScriptLength);

    /// <summary>HTTP requests read whose connection number is above ScriptLength, including WebSocket upgrade attempts; excludes WebSocket messages.</summary>
    public int RequestsBeyondScript => Requests.Count(request => request.Connection > ScriptLength);

    /// <summary>Received requests, in order.</summary>
    public IReadOnlyList<FaultyRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Bodies of the received HTTP requests (a shortcut for checking what the pipeline really sent).</summary>
    public IReadOnlyList<string> Bodies => [.. Requests.Where(r => !r.IsWebSocket).Select(r => r.Body)];

    /// <summary>
    /// Checks that the whole declared script was used, with no missing or extra TCP connections or HTTP requests read, also in RepeatLast mode.
    /// The state is read during the call; the test should first finish or await its own traffic (for example with WaitForRequestsAsync).
    /// This is not an atomic view of concurrent traffic, a drain or fence, or proof that a response was delivered or that no traffic follows.
    /// It is not called automatically by Dispose.
    /// </summary>
    public void VerifyScriptComplete()
    {
        var connections = Connections;
        var requests = Requests;
        var missingTcp = Math.Max(0, ScriptLength - connections);
        var missingParsed = ScriptLength - requests.Count(request => request.Connection <= ScriptLength);
        var extraTcp = Math.Max(0, connections - ScriptLength);
        var extraParsed = requests.Count(request => request.Connection > ScriptLength);
        if (missingTcp != 0 || missingParsed != 0 || extraTcp != 0 || extraParsed != 0)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
                $"The FaultyProvider script is not complete: MissingTcpSteps={missingTcp}, MissingScriptRequests={missingParsed}, ConnectionsBeyondScript={extraTcp}, RequestsBeyondScript={extraParsed}."));
        }
    }

    /// <summary>Waits until the server has received at least <paramref name="count"/> requests (by default at most 10 s).</summary>
    public async Task<IReadOnlyList<FaultyRequest>> WaitForRequestsAsync(int count = 1, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            Task next;
            lock (_requests)
            {
                if (_requests.Count >= count) return [.. _requests];
                next = (_received ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            await next.WaitAsync(limit.Token).ConfigureAwait(false);
        }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptSocketAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
                return;
            }

            var connection = Interlocked.Increment(ref _connections);
            var reply = connection > ScriptLength && Exhaustion == FaultyScriptExhaustion.FailOnExhaustion
                ? ExhaustedReply : _script[Math.Min(connection - 1, _script.Length - 1)];
            lock (_handlers)
            {
                _handlers.RemoveAll(t => t.IsCompleted);
                _handlers.Add(ServeAsync(socket, connection, reply));
            }
        }
    }

    private async Task ServeAsync(Socket socket, int connection, FaultyReply reply)
    {
        var stream = new NetworkStream(socket, ownsSocket: false);
        var keep = false;
        try
        {
            var (method, path, headers, body) = await ReadRequestAsync(stream, _stop.Token).ConfigureAwait(false);
            if (method.Length == 0)
            {
                return;   // the client disconnected before sending a request
            }

            var upgrade = headers.TryGetValue("Upgrade", out var value) && value.Equals("websocket", StringComparison.OrdinalIgnoreCase);
            var request = new FaultyRequest(connection, method, path, headers, body, upgrade && reply.What == FaultyReply.Kind.WebSocket);
            lock (_requests)
            {
                _requests.Add(request);
                // All observers can now see the request. Each checks its own target count.
                _received?.SetResult();
                _received = null;
            }
            if (reply.Delay > TimeSpan.Zero)
            {
                await Task.Delay(reply.Delay, _stop.Token).ConfigureAwait(false);
            }

            switch (reply.What)
            {
                case FaultyReply.Kind.Silent:
                    keep = Hold(socket);
                    return;
                case FaultyReply.Kind.Drop:
                    Reset(socket);
                    return;
                case FaultyReply.Kind.SilentAfterHeaders:
                    await WriteAsync(stream, $"HTTP/1.1 200 OK\r\nContent-Type: {reply.ContentType}\r\nConnection: close\r\n\r\n").ConfigureAwait(false);
                    keep = Hold(socket);
                    return;
                case FaultyReply.Kind.Status or FaultyReply.Kind.Body:
                    var reason = reply.StatusCode switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 429 => "Too Many Requests", _ => "Status" };
                    var retry = reply.RetryAfter is { } after
                        ? string.Create(CultureInfo.InvariantCulture, $"Retry-After: {Math.Ceiling(after.TotalSeconds):0}\r\n")
                        : "";
                    await WriteAsync(stream, string.Create(CultureInfo.InvariantCulture,
                        $"HTTP/1.1 {reply.StatusCode} {reason}\r\nContent-Type: {reply.ContentType}\r\nContent-Length: {reply.Payload.Length}\r\n{retry}Connection: close\r\n\r\n"))
                        .ConfigureAwait(false);
                    await stream.WriteAsync(reply.Payload, _stop.Token).ConfigureAwait(false);
                    break;
                case FaultyReply.Kind.Stream:
                    await WriteAsync(stream, $"HTTP/1.1 200 OK\r\nContent-Type: {reply.ContentType}\r\nConnection: close\r\n\r\n").ConfigureAwait(false);
                    foreach (var chunk in reply.Chunks.Take(reply.BreakAfter ?? int.MaxValue))
                    {
                        if (reply.ChunkDelay > TimeSpan.Zero)
                        {
                            await Task.Delay(reply.ChunkDelay, _stop.Token).ConfigureAwait(false);
                        }

                        await WriteAsync(stream, chunk).ConfigureAwait(false);
                    }

                    if (reply.Then == StreamEnd.Hold)
                    {
                        keep = Hold(socket);
                        return;
                    }

                    if (reply.Then == StreamEnd.Drop)
                    {
                        await Task.Delay(50, _stop.Token).ConfigureAwait(false);   // gives the client time to read the events already sent
                        Reset(socket);
                        return;
                    }

                    break;
                case FaultyReply.Kind.WebSocket when upgrade:
                    keep = await ServeWebSocketAsync(socket, stream, headers, request, reply).ConfigureAwait(false);
                    return;
                default:
                    // A WebSocket reply to a plain HTTP request: the client used the wrong address.
                    await WriteAsync(stream, "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").ConfigureAwait(false);
                    break;
            }

            socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or OperationCanceledException or WebSocketException
            or TimeoutException)
        {
            // TimeoutException: the client did not send back a WebSocket close within 5 s; the connection is closed below anyway.
        }
        finally
        {
            if (!keep)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                socket.Dispose();
            }
        }

        async Task WriteAsync(NetworkStream target, string text) =>
            await target.WriteAsync(Encoding.UTF8.GetBytes(text), _stop.Token).ConfigureAwait(false);
    }

    private async Task<bool> ServeWebSocketAsync(Socket socket, NetworkStream stream, IReadOnlyDictionary<string, string> headers, FaultyRequest request, FaultyReply reply)
    {
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
            (headers.TryGetValue("Sec-WebSocket-Key", out var key) ? key : "") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), _stop.Token).ConfigureAwait(false);
        var webSocket = System.Net.WebSockets.WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
        var enough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (reply.AfterClientMessages == 0)
        {
            enough.TrySetResult();
        }

        var pump = PumpAsync(webSocket, request, reply.AfterClientMessages, enough);
        await enough.Task.WaitAsync(_stop.Token).ConfigureAwait(false);
        foreach (var message in reply.Chunks.Take(reply.BreakAfter ?? int.MaxValue))
        {
            await webSocket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, endOfMessage: true, _stop.Token).ConfigureAwait(false);
        }

        switch (reply.Then)
        {
            case StreamEnd.Hold:
                lock (_handlers)
                {
                    _handlers.Add(pump);   // keeps recording client messages
                }

                return Hold(socket);
            case StreamEnd.Drop:
                await Task.Delay(50, _stop.Token).ConfigureAwait(false);
                Reset(socket);
                return true;
            default:
                await webSocket.CloseOutputAsync(reply.CloseStatus, reply.CloseDescription, _stop.Token).ConfigureAwait(false);
                await pump.WaitAsync(TimeSpan.FromSeconds(5), _stop.Token).ConfigureAwait(false);
                return false;
        }
    }

    private async Task PumpAsync(System.Net.WebSockets.WebSocket webSocket, FaultyRequest request, int needed, TaskCompletionSource enough)
    {
        var buffer = new byte[1 << 16];
        var message = new MemoryStream();
        try
        {
            while (webSocket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                var result = await webSocket.ReceiveAsync(buffer, _stop.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Text && request.AddMessage(Encoding.UTF8.GetString(message.ToArray())) >= needed)
                {
                    enough.TrySetResult();
                }

                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            enough.TrySetResult();
        }
    }

    private bool Hold(Socket socket)
    {
        lock (_held)
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                return false;
            }

            _held.Add(socket);   // open without a response until the end of the test
            return true;
        }
    }

    private static void Reset(Socket socket)
    {
        socket.LingerState = new LingerOption(true, 0);   // RST: a broken connection, not a normal end
        socket.Close();
    }

    /// <summary>Headers up to the blank line, then the body according to <c>Content-Length</c>.</summary>
    private static async Task<(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body)> ReadRequestAsync(
        NetworkStream stream, CancellationToken cancellationToken)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (head.Count < 4 || !(head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
        {
            if (await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 0)
            {
                return ("", "", new Dictionary<string, string>(), "");
            }

            head.Add(one[0]);
            if (head.Count > 64 * 1024)
            {
                throw new IOException("Request headers exceed 64 KiB.");
            }
        }

        var lines = Encoding.ASCII.GetString([.. head]).Split("\r\n");
        var start = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1).Where(l => l.Contains(':', StringComparison.Ordinal)))
        {
            var parts = line.Split(':', 2);
            headers[parts[0].Trim()] = parts[1].Trim();
        }

        var length = headers.TryGetValue("Content-Length", out var value) ? int.Parse(value, CultureInfo.InvariantCulture) : 0;
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        return (start[0], start.Length > 1 ? start[1] : "/", headers, Encoding.UTF8.GetString(body));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _stop.Cancel();
        _listener.Stop();
        lock (_held)
        {
            foreach (var socket in _held)
            {
                socket.Dispose();
            }

            _held.Clear();
        }

        // Connection handlers still in progress may need the stop token.
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

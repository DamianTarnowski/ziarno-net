using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// Realtime GA voice sessions on a raw <see cref="ClientWebSocket"/>: OpenAI
/// <c>wss://api.openai.com/v1/realtime?model=…</c> with the <c>Authorization: Bearer</c> header, Azure
/// <c>wss://&lt;resource&gt;/openai/v1/realtime?model=&lt;deployment&gt;</c> with the <c>api-key</c> header. Session setup completes only
/// after the configuration is confirmed (<c>session.updated</c>): a rejected voice, transcription model or parameter is a setup
/// error (Ziarno then moves to the next model of the task), not a silent error in the middle of a conversation.
/// </summary>
internal sealed class OpenAIRealtimeClient(OpenAISettings settings, ILogger logger, OpenAIRealtimeBrowser? calls = null) : IRealtimeClient
{
    public async Task<IRealtimeClientSession> CreateSessionAsync(RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new RealtimeSessionOptions();
        var model = options.Model is { Length: > 0 } m ? m
            : throw new InvalidOperationException("Ziarno.OpenAI realtime: missing RealtimeSessionOptions.Model (model or deployment identifier).");

        // Side channel: attach to the browser's WebRTC call instead of starting a new conversation.
        var callId = (options as ZiarnoRealtimeSessionOptions)?.CallId;
        if (callId is not null && !OpenAIRealtimeProtocol.IsCallId(callId))
        {
            throw new ArgumentException($"Ziarno.OpenAI realtime: invalid call identifier '{callId}'.", nameof(options));
        }

        var uri = RealtimeUri(settings, model, callId);
        var socket = new ClientWebSocket();
        var session = new OpenAIRealtimeSession(socket, settings, model, options, logger)
        {
            CallId = callId,
            Hangup = callId is null || calls is null ? null : token => calls.HangupCallAsync(callId, model, token),
        };
        try
        {
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            if (settings.IsAzure && !settings.UsesApplicationTokens)
            {
                socket.Options.SetRequestHeader("api-key", settings.ApiKey);
            }
            else
            {
                var bearer = await settings.GetBearerTokenAsync(cancellationToken).ConfigureAwait(false);
                socket.Options.SetRequestHeader("Authorization", "Bearer " + bearer);
            }

            await session.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// WebSocket address derived from the provider's base address (<c>https://…/v1/</c> → <c>wss://…/v1/realtime?model=…</c>); the side
    /// channel uses <c>wss://…/v1/realtime?call_id=…</c> (the call already has its model).
    /// </summary>
    internal static Uri RealtimeUri(OpenAISettings settings, string model, string? callId = null)
    {
        var builder = new UriBuilder(new Uri(settings.BaseUri, "realtime"))
        {
            Scheme = settings.BaseUri.Scheme == Uri.UriSchemeHttp ? "ws" : "wss",
            Query = callId is null ? "model=" + Uri.EscapeDataString(model) : "call_id=" + Uri.EscapeDataString(callId),
        };
        return builder.Uri;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

/// <summary>
/// One session: sending (one message at a time, because <see cref="ClientWebSocket"/> does not allow concurrent sends) and receiving as
/// a stream of messages. A <c>response.create</c> sent during a response waits for that response to end: the MEAI tool loop sends the
/// function result and the request for a response right after <c>response.output_item.done</c>, and the provider rejects a second
/// response in progress with the <c>conversation_already_has_active_response</c> error.
/// </summary>
internal sealed partial class OpenAIRealtimeSession : IRealtimeClientSession
{
    private readonly ClientWebSocket _socket;
    private readonly OpenAISettings _settings;
    private readonly string _model;
    private readonly ILogger _logger;
    private static readonly TimeSpan StartedFrameGrace = TimeSpan.FromSeconds(5);

    /// <summary>How long a frame may wait for a server that takes nothing; a dead network path is found sooner by the connection itself.</summary>
    internal TimeSpan FrameTimeout { get; set; } = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly Queue<RealtimeServerMessage> _ready = new();   // read but not handed over yet; outlives a reader that stops at a call
    private readonly OpenAIRealtimeCalls _calls;
    private readonly List<JsonObject> _deferred = [];
    private bool _responseActive;

    // event_id of the last response.create sent, until response.created arrives. When the provider rejects the request with an error that
    // carries this identifier, no response was created and the "busy" state must be released (otherwise later requests would wait forever).
    private string? _pendingCreate;

    // The requests for a response sent and not refused so far, kept after response.created as well: that event may belong to a response
    // started by VAD, and our request then comes back with the error conversation_already_has_active_response and has to be repeated after
    // that response ends. Nothing says which response answers which request, so the oldest entries leave when the list is full.
    private readonly List<JsonObject> _sentCreates = [];
    private const int MaxSentCreates = 16;

    /// <summary>Another response ended after the last request was sent, so an "already has an active response" refusal that arrives now is out of date.</summary>
    private bool _doneSinceCreate;
    private int _disposed;

    public OpenAIRealtimeSession(ClientWebSocket socket, OpenAISettings settings, string model, RealtimeSessionOptions options, ILogger logger)
    {
        _socket = socket;
        _settings = settings;
        _model = model;
        _logger = logger;
        _calls = new OpenAIRealtimeCalls(settings.ProviderName, model);
        _options = [(null, options)];
    }

    private const int MaxKeptUpdates = 16;

    // The settings that the provider confirmed or has not refused yet; the last one is in force.
    private readonly List<(string? Update, RealtimeSessionOptions Options)> _options;

    public RealtimeSessionOptions? Options
    {
        get
        {
            lock (_options)
            {
                return _options[^1].Options;
            }
        }
    }

    /// <summary>Browser WebRTC call that the side channel is attached to; null for a regular session.</summary>
    internal string? CallId { get; init; }

    /// <summary>Hangs up the browser call when the side channel closes (fail-closed: the conversation does not continue without server supervision).</summary>
    internal Func<CancellationToken, Task>? Hangup { get; init; }

    /// <summary>
    /// Connects, waits for <c>session.created</c>, sends the configuration and waits for <c>session.updated</c>, or throws
    /// <see cref="LlmException"/>. The side channel does not receive <c>session.created</c> (the session already exists; checked in
    /// November 2026), so it sends the configuration right away.
    /// </summary>
    internal async Task ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (_settings.PrivateNetworkPolicy is { } privatePolicy)
            {
                await ProviderWebSockets.ConnectAsync(_socket, uri, privatePolicy, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ProviderWebSockets.ConnectAsync(_socket, uri, cancellationToken).ConfigureAwait(false);   // fast TCP connect
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && PrivateNetworkBlockedException.Find(ex) is { } blocked)
        {
            throw new LlmException(
                LlmErrorKind.InvalidRequest,
                $"{_settings.ProviderName} ({_model}) realtime: {blocked.Message}",
                _settings.ProviderName,
                _model,
                providerCode: LlmException.PrivateNetworkBlockedCode,
                innerException: ex);
        }
        catch (WebSocketException ex) when (!cancellationToken.IsCancellationRequested)
        {
            var status = (int)_socket.HttpStatusCode;
            var kind = status > 0 ? ProviderHttp.KindForStatus(status) : LlmErrorKind.Unavailable;
            var hint = status == 404 ? $" Check that the model/deployment '{_model}' exists and supports realtime." : "";
            throw new LlmException(
                kind,
                $"{_settings.ProviderName} ({_model}) realtime: connection rejected{(status > 0 ? $" ({status})" : "")}: {ex.Message}{hint}",
                _settings.ProviderName,
                _model,
                status > 0 ? status : null,
                retryAfter: RetryAfter(_socket.HttpResponseHeaders),
                innerException: ex);
        }

        var connected = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        if (CallId is null)
        {
            await WaitForAsync("session.created", cancellationToken).ConfigureAwait(false);
        }

        var created = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        var update = OpenAIRealtimeProtocol.SessionUpdate(Options!);
        await SendEventAsync(CallId is null ? update : OpenAIRealtimeProtocol.WithoutVoice(update), cancellationToken).ConfigureAwait(false);
        await WaitForAsync("session.updated", cancellationToken).ConfigureAwait(false);
        if (CallId is null && Options is ZiarnoRealtimeSessionOptions { Continuation.History: { Length: > 0 } history })
        {
            // The transcript of the conversation being taken over goes in as a user item, without asking for a response; in the instructions it would carry more weight than it should.
            foreach (var item in OpenAIRealtimeProtocol.ClientEvents(new CreateConversationItemRealtimeClientMessage(
                new RealtimeConversationItem([new TextContent(history)], role: ChatRole.User))))
            {
                await SendEventAsync(item, cancellationToken).ConfigureAwait(false);
            }
        }

        // Setup phases in the log: connection (DNS, TCP, TLS, upgrade), session.created, configuration confirmation. When failover is slow,
        // the log shows which phase takes the time.
        LogConnectPhases(_logger, _settings.ProviderName, _model, (long)connected.TotalMilliseconds, (long)created.TotalMilliseconds,
            (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task WaitForAsync(string eventType, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var document = await ReceiveAsync(cancellationToken).ConfigureAwait(false)
                ?? throw ClosedDuringHandshake();
            var root = document.RootElement;
            var type = OpenAIRealtimeProtocol.Str(root, "type");
            if (type == "error" && root.TryGetProperty("error", out var error))
            {
                var failure = OpenAIErrors.FromErrorObject(error, _settings.ProviderName, _model);
                throw new LlmException(
                    failure.Kind is LlmErrorKind.Unknown or LlmErrorKind.ServerError ? LlmErrorKind.InvalidRequest : failure.Kind,
                    $"{failure.Message} (realtime session configuration rejected)",
                    _settings.ProviderName,
                    _model,
                    providerCode: failure.ProviderCode)
                {
                    ProviderMessage = failure.ProviderMessage,
                    ProviderStatus = failure.ProviderStatus,
                    IsProviderBillingFailure = failure.IsProviderBillingFailure,
                };
            }

            foreach (var ready in FinishedResponse.Announce(_calls.Apply(OpenAIRealtimeProtocol.ServerMessage(root))))
            {
                _ready.Enqueue(ready);
            }

            if (type == eventType)
            {
                return;
            }
        }
    }

    private LlmException ClosedDuringHandshake()
    {
        var description = _socket.CloseStatusDescription ?? "";
        var kind = IsQuotaClose(description)
            ? LlmErrorKind.QuotaExhausted
            : description.Contains("auth", StringComparison.OrdinalIgnoreCase) || description.Contains("key", StringComparison.OrdinalIgnoreCase)
                ? LlmErrorKind.Unauthorized
                : LlmErrorKind.InvalidRequest;
        return new LlmException(
            kind,
            $"{_settings.ProviderName} ({_model}) realtime: the provider closed the connection during session setup ({_socket.CloseStatus} {description}).",
            _settings.ProviderName,
            _model)
        {
            IsProviderBillingFailure = kind == LlmErrorKind.QuotaExhausted,
        };
    }

    /// <summary>
    /// Exhausted funds given as the reason for closing the socket: a billing code (<c>insufficient_quota</c>) or its description. A close
    /// carries no error object, so without this the fallback and <c>StopOnBillingFailure</c> would see an ordinary bad request.
    /// </summary>
    internal static bool IsQuotaClose(string? description) =>
        description is { Length: > 0 }
        && (description.Split([' ', '.', ',', ':', ';', '(', ')', '[', ']', '=', '/', '"', '\''], StringSplitOptions.RemoveEmptyEntries).Any(OpenAIErrors.IsQuotaCode)
            || description.Contains("exceeded your current quota", StringComparison.OrdinalIgnoreCase));

    public async Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message is not SessionUpdateRealtimeClientMessage { Options: { } options } update)
        {
            await SendEventsAsync(message, cancellationToken).ConfigureAwait(false);
            return;
        }

        var kept = (update.MessageId, options);
        try
        {
            // Settings that wait for another message to go out are not in force yet; the answer to these may come before the send returns.
            await SendEventsAsync(message, cancellationToken, () =>
            {
                lock (_options)
                {
                    _options.Add(kept);
                    if (_options.Count > MaxKeptUpdates)
                    {
                        _options.RemoveAt(0);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch
        {
            lock (_options)
            {
                if (_options.Count > 1)
                {
                    _options.Remove(kept);   // not sent, so the earlier settings are still in force
                }
            }

            throw;
        }
    }

    /// <summary>Sends the events of a message; <paramref name="sending"/> runs when its turn comes, right before it goes out.</summary>
    private async Task SendEventsAsync(RealtimeClientMessage message, CancellationToken cancellationToken, Action? sending = null)
    {
        foreach (var raw in OpenAIRealtimeProtocol.ClientEvents(message))
        {
            var node = CallId is not null && message is SessionUpdateRealtimeClientMessage ? OpenAIRealtimeProtocol.WithoutVoice(raw) : raw;
            var create = node["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name == "response.create";
            if (create)
            {
                lock (_stateLock)
                {
                    if (_responseActive)
                    {
                        // Two tool calls in one response mean two requests for a response from the MEAI loop; once the current one ends, a single request
                        // is enough (it sees both results), and a second identical one would produce a redundant, paid response.
                        if (!_deferred.Any(d => JsonNode.DeepEquals(WithoutEventId(d), WithoutEventId(node))))
                        {
                            _deferred.Add(node);
                        }

                        continue;
                    }

                    // Busy immediately, not only after response.created, so that two requests sent back to back also wait.
                    Sending(node);
                }
            }

            try
            {
                await SendEventAsync(node, cancellationToken, sending).ConfigureAwait(false);
                sending = null;
            }
            catch when (create)
            {
                // The request was not sent and there will be no response, so the "busy" state must not block later requests.
                NotSent(node);
                throw;
            }
        }
    }

    /// <summary>Records a request for a response that is about to be sent; called under <see cref="_stateLock"/>.</summary>
    private void Sending(JsonObject create)
    {
        _responseActive = true;
        _pendingCreate = EnsureEventId(create);
        _doneSinceCreate = false;
        _sentCreates.Add(create);
        if (_sentCreates.Count > MaxSentCreates)
        {
            _sentCreates.RemoveAt(0);
        }
    }

    private void NotSent(JsonObject create)
    {
        lock (_stateLock)
        {
            _responseActive = false;
            _pendingCreate = null;
            _sentCreates.Remove(create);
        }
    }

    private static JsonObject WithoutEventId(JsonObject node)
    {
        var copy = (JsonObject)node.DeepClone();
        copy.Remove("event_id");
        return copy;
    }

    private async Task SendEventAsync(JsonObject node, CancellationToken cancellationToken, Action? sending = null)
    {
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            sending?.Invoke();

            // Cancelling a send in progress aborts the whole connection, which cannot be resumed. A caller that gives up (a muted microphone)
            // must not end the conversation, so a started frame gets a moment to finish.
            using var limit = new CancellationTokenSource(FrameTimeout);
            await using var grace = cancellationToken.Register(() => limit.CancelAfter(StartedFrameGrace));
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            throw new LlmException(
                LlmErrorKind.Unavailable,
                $"{_settings.ProviderName} ({_model}) realtime: send failed: {ex.Message}",
                _settings.ProviderName,
                _model,
                innerException: ex);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            while (_ready.TryDequeue(out var ready))
            {
                try
                {
                    yield return ready;
                }
                finally
                {
                    // The next deferred request goes out only after the session has settled this response: a limit closes the session, and
                    // then nothing more may be ordered. Also when the consumer stops reading here, so that a later reader is not stuck.
                    if (ready.Type == RealtimeServerMessageType.ResponseDone)
                    {
                        await FlushDeferredAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }

            JsonDocument? document;
            var closedByUs = false;
            try
            {
                document = await ReceiveAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException && Volatile.Read(ref _disposed) == 0 && !cancellationToken.IsCancellationRequested)
            {
                throw new LlmException(
                    LlmErrorKind.Unavailable,
                    $"{_settings.ProviderName} ({_model}) realtime: connection dropped: {ex.Message}",
                    _settings.ProviderName,
                    _model,
                    innerException: ex);
            }
            catch (Exception) when (Volatile.Read(ref _disposed) == 1)
            {
                // The session was closed (by the application or a Ziarno limit): end of the stream, not an error.
                document = null;
                closedByUs = true;
            }

            if (closedByUs)
            {
                yield break;
            }

            if (document is null)
            {
                if (_socket.CloseStatus is { } status && status != WebSocketCloseStatus.NormalClosure && Volatile.Read(ref _disposed) == 0)
                {
                    var quota = IsQuotaClose(_socket.CloseStatusDescription);
                    throw new LlmException(
                        quota ? LlmErrorKind.QuotaExhausted : status == WebSocketCloseStatus.PolicyViolation ? LlmErrorKind.InvalidRequest : LlmErrorKind.Unavailable,
                        $"{_settings.ProviderName} ({_model}) realtime: the provider closed the session ({status} {_socket.CloseStatusDescription}).",
                        _settings.ProviderName,
                        _model)
                    {
                        IsProviderBillingFailure = quota,
                    };
                }

                yield break;
            }

            RealtimeServerMessage message;
            using (document)
            {
                message = OpenAIRealtimeProtocol.ServerMessage(document.RootElement);
            }

            // The end of a response confirms its calls, and they come out before it: a request for the next response made by the tool loop then
            // still waits for this response, as with every other event of a response in progress.
            foreach (var item in FinishedResponse.Announce(_calls.Apply(message)))
            {
                _ready.Enqueue(item);
            }

            if (message.Type == RealtimeServerMessageType.ResponseCreated)
            {
                lock (_stateLock)
                {
                    _responseActive = true;
                    _pendingCreate = null;
                    _doneSinceCreate = false;
                }
            }
            else if (message is ErrorRealtimeServerMessage refused && RequeueRefusedCreate(refused, out var finished))
            {
                // The request is back in the queue and goes out after the response in progress ends. When that end came before the refusal, it goes
                // out right away: there would be no further response.done, and the queue would be stuck until the end of the conversation.
                if (finished)
                {
                    await FlushDeferredAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            else if (message is ErrorRealtimeServerMessage { OriginatingMessageId: { } failed })
            {
                lock (_options)
                {
                    var index = _options.FindLastIndex(o => o.Update == failed);
                    if (index >= 0 && _options.Count > 1)
                    {
                        _options.RemoveAt(index);   // a refused change of the settings: the earlier ones are still in force
                    }
                }

                if (RejectedCreate(failed))
                {
                    // The request was rejected (e.g. an invalid parameter), so the next deferred one can go.
                    await FlushDeferredAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The response in progress is over: sends the next deferred request, unless the session has been closed.</summary>
    private async Task FlushDeferredAsync(CancellationToken cancellationToken)
    {
        JsonObject? next;
        lock (_stateLock)
        {
            _doneSinceCreate = true;
            if (Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            if (_deferred.Count == 0)
            {
                _responseActive = false;
                return;
            }

            // One request at a time: the others wait for this response to end.
            next = _deferred[0];
            _deferred.RemoveAt(0);
            Sending(next);
        }

        LogDeferredSent(_logger, _settings.ProviderName, _model);
        try
        {
            await SendEventAsync(next, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is LlmException or OperationCanceledException)
        {
            // The next receive reports the dropped connection.
            NotSent(next);
            LogDeferredFailed(_logger, _settings.ProviderName, _model, ex.Message);
        }
    }

    /// <summary>
    /// The provider rejected the request because another response is already in progress (started by VAD before we read about it): the request
    /// returns to the front of the queue and goes out after that response ends. Otherwise the user would never hear the tool result.
    /// </summary>
    private bool RequeueRefusedCreate(ErrorRealtimeServerMessage error, out bool finished)
    {
        finished = false;
        if (error.Error?.ErrorCode != "conversation_already_has_active_response" || error.OriginatingMessageId is not { } id)
        {
            return false;
        }

        lock (_stateLock)
        {
            var index = _sentCreates.FindIndex(c => string.Equals((string?)c["event_id"], id, StringComparison.Ordinal));
            if (index < 0)
            {
                return false;
            }

            // The provider answers the requests in order, so the ones sent before the refused one have been accepted.
            var create = _sentCreates[index];
            _sentCreates.RemoveRange(0, index + 1);
            if (string.Equals(_pendingCreate, id, StringComparison.Ordinal))
            {
                _pendingCreate = null;
            }

            finished = _doneSinceCreate;
            _responseActive = true;
            if (!_deferred.Any(d => JsonNode.DeepEquals(WithoutEventId(d), WithoutEventId(create))))
            {
                _deferred.Insert(0, create);
            }

            return true;
        }
    }

    private bool RejectedCreate(string eventId)
    {
        lock (_stateLock)
        {
            _sentCreates.RemoveAll(c => string.Equals((string?)c["event_id"], eventId, StringComparison.Ordinal));
            return _pendingCreate is not null && string.Equals(_pendingCreate, eventId, StringComparison.Ordinal);
        }
    }

    private static string EnsureEventId(JsonObject node)
    {
        if (node["event_id"] is JsonValue value && value.TryGetValue<string>(out var id) && id.Length > 0)
        {
            return id;
        }

        id = "ziarno_" + Guid.NewGuid().ToString("N");
        node["event_id"] = id;
        return id;
    }

    private const int MaxMessageBytes = 16 * 1024 * 1024;

    /// <summary>One event (frames joined together), or null when the provider has closed the connection.</summary>
    private async Task<JsonDocument?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var message = new MemoryStream();
            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes)
                {
                    throw new LlmException(LlmErrorKind.ServerError, $"{_settings.ProviderName} ({_model}) realtime: a provider message is larger than 16 MB.",
                        _settings.ProviderName, _model);
                }

                if (result.EndOfMessage)
                {
                    try
                    {
                        return ZiarnoJson.ParseDocument(message.GetBuffer().AsMemory(0, (int)message.Length));
                    }
                    catch (JsonException ex)
                    {
                        throw ProviderHttp.InvalidJson("a realtime message", message.Length, ex, _settings.ProviderName, _model);
                    }
                }
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is WebSocketException or ObjectDisposedException)
        {
            // A cancellation that hit the end of the previous receive broke the socket only after it. It is still a cancellation, not a provider failure.
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static TimeSpan? RetryAfter(IReadOnlyDictionary<string, IEnumerable<string>>? headers)
    {
        if (headers is null)
        {
            return null;
        }

        foreach (var (name, values) in headers)
        {
            if (string.Equals(name, "retry-after", StringComparison.OrdinalIgnoreCase)
                && values.FirstOrDefault() is { } value
                && double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                && double.IsFinite(seconds) && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds)
            {
                return TimeSpan.FromSeconds(seconds);
            }
        }

        return null;
    }

    /// <summary>For tests: drops the connection the way the network would.</summary>
    internal void DropConnectionForTest() => _socket.Abort();

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this
        : serviceKey is UnreadMessages.Key && serviceType == typeof(Func<IReadOnlyList<RealtimeServerMessage>>)
            ? new Func<IReadOnlyList<RealtimeServerMessage>>(TakeUnread)
            : null;

    // An existing call can report usage before it acknowledges the new session settings.
    private IReadOnlyList<RealtimeServerMessage> TakeUnread()
    {
        if (Volatile.Read(ref _disposed) == 0) return [];
        var remaining = _ready.ToArray();
        _ready.Clear();
        return remaining;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (_socket.State == WebSocketState.Open && await _sendLock.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false))
        {
            // Under the send semaphore: ClientWebSocket does not allow closing while another send is in progress.
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "session ended", timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                // Best-effort close; the socket is released below anyway.
            }
            finally
            {
                _sendLock.Release();
            }
        }

        // The send semaphore is not disposed: a concurrent send at the moment of closing gets a socket error, not ObjectDisposedException.
        _socket.Abort();
        _socket.Dispose();

        if (Hangup is { } hangup)
        {
            // The end of the side channel (a Ziarno limit, the application, a failed attach) also ends the browser conversation; otherwise it
            // would continue without tools, cost tracking and limits. The provider reports a call already ended by the browser as 404.
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await hangup(timeout.Token).ConfigureAwait(false);
                LogHungUp(_logger, _settings.ProviderName, _model, CallId!);
            }
            catch (Exception ex) when (ex is LlmException or OperationCanceledException or HttpRequestException or ObjectDisposedException or InvalidOperationException)
            {
                LogHangupFailed(_logger, _settings.ProviderName, _model, CallId!, ex.Message);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Provider} ({Model}) realtime: connected after {ConnectedMs} ms, session.created after {CreatedMs} ms, session.updated after {UpdatedMs} ms")]
    private static partial void LogConnectPhases(ILogger logger, string provider, string model, long connectedMs, long createdMs, long updatedMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Provider} ({Model}) realtime: call {CallId} hung up after the side channel closed")]
    private static partial void LogHungUp(ILogger logger, string provider, string model, string callId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}) realtime: hangup of call {CallId} failed: {Error}")]
    private static partial void LogHangupFailed(ILogger logger, string provider, string model, string callId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}) realtime: a deferred response request was not sent: {Error}")]
    private static partial void LogDeferredFailed(ILogger logger, string provider, string model, string error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Provider} ({Model}) realtime: deferred response request sent (the previous response has ended)")]
    private static partial void LogDeferredSent(ILogger logger, string provider, string model);
}

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Where and how Gemini Live connects: Vertex (<c>wss://aiplatform.eu.rep.googleapis.com/ws/google.cloud.aiplatform.v1.LlmBidiService/BidiGenerateContent</c>,
/// OAuth token from ADC + <c>x-goog-user-project</c>, model <c>projects/…/locations/…/publishers/google/models/…</c>) or the Gemini API
/// (<c>wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent</c>,
/// key in the <c>x-goog-api-key</c> header, model <c>models/…</c>).
/// </summary>
internal sealed record GeminiLiveEndpoint(
    string ProviderName,
    Uri Uri,
    Func<string, string> ModelPath,
    Func<ClientWebSocketOptions, CancellationToken, Task> AuthorizeAsync,
    GeminiLiveSettings Settings,
    PrivateNetworkPolicyOptions? PrivateNetworkPolicy = null)
{
    /// <summary>
    /// Gemini API: a conversation has one connection at a time, and a resumed one keeps the instructions and tools it started with, whatever
    /// the new <c>setup</c> says (live runs of 2026-12-24).
    /// </summary>
    public bool KeepsFirstSetup { get; init; }
}

/// <summary>
/// Gemini Live voice sessions on a raw <see cref="ClientWebSocket"/>. Session setup ends after <c>setupComplete</c>;
/// a rejected configuration (Gemini closes the connection with a description, e.g. 1007) is a setup error, so Ziarno moves on to the
/// next model of the task.
/// </summary>
internal sealed class GeminiLiveClient(GeminiLiveEndpoint endpoint, ILogger logger) : IRealtimeClient
{
    public async Task<IRealtimeClientSession> CreateSessionAsync(RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new RealtimeSessionOptions();
        var model = options.Model is { Length: > 0 } m ? m
            : throw new InvalidOperationException("Ziarno.Google realtime: RealtimeSessionOptions.Model (Live model name) is missing.");
        if (options is ZiarnoRealtimeSessionOptions { CallId: not null })
        {
            throw new NotSupportedException("Ziarno.Google realtime: Gemini Live has no side channel to a browser connection (CallId) — only OpenAI and Azure do.");
        }

        var session = new GeminiLiveSession(endpoint, model, options, logger);
        try
        {
            await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this
        : serviceKey is null && serviceType == typeof(GeminiLiveEndpoint) ? endpoint
        : null;

    public void Dispose()
    {
    }
}

/// <summary>
/// A single Gemini Live conversation. Besides translating events (<see cref="GeminiLiveTranslator"/>), the session:
/// <list type="bullet">
/// <item>keeps the latest resumption handle (<c>sessionResumptionUpdate</c>) and on <c>goAway</c> (Vertex closes the connection after about
/// 10 min) switches to a new connection in the next pause between turns (at the latest just before <c>timeLeft</c>), or immediately after
/// an unexpected drop; the model remembers the conversation, the application receives
/// <see cref="ZiarnoRealtimeMessageTypes.SessionResumed"/>, and its <see cref="IRealtimeClientSession"/>
/// keeps working (sends issued during the switch wait for the new connection);</item>
/// <item>in push-to-talk mode collects audio until commit and sends it between <c>activityStart</c> and <c>activityEnd</c>
/// (clearing before commit sends nothing, like <c>input_audio_buffer.clear</c>);</item>
/// <item>sends user text from <c>CreateConversationItem</c> only on <c>CreateResponse</c> (Gemini responds to every
/// input by itself), and function results together, once all results of a given call have arrived (Gemini requires the function name in
/// them, which Ziarno remembers from <c>toolCall</c>).</item>
/// </list>
/// </summary>
internal sealed partial class GeminiLiveSession : IRealtimeClientSession
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const int MaxManualAudioBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan ReconnectWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SetupWait = TimeSpan.FromSeconds(15);   // shorter than ReconnectWait: after settings that were refused, the waiting messages still make it to the old connection
    private static readonly TimeSpan StartedMessageGrace = TimeSpan.FromSeconds(5);

    /// <summary>How long one frame may wait for a server that takes nothing; a dead network path is found sooner by the connection itself.</summary>
    internal TimeSpan FrameTimeout { get; set; } = TimeSpan.FromSeconds(60);

    private readonly GeminiLiveEndpoint _endpoint;
    private readonly string _model;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _sendOrder = new(1, 1);   // the queue of messages: those that wait for a new connection go out in the order of the calls
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);
    private readonly Lock _state = new();
    private readonly GeminiLiveTranslator _translator;

    // The translator is called by the receive loop, but also on reconfiguration (setupComplete of a new connection) and on interruption by the application.
    private readonly Lock _translatorLock = new();
    private readonly ConditionalWeakTable<ClientWebSocket, ResponseCreatedRealtimeServerMessage> _interruptedTurns = new();
    private readonly Queue<RealtimeServerMessage> _ready = new();   // read but not handed over yet; outlives a reader that stops at a call
    private readonly List<(byte[] Data, int Rate)> _manualAudio = [];
    private readonly List<(PendingItem? Item, string Text)> _pendingText = [];
    private readonly List<(PendingItem Item, string CallId, JsonObject Response)> _pendingResults = [];
    private ClientWebSocket? _socket;
    private ClientWebSocket? _latest;   // the last connection; stays also after the session is closed, which takes _socket away
    private TaskCompletionSource _swapped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _manualBytes;
    private int _pendingCommits;
    private int _lastRate;
    private int _reconnecting;
    private string? _handle;
    private bool _goAway;
    private Timer? _goAwayTimer;
    private bool _holdSends;          // a planned switch after goAway
    private int _settingsChanges;   // includes changes waiting behind an automatic resumption
    private int _stops;               // how many times the application has stopped the current response; under _translatorLock
    private int _disposed;
    private readonly CancellationTokenSource _closing = new();   // a closed session opens no new connections

    /// <summary>Margin before the end of the connection announced in <c>goAway.timeLeft</c>; without that field <see cref="GoAwayDefault"/> applies.</summary>
    private static readonly TimeSpan GoAwayMargin = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan GoAwayDefault = TimeSpan.FromSeconds(5);

    public GeminiLiveSession(GeminiLiveEndpoint endpoint, string model, RealtimeSessionOptions options, ILogger logger)
    {
        _endpoint = endpoint;
        _model = model;
        _logger = logger;
        Options = options;

        // Ziarno numbers the identifiers from 1, and a second Gemini session of the same conversation must not repeat those of the first.
        _translator = options is ZiarnoRealtimeSessionOptions { Continuation: not null }
            ? new GeminiLiveTranslator($"gemini_{Guid.NewGuid().ToString("N")[..8]}_")
            : new GeminiLiveTranslator();
    }

    public RealtimeSessionOptions? Options { get; private set; }

    /// <summary>How many times the session moved to a new connection.</summary>
    public int Resumptions { get; private set; }

    private bool Manual => GeminiLiveProtocol.IsManual((Options as ZiarnoRealtimeSessionOptions)?.TurnDetection, Options?.VoiceActivityDetection);

    private bool Resumable
    {
        get
        {
            lock (_state)
            {
                return _endpoint.Settings.Resumption && _handle is not null;
            }
        }
    }

    /// <summary>Connects and waits for <c>setupComplete</c>, or throws <see cref="LlmException"/>.</summary>
    internal async Task ConnectAsync(CancellationToken cancellationToken)
    {
        WarnAboutRequiredTool(Options!);
        var (socket, setup) = await OpenAsync(Options!, resumeHandle: null, cancellationToken).ConfigureAwait(false);
        _latest = _socket = socket;
        lock (_translatorLock)
        {
            Queue([.. setup.SelectMany(root => Translate(root))]);
        }
    }

    /// <summary>
    /// A new socket and its messages up to <c>setupComplete</c>, not translated yet: until the sockets are swapped, the translator describes the conversation on the old one.
    /// </summary>
    private async Task<(ClientWebSocket Socket, List<JsonElement> Setup)> OpenAsync(
        RealtimeSessionOptions options, string? resumeHandle, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            await _endpoint.AuthorizeAsync(socket.Options, cancellationToken).ConfigureAwait(false);
            try
            {
                if (_endpoint.PrivateNetworkPolicy is { } privatePolicy)
                {
                    await ProviderWebSockets.ConnectAsync(socket, _endpoint.Uri, privatePolicy, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await ProviderWebSockets.ConnectAsync(socket, _endpoint.Uri, cancellationToken).ConfigureAwait(false);   // fast TCP connect
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && PrivateNetworkBlockedException.Find(ex) is { } blocked)
            {
                throw new LlmException(
                    LlmErrorKind.InvalidRequest,
                    $"{_endpoint.ProviderName} ({_model}) realtime: {blocked.Message}",
                    _endpoint.ProviderName,
                    _model,
                    providerCode: LlmException.PrivateNetworkBlockedCode,
                    innerException: ex);
            }
            catch (WebSocketException ex) when (!cancellationToken.IsCancellationRequested)
            {
                var status = (int)socket.HttpStatusCode;
                var kind = status > 0 ? ProviderHttp.KindForStatus(status) : LlmErrorKind.Unavailable;
                var hint = status == 404 ? $" Check the model \"{_model}\" and the Live location (Vertex: eu, us, us-central1, europe-west4 — not global)." : "";
                throw new LlmException(
                    kind,
                    $"{_endpoint.ProviderName} ({_model}) realtime: connection rejected{(status > 0 ? $" ({status})" : "")}: {ex.Message}{hint}",
                    _endpoint.ProviderName,
                    _model,
                    status > 0 ? status : null,
                    innerException: ex);
            }

            var setup = GeminiLiveProtocol.Setup(options, _endpoint.ModelPath(_model), _endpoint.Settings, resumeHandle);
            await socket.SendAsync(Encoding.UTF8.GetBytes(setup.ToJsonString()), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            var early = new List<JsonElement>();
            while (true)
            {
                using var document = await ReceiveAsync(socket, cancellationToken).ConfigureAwait(false) ?? throw ClosedDuringSetup(socket);
                Observer?.Invoke(document.RootElement);
                early.Add(document.RootElement.Clone());
                if (document.RootElement.TryGetProperty("setupComplete", out _))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (socket, early);
                }
            }
        }
        catch
        {
            socket.Abort();
            socket.Dispose();
            throw;
        }
    }

    private const string AlreadyConnectedCode = "session_already_connected";

    private LlmException ClosedDuringSetup(ClientWebSocket socket)
    {
        var description = socket.CloseStatusDescription ?? "";
        var kind = CloseKind(description);
        return new LlmException(
            kind,
            $"{_endpoint.ProviderName} ({_model}) realtime: the provider closed the connection during session setup ({socket.CloseStatus} {description}).",
            _endpoint.ProviderName,
            _model,
            providerCode: description.Contains("already connected", StringComparison.OrdinalIgnoreCase) ? AlreadyConnectedCode : null)
        {
            IsProviderBillingFailure = kind == LlmErrorKind.QuotaExhausted,
        };
    }

    /// <summary>
    /// Reason for closing the socket during session setup. An exceeded limit and disabled billing are not bad credentials: Google's description
    /// of a limit also mentions billing ("exceeded your current quota, please check your plan and billing details") and does not say whether
    /// it is a per-minute or a daily limit, so, like a 429 without details (<see cref="GoogleErrors"/>), it stays transient.
    /// </summary>
    internal static LlmErrorKind CloseKind(string description)
    {
        bool Has(string text) => description.Contains(text, StringComparison.OrdinalIgnoreCase);
        return Has("quota") || Has("RESOURCE_EXHAUSTED") ? LlmErrorKind.RateLimited
            : Has("billing") ? LlmErrorKind.QuotaExhausted
            : Has("permission") || Has("API key") || Has("unauthenticated") ? LlmErrorKind.Unauthorized
            : LlmErrorKind.InvalidRequest;
    }

    /// <summary>Reason for closing during the conversation: limit, billing and credentials from the description, otherwise from the close code alone.</summary>
    internal static LlmErrorKind ClosedKind(WebSocketCloseStatus? status, string? description) =>
        CloseKind(description ?? "") is var kind && kind != LlmErrorKind.InvalidRequest ? kind
            : status is WebSocketCloseStatus.PolicyViolation or WebSocketCloseStatus.InvalidPayloadData ? LlmErrorKind.InvalidRequest
            : LlmErrorKind.Unavailable;

    // ---------------------------------------------------------------- sending

    public async Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        switch (message)
        {
            case SessionUpdateRealtimeClientMessage update when update.Options is { } options:
                await ReconfigureAsync(options, cancellationToken).ConfigureAwait(false);
                return;
            case InputAudioBufferAppendRealtimeClientMessage append:
                // The mode and the sample rate at the time of sending: the chunk may have waited for a settings change that changed push-to-talk or the format.
                await SendEventsAsync(
                    () => TryKeepManualAudio(append.Content) ? [] : [Audio(append.Content)], cancellationToken, local: () => TryKeepManualAudio(append.Content)).ConfigureAwait(false);
                return;
            case InputAudioBufferCommitRealtimeClientMessage:
                await CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            case ClearInputAudioBufferRealtimeClientMessage:
                // In automatic mode Gemini has no buffer to clear (the audio is already at the model), so there is nothing to do.
                await SendEventsAsync(DiscardLater, cancellationToken, local: Discard).ConfigureAwait(false);
                return;
            case CreateConversationItemRealtimeClientMessage create:
                await ItemAsync(create.Item, cancellationToken).ConfigureAwait(false);
                return;
            case CreateResponseRealtimeClientMessage response:
                await FlushAsync(TakeResults(force: true), TakeText(response.Instructions), Volatile.Read(ref _stops), cancellationToken).ConfigureAwait(false);
                return;
            case CancelResponseRealtimeClientMessage cancel:
                bool cancelled;
                lock (_translatorLock)
                {
                    if (cancel.ResponseId is null && !_translator.ResponseActive)
                    {
                        _stops++;   // nothing is responding yet, so the stop also concerns the messages that wait for a connection
                    }

                    cancelled = _translator.CancelResponse(cancel.ResponseId);
                    // The first audio chunk can already be in the queue with the start of the response.
                    for (var remaining = _ready.Count; remaining > 0; remaining--)
                    {
                        var queued = _ready.Dequeue();
                        if (queued is OutputTextAudioRealtimeServerMessage audio && audio.Type == RealtimeServerMessageType.OutputAudioDelta
                            && (cancel.ResponseId is null || cancel.ResponseId == audio.ResponseId)) continue;
                        _ready.Enqueue(queued);
                    }

                    // Calls of the response that were read but not handed over yet; the item stays, and only its raw event keeps the call.
                    foreach (var item in _ready.OfType<ResponseOutputItemRealtimeServerMessage>()
                        .Where(m => cancel.ResponseId is null || m.ResponseId == cancel.ResponseId).Select(m => m.Item).OfType<RealtimeConversationItem>())
                    {
                        _translator.CancelCalls(item.Contents.OfType<FunctionCallContent>().Select(c => c.CallId));
                        item.Contents = [.. item.Contents.Where(c => c is not FunctionCallContent)];
                    }
                }

                if (cancelled)
                {
                    LogCancelEmulated(_logger, _endpoint.ProviderName, _model);
                }

                return;
            case TruncateConversationItemRealtimeClientMessage:
                // Gemini Live does not truncate utterances in the history: the model remembers the whole interrupted utterance (a known gap).
                return;
            default:
                if (GeminiLiveProtocol.Raw(message.RawRepresentation) is { } raw)
                {
                    await SendEventAsync(raw, cancellationToken).ConfigureAwait(false);
                    return;
                }

                throw new NotSupportedException(
                    $"Ziarno.Google realtime: message {message.GetType().Name} is not supported — send a raw Gemini Live message in RawRepresentation (JsonObject).");
        }
    }

    /// <summary>Input audio sample rate; the last one remembered (from the audio media type or the session format) is also used for silence.</summary>
    private int Rate(string? mediaType)
    {
        if (mediaType is null && Volatile.Read(ref _lastRate) is > 0 and var last)
        {
            return last;
        }

        var rate = GeminiLiveProtocol.InputRate(mediaType, Options?.InputAudioFormat);
        Volatile.Write(ref _lastRate, rate);
        return rate;
    }

    private JsonObject Audio(DataContent content) => GeminiLiveProtocol.Audio(content.Data.Span, Rate(content.MediaType));

    /// <summary>Push-to-talk: the chunk waits until the utterance is committed. False when the session detects speech itself and the audio goes at once.</summary>
    private bool TryKeepManualAudio(DataContent content)
    {
        lock (_state)
        {
            if (!Manual && (_pendingCommits == 0 || _manualAudio.Count == 0))
            {
                return false;
            }

            if (_manualBytes + content.Data.Length > MaxManualAudioBytes)
            {
                throw new InvalidOperationException("Ziarno.Google realtime: the push-to-talk utterance exceeds 64 MB — commit it earlier.");
            }

            _manualAudio.Add((content.Data.ToArray(), Rate(content.MediaType)));
            _manualBytes += content.Data.Length;
            return true;
        }
    }

    private List<(byte[] Data, int Rate)> TakeManualAudio()
    {
        lock (_state)
        {
            List<(byte[] Data, int Rate)> audio = [.. _manualAudio];
            _manualAudio.Clear();
            _manualBytes = 0;
            return audio;
        }
    }

    private bool Discard()
    {
        TakeManualAudio();
        return true;
    }

    private IReadOnlyList<JsonObject> DiscardLater()
    {
        Discard();
        return [];
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        List<(byte[] Data, int Rate)> audio = [];
        await SendEventsAsync(Utterance, cancellationToken, local: () => Manual && (audio = TakeManualAudio()).Count == 0, commit: true)
            .ConfigureAwait(false);

        // The whole utterance goes as one batch under the send semaphore: nothing can get between activityStart and activityEnd, and when the
        // connection is switched, the batch goes entirely over the new one. The mode is the one at the time of sending: the utterance may have waited
        // for a settings change, and Gemini does not take activityStart while it detects speech itself.
        IReadOnlyList<JsonObject> Utterance()
        {
            if (audio.Count == 0) audio = TakeManualAudio();
            if (!Manual)
            {
                // End of speech from the microphone. Gemini's detection ends an utterance after about 1 s of silence in the audio, and audioStreamEnd
                // alone right after the last word does not replace it (measured in November 2026: with no silence and with 1 s of silence the activity
                // did not end within 60 s for some recordings; with 2 s of silence the turn ended every time). Ziarno therefore adds 2 s of silence and
                // audioStreamEnd.
                var silenceRate = Rate(null);
                return [.. Chunks(), GeminiLiveProtocol.Audio(new byte[silenceRate * 4], silenceRate), GeminiLiveProtocol.AudioStreamEnd()];
            }

            return audio.Count == 0 ? [] : [GeminiLiveProtocol.ActivityStart(), .. Chunks(), GeminiLiveProtocol.ActivityEnd()];
        }

        IEnumerable<JsonObject> Chunks() => audio.Select(chunk => GeminiLiveProtocol.Audio(chunk.Data, chunk.Rate));
    }

    /// <summary>What an item adds to the next message. When its images could not be sent, the rest of the item must not go out either.</summary>
    private sealed class PendingItem
    {
        public bool Withdrawn { get; set; }   // under _state
    }

    private async Task ItemAsync(RealtimeConversationItem item, CancellationToken cancellationToken)
    {
        var role = item.Role ?? ChatRole.User;
        var pending = new PendingItem();
        var stops = Volatile.Read(ref _stops);   // a stop from now on concerns the whole item, also the results that go out after its images
        List<(PendingItem? Item, string Text)> texts = [];
        List<(PendingItem Item, string CallId, JsonObject Response)> results = [];
        List<Func<JsonObject>> media = [];
        foreach (var content in item.Contents)
        {
            switch (content)
            {
                case FunctionResultContent result:
                    if (!_translator.TryGetCallName(result.CallId, out var name, out var cancelled))
                    {
                        throw new InvalidOperationException($"Ziarno.Google realtime: unknown function call \"{result.CallId}\".");
                    }

                    if (cancelled)
                    {
                        LogResultDropped(_logger, _endpoint.ProviderName, _model, result.CallId);
                        break;
                    }

                    results.Add((pending, result.CallId, GeminiLiveProtocol.FunctionResponse(result, name)));
                    break;
                case TextContent text when role == ChatRole.User:
                    texts.Add((pending, text.Text));
                    break;
                case DataContent data when data.HasTopLevelMediaType("audio") && role == ChatRole.User:
                    media.Add(() => Audio(data));
                    break;
                case DataContent data when data.HasTopLevelMediaType("image") && role == ChatRole.User:
                    media.Add(() => GeminiLiveProtocol.Image(data.Data.Span, data.MediaType));
                    break;
                default:
                    throw new NotSupportedException(
                        $"Ziarno.Google realtime: Gemini Live does not accept {content.GetType().Name} content with role {role} during a conversation " +
                        "(only user text, audio and images, and function results).");
            }
        }

        // The whole item at once, before anything waits for a connection: a request for a response sent right after it finds the text, and the images
        // are ahead of that request in the queue.
        lock (_state)
        {
            _pendingResults.AddRange(results);
            _pendingText.AddRange(texts);
        }

        if (media.Count > 0)
        {
            try
            {
                await SendEventsAsync(() => [.. media.Select(node => node())], cancellationToken, stops: stops,
                    opensTurn: texts.Count > 0 || results.Count > 0).ConfigureAwait(false);
            }
            catch
            {
                lock (_state)
                {
                    // A question without its image must not go out: neither with the next one nor with a request for a response that has already taken it.
                    pending.Withdrawn = true;
                    _pendingText.RemoveAll(text => text.Item == pending);
                    _pendingResults.RemoveAll(result => result.Item == pending);
                }

                throw;
            }
        }

        // Accept the whole item first. A later invalid result must not remove a pending call.
        if (results.Count > 0) _translator.ResultsReady(results.Select(static result => result.CallId));
        await FlushAsync(TakeResults(force: false), [], stops, cancellationToken).ConfigureAwait(false);
    }

    private List<(PendingItem Item, string CallId, JsonObject Response)> TakeResults(bool force)
    {
        lock (_state)
        {
            if (!force && _translator.HasOutstandingCalls)
            {
                return [];
            }

            List<(PendingItem Item, string CallId, JsonObject Response)> results = [.. _pendingResults];
            _pendingResults.Clear();
            return results;
        }
    }

    private List<(PendingItem? Item, string Text)> TakeText(string? instructions)
    {
        lock (_state)
        {
            List<(PendingItem? Item, string Text)> texts = [.. _pendingText];
            _pendingText.Clear();
            if (!string.IsNullOrWhiteSpace(instructions))
            {
                texts.Insert(0, (null, instructions));
            }

            return texts;
        }
    }

    /// <summary>The tool results and the text that the model is to answer, as one message.</summary>
    private async Task FlushAsync(
        List<(PendingItem Item, string CallId, JsonObject Response)> results, List<(PendingItem? Item, string Text)> texts, int stops, CancellationToken cancellationToken)
    {
        if (Wanted().Count > 0)
        {
            await SendEventsAsync(Wanted, cancellationToken, stops: stops).ConfigureAwait(false);
        }

        // Asked again right before sending: a call or an item can be cancelled while this message waits for the connection or for earlier messages.
        IReadOnlyList<JsonObject> Wanted()
        {
            lock (_state)
            {
                results.RemoveAll(r => r.Item.Withdrawn);
                texts.RemoveAll(t => t.Item is { Withdrawn: true });
            }

            foreach (var cancelled in results.FindAll(r => _translator.IsCancelled(r.CallId)))
            {
                LogResultDropped(_logger, _endpoint.ProviderName, _model, cancelled.CallId);
                results.Remove(cancelled);
            }

            List<JsonObject> nodes = [];
            if (results.Count > 0)
            {
                nodes.Add(GeminiLiveProtocol.ToolResponse([.. results.Select(r => (JsonObject)r.Response.DeepClone())]));
            }

            if (string.Join("\n\n", texts.Select(t => t.Text)) is { Length: > 0 } text)
            {
                nodes.Add(GeminiLiveProtocol.Text(text));
            }

            return nodes;
        }
    }

    /// <summary>
    /// Reconfiguration: Gemini Live accepts <c>setup</c> only at the start of a connection, so Ziarno opens a new connection
    /// with the new configuration and a resumption handle (the conversation is kept). Before the first question no handle is needed (nothing to lose).
    /// The Gemini API would ignore the new configuration without a word, so from the first question on Ziarno refuses before it opens a connection, or
    /// before it swaps the sockets when the provider reports speech sent before the change only while the new connection is being set up.
    /// A configuration that the provider refuses does not stay in the session: the conversation goes on over the old connection with the old settings.
    /// </summary>
    private async Task ReconfigureAsync(RealtimeSessionOptions options, CancellationToken cancellationToken)
    {
        WarnAboutRequiredTool(options);
        Interlocked.Increment(ref _settingsChanges);
        try
        {
            await ReconnectAsync("reconfiguration", expected: null, cancellationToken, options).ConfigureAwait(false);
        }
        finally
        {
            if (Interlocked.Decrement(ref _settingsChanges) == 0) SignalSenders();
        }
    }

    /// <summary>
    /// A connection without a handle is a new conversation, so from the first question on a settings change ends with a refusal. Checked under
    /// <see cref="_sendLock"/>: a question that has made it to the old socket already has its turn open.
    /// </summary>
    private void RefuseToLoseConversation(string? handle)
    {
        lock (_translatorLock)
        {
            if (handle is not null || !(_translator.HadTurn || _translator.UserTurnOpen))   // a question that waits for its answer would be lost as well
            {
                return;
            }
        }

        throw new NotSupportedException(_endpoint.KeepsFirstSetup
            ? "Ziarno.Google realtime: the Gemini API does not take new settings during a conversation. Change them before the first question, "
                + "start a new session with the conversation so far in its instructions, or use Vertex. The conversation goes on with the current settings."
            : "Ziarno.Google realtime: reconfiguring during a conversation requires a resumption handle, which Gemini has not sent yet — try again after the turn ends.");
    }

    /// <summary>Sends under the semaphore; while the connection is being switched, waits for the new one (up to 20 s) instead of losing the message.</summary>
    private Task SendEventAsync(JsonObject node, CancellationToken cancellationToken) => SendEventsAsync(() => [node], cancellationToken);

    /// <summary><paramref name="current"/> gives what to send when the turn of this message comes; nothing, when it is no longer wanted.</summary>
    /// <param name="current">The events to send.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="local">
    /// The push-to-talk buffer: handles the message without a connection, or returns false. Skipped while the settings are being changed, because only
    /// the new mode decides what happens to the message.
    /// </param>
    /// <param name="stops">The number of stops when the application gave the message; the current one by default.</param>
    /// <param name="opensTurn">The send includes media that belong to a pending item.</param>
    /// <param name="commit">A pending commit is ordered with the audio it covers.</param>
    private async Task SendEventsAsync(
        Func<IReadOnlyList<JsonObject>> current, CancellationToken cancellationToken, Func<bool>? local = null, int? stops = null, bool opensTurn = false, bool commit = false)
    {
        var deadline = DateTimeOffset.UtcNow + ReconnectWait;   // together with the wait for the earlier messages
        var before = stops ?? Volatile.Read(ref _stops);
        var acquired = false;
        if (commit)
        {
            lock (_state) _pendingCommits++;
        }
        try
        {
            await _sendOrder.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (local is null || Volatile.Read(ref _settingsChanges) > 0 || !local())
            {
                await SendInTurnAsync(current, deadline, before, opensTurn, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Reset the old buffer before the next chunk enters, including on cancellation.
            if (commit)
            {
                lock (_state)
                {
                    if (--_pendingCommits == 0 && !Manual)
                    {
                        _manualAudio.Clear();
                        _manualBytes = 0;
                    }
                }
            }

            if (acquired) _sendOrder.Release();
        }
    }

    private void SignalSenders() =>
        Interlocked.Exchange(ref _swapped, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    private async Task SendInTurnAsync(Func<IReadOnlyList<JsonObject>> current, DateTimeOffset deadline, int stops, bool opensTurn, CancellationToken cancellationToken)
    {
        while (true)
        {
            Exception? failure = null;
            bool held;
            Task swapped;
            Task<Exception?>? sending = null;
            ClientWebSocket? socket;
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                swapped = Volatile.Read(ref _swapped).Task;
                held = Volatile.Read(ref _settingsChanges) > 0 || Volatile.Read(ref _holdSends);
                socket = held ? null : Volatile.Read(ref _socket);
                if (socket is { State: WebSocketState.Open })
                {
                    var nodes = current();
                    var frames = nodes.Select(node => Encoding.UTF8.GetBytes(node.ToJsonString())).ToList();
                    // A planned switch must not separate an image from the question that goes with it.
                    if (opensTurn || nodes.Any(ExpectsAnswer))
                    {
                        lock (_translatorLock)
                        {
                            _translator.OpenUserTurn(stopped: _stops != stops);   // the application stopped the response while this message was waiting
                        }
                    }

                    sending = SendFramesAsync(socket, frames, cancellationToken);
                }
            }
            finally
            {
                if (sending is null)
                {
                    _sendLock.Release();
                }
            }

            if (sending is not null)
            {
                failure = await sending.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (failure is null)
                {
                    return;
                }
            }

            // Wait for a new connection when there is something to resume from or a switch is already in progress (reconfiguration before the 1st turn).
            // A message that was held back always gets another attempt: the switch may have just failed, and then it goes over the old connection.
            if (Volatile.Read(ref _disposed) == 1 || (!held && !Resumable && Volatile.Read(ref _reconnecting) == 0) || DateTimeOffset.UtcNow > deadline)
            {
                throw new LlmException(
                    LlmErrorKind.Unavailable,
                    $"{_endpoint.ProviderName} ({_model}) realtime: send failed — connection closed{(failure is null ? "" : ": " + failure.Message)}",
                    _endpoint.ProviderName,
                    _model,
                    innerException: failure);
            }

            if (socket is not null && Resumable)
            {
                // The receive loop usually resumes a dropped connection, but a tool result is sent from inside that loop: it would wait for itself.
                await ReconnectAsync("dropped connection", expected: socket, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // The connection is being switched (goAway, drop); wait for the new one.
            await Task.WhenAny(swapped, Task.Delay(200, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// The frames of one message; releases <see cref="_sendLock"/> at the end. Cancelling a send in progress breaks the whole socket, so the token of
    /// the caller ends only its own waiting, and a message that has been started gets a moment to go out. A connection that takes nothing in that time
    /// is given up; holding the semaphore any longer would block the new connection as well.
    /// </summary>
    private async Task<Exception?> SendFramesAsync(ClientWebSocket socket, List<byte[]> frames, CancellationToken cancellationToken)
    {
        try
        {
            using var grace = new CancellationTokenSource();   // for all the remaining frames together
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token, grace.Token);
            await using var givenUp = cancellationToken.Register(() => grace.CancelAfter(StartedMessageGrace)).ConfigureAwait(false);
            foreach (var frame in frames)
            {
                limit.CancelAfter(FrameTimeout);
                await socket.SendAsync(frame, WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            if (ex is OperationCanceledException)
            {
                socket.Abort();   // a message sent in part; the receive loop resumes the conversation
            }

            return ex;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Whether the model will respond to this message (audio alone does not count, because the server reports the start of speech).</summary>
    private static bool ExpectsAnswer(JsonObject node) =>
        node.ContainsKey("toolResponse") || node.ContainsKey("clientContent")
        || (node["realtimeInput"] is JsonObject input && (input.ContainsKey("text") || input.ContainsKey("activityStart") || input.ContainsKey("activityEnd")));

    // ---------------------------------------------------------------- receiving

    public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var socket = Volatile.Read(ref _socket);
            while (TryTakeReady(out var left))   // also the end of a turn that a swap of the connection interrupted, and the confirmation of that swap
            {
                yield return left;
            }

            if (socket is null || Volatile.Read(ref _disposed) == 1)
            {
                yield break;
            }

            JsonDocument? document = null;
            Exception? failure = null;
            ExceptionDispatchInfo? stopped = null;
            try
            {
                document = await ReceiveAsync(socket, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LlmException || (ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                stopped = ExceptionDispatchInfo.Capture(ex);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                failure = ex;
            }

            if (stopped is not null)
            {
                // A cancelled receive or an unreadable message ends the turn here. Its first message is enough for the accounting; the rest waits
                // for the next reader.
                EndTurn();
                if (TryTakeReady(out var last))
                {
                    yield return last;
                }

                stopped.Throw();
            }

            // A closed session goes on the usual way: a message received just before the close may carry usage.
            if (document is null && Replaced(socket))
            {
                continue; // the connection was switched while receiving (reconfiguration) — read from the new one
            }

            if (document is null && Volatile.Read(ref _settingsChanges) > 0)
            {
                // A switch before the first question needs no handle. The old socket may already have closed.
                await _reconnectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                _reconnectLock.Release();
                if (Replaced(socket)) continue;
            }

            if (document is null)
            {
                bool goAway;
                lock (_state)
                {
                    goAway = _goAway;
                }

                // Whatever happens next, the interrupted turn ends here and its usage reaches the accounting.
                EndTurn();
                while (TryTakeReady(out var ready))
                {
                    yield return ready;
                }

                if (Volatile.Read(ref _disposed) == 1)
                {
                    yield break; // closed by the application or a Ziarno limit: end of stream, not an error
                }

                if (failure is null && socket.CloseStatus == WebSocketCloseStatus.NormalClosure && !goAway && !Resumable)
                {
                    yield break; // the provider ended the conversation normally
                }

                if (!Resumable)
                {
                    throw new LlmException(
                        ClosedKind(socket.CloseStatus, socket.CloseStatusDescription),
                        $"{_endpoint.ProviderName} ({_model}) realtime: connection closed ({socket.CloseStatus} {socket.CloseStatusDescription}{(failure is null ? "" : failure.Message)}).",
                        _endpoint.ProviderName,
                        _model,
                        innerException: failure)
                    {
                        IsProviderBillingFailure = ClosedKind(socket.CloseStatus, socket.CloseStatusDescription) == LlmErrorKind.QuotaExhausted,
                    };
                }

                LogConnectionLost(_logger, _endpoint.ProviderName, _model, socket.CloseStatus?.ToString() ?? failure?.GetType().Name ?? "?", goAway);
                await ReconnectAsync(goAway ? "goAway" : "dropped connection", expected: socket, cancellationToken).ConfigureAwait(false);
                continue;
            }

            using (document)
            {
                var root = document.RootElement;
                Observer?.Invoke(root);
                lock (_translatorLock)
                {
                    // The sockets are swapped under the same lock: a message from the old one does not get into the new conversation or overwrite its handle.
                    if (Replaced(socket))
                    {
                        KeepLateUsage(socket, root);
                        continue;
                    }

                    if (_endpoint.Settings.Resumption && root.TryGetProperty("sessionResumptionUpdate", out var resumption)
                        && GeminiLiveProtocol.True(resumption, "resumable")
                        && GeminiLiveProtocol.Str(resumption, "newHandle") is { Length: > 0 } handle)
                    {
                        lock (_state)
                        {
                            _handle = handle;
                        }
                    }

                    if (root.TryGetProperty("goAway", out var ending))
                    {
                        lock (_state)
                        {
                            _goAway = true;
                        }

                        ArmGoAwayDeadline(socket, ending);
                        LogGoAway(_logger, _endpoint.ProviderName, _model);
                    }

                    Queue(_translator.Translate(root));   // under the lock, so that a cancelled response has no calls on the way to the queue
                }
            }

            while (TryTakeReady(out var ready))
            {
                yield return ready;
            }

            bool planned;
            lock (_state)
            {
                planned = _endpoint.Settings.Resumption && _goAway && _handle is not null;
            }

            if (planned && BetweenTurns() && await TryHoldSendsAsync(cancellationToken).ConfigureAwait(false))
            {
                // Announced end of the connection: switch in the pause between turns (also when goAway came after the turn), not in the
                // middle of an utterance of the user or the model, and not before the response to text or tool results.
                try
                {
                    await ReconnectAsync("goAway", expected: socket, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    Volatile.Write(ref _holdSends, false);
                }
            }
        }
    }

    private void Queue(IReadOnlyList<RealtimeServerMessage> messages)
    {
        foreach (var message in FinishedResponse.Announce(messages))
        {
            _ready.Enqueue(message);
        }
    }

    /// <summary>The turn in progress will not get its end from the provider: it ends as interrupted, with the usage received so far.</summary>
    private void EndTurn(ClientWebSocket? previous = null)
    {
        lock (_translatorLock)
        {
            var messages = _translator.ConnectionLost();
            if (previous is not null && messages.LastOrDefault(m => m.Type == RealtimeServerMessageType.ResponseDone)
                is ResponseCreatedRealtimeServerMessage done)
            {
                _interruptedTurns.AddOrUpdate(previous, done);
            }
            Queue(messages);
        }
    }

    /// <summary>The conversation already goes over another connection. Closing the session does not replace it.</summary>
    private bool Replaced(ClientWebSocket socket) => !ReferenceEquals(socket, Volatile.Read(ref _latest));

    // The old socket may have one last frame in flight. Its usage belongs to the old response, and nothing else carries over.
    private void KeepLateUsage(ClientWebSocket socket, JsonElement frame)
    {
        if (!frame.TryGetProperty("usageMetadata", out var usage) || usage.ValueKind != JsonValueKind.Object) return;
        var extra = GeminiLiveProtocol.Usage(usage);
        if (_interruptedTurns.TryGetValue(socket, out var end))
        {
            end.Usage = GeminiLiveProtocol.Add(end.Usage, extra);
            return;
        }

        // Usage without output. Report it before the resumption notice.
        var queued = _ready.Count;
        Queue(GeminiLiveTranslator.InterruptedUsage(extra));
        for (var i = 0; i < queued; i++) _ready.Enqueue(_ready.Dequeue());
    }

    private List<RealtimeServerMessage> TakeUnread()
    {
        EndTurn();   // the session was closed in the middle of an answer: the usage comes with its end
        List<RealtimeServerMessage> left = [];
        while (TryTakeReady(out var message))
        {
            left.Add(message);
        }

        return left;
    }

    private bool TryTakeReady([NotNullWhen(true)] out RealtimeServerMessage? message)
    {
        lock (_translatorLock)
        {
            return _ready.TryDequeue(out message);
        }
    }

    private bool BetweenTurns()
    {
        lock (_translatorLock)
        {
            return !_translator.ResponseActive && !_translator.HasOutstandingCalls && !_translator.UserTurnOpen;
        }
    }

    /// <summary>
    /// Holds sends during a planned switch: nobody reads the old socket any more, and the handle does not cover what is sent to it. Runs under
    /// the send semaphore, so a message sent just before the hold has already opened a turn (the result is then false).
    /// </summary>
    private async Task<bool> TryHoldSendsAsync(CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!BetweenTurns())
            {
                return false;
            }

            Volatile.Write(ref _holdSends, true);
            return true;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// The start of a settings change: a handle for the new connection, or a refusal (<see cref="RefuseToLoseConversation"/>). It holds the
    /// messages back, also in the middle of a turn: the old socket is closed without waiting for the end of the turn, and the handle does not cover what
    /// would still go there. Only under <see cref="_reconnectLock"/>, whose holder lets the messages go again.
    /// </summary>
    private async Task<string?> HoldForNewSettingsAsync(CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var handle = _endpoint.KeepsFirstSetup ? null : CurrentHandle();
            RefuseToLoseConversation(handle);
            return handle;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private string? CurrentHandle()
    {
        lock (_state)
        {
            return _handle;
        }
    }

    /// <summary>
    /// Final deadline for the switch after <c>goAway</c>: just before the end of the connection the session drops it itself (also during an open
    /// turn and without another message from the server), and the receive loop resumes the conversation as after a drop. From that moment sends
    /// wait for the new connection.
    /// </summary>
    private void ArmGoAwayDeadline(ClientWebSocket socket, JsonElement goAway)
    {
        if (!_endpoint.Settings.Resumption)
        {
            return;
        }

        var left = goAway.ValueKind == JsonValueKind.Object && GeminiLiveProtocol.DurationMs(GeminiLiveProtocol.Str(goAway, "timeLeft")) is { } ms
            ? TimeSpan.FromMilliseconds(ms) - GoAwayMargin
            : GoAwayDefault;
        var timer = new Timer(_ =>
        {
            // Without a handle there is nothing to resume from, so the connection then runs to its end.
            if (Resumable && ReferenceEquals(socket, Volatile.Read(ref _socket)))
            {
                socket.Abort();
            }
        }, null, left > TimeSpan.Zero ? left : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        Interlocked.Exchange(ref _goAwayTimer, timer)?.Dispose();
    }

    /// <summary>Opens a new connection with the resumption handle and swaps the socket (several attempts, because a drop can be brief).</summary>
    /// <param name="reason">For the log.</param>
    /// <param name="expected">
    /// The socket this switch applies to: if someone else has switched it in the meantime (reconfiguration and a drop at once),
    /// the second switch does not open another connection. Null — always switch (reconfiguration).
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="options">New configuration; it applies from the moment the socket is swapped, and a refused one stays nowhere.</param>
    private async Task ReconnectAsync(string reason, ClientWebSocket? expected, CancellationToken cancellationToken, RealtimeSessionOptions? options = null)
    {
        // Reconfiguration requested by the caller (expected=null) is explicit; a failure or goAway must not pass for it.
        if (!_endpoint.Settings.Resumption && expected is not null)
        {
            throw new LlmException(LlmErrorKind.Unavailable, "Gemini Live: automatic resumption is disabled.", _endpoint.ProviderName, _model);
        }

        await _reconnectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _reconnecting);
        try
        {
            if (Volatile.Read(ref _disposed) == 1 || (expected is not null && !ReferenceEquals(expected, Volatile.Read(ref _socket))))
            {
                return;
            }

            var handle = options is null ? CurrentHandle() : await HoldForNewSettingsAsync(cancellationToken).ConfigureAwait(false);
            var giveUp = DateTimeOffset.UtcNow + SetupWait;
            LlmException? last = null;
            var released = false;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
                if (attempt > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), timeout.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (Volatile.Read(ref _disposed) == 1)
                {
                    return;
                }

                // Messages wait for a settings change, so it has one limit for all attempts.
                var left = options is not null ? giveUp - DateTimeOffset.UtcNow : SetupWait;
                if (left <= TimeSpan.Zero && last is not null)
                {
                    break;
                }

                timeout.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                try
                {
                    var (next, setup) = await OpenAsync(options ?? Options!, handle, timeout.Token).ConfigureAwait(false);
                    var transferred = false;
                    ClientWebSocket? old = null;
                    try
                    {
                        await _sendLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                        try
                        {
                            timeout.Token.ThrowIfCancellationRequested();
                            if (Volatile.Read(ref _disposed) == 1)
                            {
                                // The session was closed during the switch; nobody else will close the new connection.
                                return;
                            }

                            lock (_translatorLock)
                            {
                                if (options is not null)
                                {
                                    RefuseToLoseConversation(handle);   // speech sent before the change, which the provider has reported only now
                                }

                                // The old turn will not end any more. Closed here and not only by the receive loop, it does not take a stop or a response
                                // that belongs to a question already sent over the new connection.
                                EndTurn(Volatile.Read(ref _socket));
                                lock (_state)
                                {
                                    _goAway = false;
                                    if (handle is null)
                                    {
                                        _handle = null;   // the new connection is a new conversation; the old handle would go back to the previous one
                                    }

                                    if (options is not null)
                                    {
                                        Options = options;
                                        if (!Manual && _pendingCommits == 0)
                                        {
                                            // A push-to-talk utterance that was collected but not committed has nobody left to commit it.
                                            _manualAudio.Clear();
                                            _manualBytes = 0;
                                        }
                                    }
                                }

                                Resumptions++;
                                Queue([.. setup.SelectMany(root => Translate(root))]);

                                // Last: a receive loop that already sees the new socket finds in the queue everything it has to hand over before it waits on it.
                                Volatile.Write(ref _latest, next);
                                old = Interlocked.Exchange(ref _socket, next);
                            }

                            if (Volatile.Read(ref _disposed) == 1)
                            {
                                // DisposeAsync coincided with publishing next (e.g. without _sendLock after the timeout), so
                                // the publication is rolled back atomically and next and old are each closed exactly once.
                                if (Interlocked.CompareExchange(ref _socket, null, next) != next)
                                {
                                    transferred = true;
                                }

                                old?.Abort();
                                old?.Dispose();
                                return;
                            }

                            transferred = true;
                            Volatile.Write(ref _holdSends, false);
                            SignalSenders();
                        }
                        finally
                        {
                            _sendLock.Release();
                        }
                    }
                    finally
                    {
                        if (!transferred)
                        {
                            next.Abort();
                            next.Dispose();
                        }
                    }

                    old?.Abort();
                    old?.Dispose();
                    LogResumed(_logger, _endpoint.ProviderName, _model, reason, attempt + 1, handle is not null);
                    return;
                }
                catch (LlmException ex) when (!released && ex.ProviderCode == AlreadyConnectedCode && !cancellationToken.IsCancellationRequested)
                {
                    // The Gemini API allows one connection to a conversation at a time (Vertex two): this one is released and the next attempt comes
                    // at once.
                    last = ex;
                    released = true;
                    attempt--;
                    Volatile.Read(ref _socket)?.Abort();
                }
                catch (LlmException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    last = ex;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is OperationCanceledException or WebSocketException or IOException)
                {
                    last = new LlmException(LlmErrorKind.Unavailable, $"{_endpoint.ProviderName} ({_model}) realtime: resumption failed: {ex.Message}",
                        _endpoint.ProviderName, _model, innerException: ex);
                }
            }

            if (Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            throw new LlmException(
                last!.Kind,
                $"{_endpoint.ProviderName} ({_model}) realtime: could not resume the conversation after {reason}: {last.Message}",
                _endpoint.ProviderName,
                _model,
                innerException: last);
        }
        finally
        {
            Interlocked.Decrement(ref _reconnecting);
            _reconnectLock.Release();
        }
    }

    private List<RealtimeServerMessage> Translate(JsonElement root)
    {
        lock (_translatorLock)
        {
            return _translator.Translate(root);
        }
    }

    /// <summary>For tests: drops the current connection the way the network would (the session should resume the conversation with the handle).</summary>
    internal void DropConnectionForTest() => Volatile.Read(ref _socket)?.Abort();

    /// <summary>Latest resumption handle (for tests: whether the session has one before the connection is dropped).</summary>
    internal bool HasResumeHandle => Resumable;

    /// <summary>For tests: every raw provider message (recording fixtures, including messages that produce no MEAI message).</summary>
    internal Action<JsonElement>? Observer { get; set; }

    /// <summary>One message (joined frames), or null when the provider closed the connection.</summary>
    private static async Task<JsonDocument?> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var message = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes)
                {
                    throw new LlmException(LlmErrorKind.InvalidRequest, "Ziarno.Google realtime: provider message larger than 16 MB.");
                }

                if (result.EndOfMessage)
                {
                    try
                    {
                        return ZiarnoJson.ParseDocument(message.GetBuffer().AsMemory(0, (int)message.Length));
                    }
                    catch (JsonException ex)
                    {
                        throw ProviderHttp.InvalidJson("a Gemini Live message", message.Length, ex, provider: null, model: null);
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

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this
        : serviceKey is UnreadMessages.Key ? new Func<IReadOnlyList<RealtimeServerMessage>>(TakeUnread)
        : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        Interlocked.Exchange(ref _goAwayTimer, null)?.Dispose();
        await _closing.CancelAsync().ConfigureAwait(false);
        ClientWebSocket? socket = null;
        if (await _sendLock.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false))
        {
            try
            {
                socket = Interlocked.Exchange(ref _socket, null);
                if (socket is { State: WebSocketState.Open })
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "session ended", timeout.Token).ConfigureAwait(false);
                }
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
        else
        {
            socket = Interlocked.Exchange(ref _socket, null);
        }

        socket?.Abort();
        socket?.Dispose();

        // If ReconnectAsync published a new socket right before checking _disposed, close what is left.
        var late = Interlocked.Exchange(ref _socket, null);
        if (late is not null && !ReferenceEquals(late, socket))
        {
            late.Abort();
            late.Dispose();
        }
    }

    private void WarnAboutRequiredTool(RealtimeSessionOptions options)
    {
        if (options.ToolMode is RequiredChatToolMode)
        {
            LogToolNotForced(_logger, _endpoint.ProviderName, _model);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}) realtime: ToolMode requires a tool call, but Gemini Live cannot be forced to call a tool; the mode only limits which tools it may call")]
    private static partial void LogToolNotForced(ILogger logger, string provider, string model);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Provider} ({Model}) realtime: goAway — switching to a new connection after the current turn, at the latest just before timeLeft")]
    private static partial void LogGoAway(ILogger logger, string provider, string model);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}) realtime: connection closed ({Status}, goAway: {GoAway}) — resuming the conversation with the handle")]
    private static partial void LogConnectionLost(ILogger logger, string provider, string model, string status, bool goAway);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Provider} ({Model}) realtime: conversation resumed on a new connection ({Reason}, attempt {Attempt}, with handle: {WithHandle})")]
    private static partial void LogResumed(ILogger logger, string provider, string model, string reason, int attempt, bool withHandle);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Provider} ({Model}) realtime: response cancellation emulated — Gemini finishes the turn and further fragments are skipped")]
    private static partial void LogCancelEmulated(ILogger logger, string provider, string model);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Provider} ({Model}) realtime: the result of canceled call {CallId} is not sent back")]
    private static partial void LogResultDropped(ILogger logger, string provider, string model, string callId);
}

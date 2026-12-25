using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Gemini Live server events → MEAI messages with the same semantics as OpenAI Realtime, so that the application, the tool
/// loop and cost accounting in Ziarno work unchanged. Gemini has no response with an identifier; it has model turns
/// ended by <c>turnComplete</c> with <c>usageMetadata</c>, so the translator keeps turn state (verified on recordings from November 2026):
/// <list type="bullet">
/// <item>the first output fragment of a turn (audio, transcript, text, <c>toolCall</c>) → <c>ResponseCreated</c> with an assigned
/// identifier; before it <c>InputAudioTranscriptionCompleted</c> with the full transcript of the utterance (Gemini does not send its
/// end);</item>
/// <item><c>inlineData</c> → <c>OutputAudioDelta</c> (PCM 24 kHz, base64), <c>outputTranscription</c> →
/// <c>OutputAudioTranscriptionDelta</c>, <c>inputTranscription</c> → <c>InputAudioTranscriptionDelta</c>;</item>
/// <item><c>toolCall</c> → <c>ResponseOutputItemDone</c> with <see cref="FunctionCallContent"/> (MEAI tool loop); Gemini closes
/// such a turn without speech (<c>turnComplete</c> with usage), and the answer based on the result comes in the next turn, like two
/// responses in OpenAI;</item>
/// <item><c>voiceActivity</c> ACTIVITY_START/END → <see cref="SpeechActivityRealtimeServerMessage"/>; <c>interrupted</c> → the turn
/// ends with <c>ResponseDone</c> with status <c>cancelled</c> (reason <c>turn_detected</c>); Gemini also bills tokens for an interrupted
/// turn and reports them in <c>usageMetadata</c>;</item>
/// <item><c>turnComplete</c> → <c>OutputAudioDone</c>, <c>OutputAudioTranscriptionDone</c>, <c>ResponseOutputItemDone</c>
/// (the model's utterance as text) and <c>ResponseDone</c> with the usage of the turn.</item>
/// </list>
/// Thread safe only for tool state (<see cref="TryGetCallName"/> is called when sending); translation runs in a single
/// receive loop.
/// </summary>
internal sealed class GeminiLiveTranslator(string idPrefix = "gemini_")
{
    public static readonly RealtimeServerMessageType GoAway = new("goAway");

    private readonly Lock _calls = new();
    private readonly Dictionary<string, string> _callNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _outstanding = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cancelledCalls = new(StringComparer.Ordinal);
    private readonly StringBuilder _input = new();
    private readonly StringBuilder _transcript = new();
    private readonly StringBuilder _text = new();
    private readonly List<RealtimeConversationItem> _items = [];
    private int _responses;
    private int _itemsCounter;
    private bool _setupDone;
    private string? _responseId;
    private string? _itemId;
    private string? _inputItemId;
    private bool _audio;
    private bool _outputDone;
    private bool _speechInResponse;
    private bool _interrupted;
    private bool _interruptedEarly;   // the turn in progress was interrupted before its first output, and nothing has closed it yet
    private string? _cancelReason;
    private bool? _cancelNext;   // the response to input sent by the application: false = the model owes it, true = cancelled before it started
    private UsageDetails? _usage;

    /// <summary>Whether a model turn is in progress (from the first output fragment to <c>turnComplete</c>).</summary>
    public bool ResponseActive => _responseId is not null;

    /// <summary>
    /// Whether the user has an open turn without a response: the user is speaking, has interrupted the model or has sent text or a tool result,
    /// and the model has not started to respond yet. The start of the next model turn closes it; the end of a turn that the user interrupted is
    /// not a response yet.
    /// </summary>
    public bool UserTurnOpen { get; private set; }

    /// <summary>The client sent input that the model will respond to (text, a push-to-talk utterance, a tool result).</summary>
    /// <param name="stopped">The application stopped the response before this input went out.</param>
    public void OpenUserTurn(bool stopped = false)
    {
        UserInput();
        _cancelNext = stopped;
    }

    /// <summary>Whether the conversation has had any turn yet (reconfiguring without a resumption handle would lose the history).</summary>
    public bool HadTurn { get; private set; }

    /// <summary>Whether the last translated message ended a turn (a good moment for a planned connection switch).</summary>
    public bool TurnJustCompleted { get; private set; }

    public List<RealtimeServerMessage> Translate(JsonElement root)
    {
        var raw = root.Clone();
        var list = new List<RealtimeServerMessage>();
        TurnJustCompleted = false;

        if (raw.TryGetProperty("setupComplete", out _))
        {
            list.Add(Message(_setupDone ? ZiarnoRealtimeMessageTypes.SessionResumed : ZiarnoRealtimeMessageTypes.SessionCreated));
            if (!_setupDone)
            {
                list.Add(Message(ZiarnoRealtimeMessageTypes.SessionUpdated));
            }

            _setupDone = true;
            UserTurnOpen = false; // new connection: the unfinished utterance stayed on the old one, together with the stop of the response to it
            _cancelNext = null;
        }

        if (raw.TryGetProperty("voiceActivity", out var activity) && activity.ValueKind == JsonValueKind.Object)
        {
            switch (GeminiLiveProtocol.Str(activity, "type"))
            {
                case "ACTIVITY_START":
                    _speechInResponse = true;
                    UserInput();
                    list.Add(new SpeechActivityRealtimeServerMessage(ZiarnoRealtimeMessageTypes.SpeechStarted)
                    {
                        AudioMs = GeminiLiveProtocol.DurationMs(GeminiLiveProtocol.Str(activity, "audioOffset")),
                    });
                    break;
                case "ACTIVITY_END":
                    _interruptedEarly = false;   // what follows answers the utterance that has just ended
                    list.Add(new SpeechActivityRealtimeServerMessage(ZiarnoRealtimeMessageTypes.SpeechStopped)
                    {
                        AudioMs = GeminiLiveProtocol.DurationMs(GeminiLiveProtocol.Str(activity, "audioOffset")),
                    });
                    break;
            }
        }

        if (raw.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            _usage = GeminiLiveProtocol.Add(_usage, GeminiLiveProtocol.Usage(usage));
        }

        // Before the calls: a call cancelled earlier or in the same message is never published.
        if (raw.TryGetProperty("toolCallCancellation", out var cancellation) && cancellation.TryGetProperty("ids", out var ids)
            && ids.ValueKind == JsonValueKind.Array)
        {
            var cancelled = ids.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString()!).ToArray();
            CancelCalls(cancelled);
            list.Add(new ToolCallsCancelledRealtimeServerMessage(cancelled));
        }

        if (raw.TryGetProperty("toolCall", out var toolCall) && toolCall.TryGetProperty("functionCalls", out var calls)
            && calls.ValueKind == JsonValueKind.Array && Begin(list) && !_interrupted && !Interrupts(raw))
        {
            // Calls of a turn that the application or the user has interrupted are not published and not waited for: they belong to a request
            // that the user has already changed. Gemini answers the next utterance also when their results never arrive.
            var contents = new List<AIContent>();
            foreach (var call in calls.EnumerateArray())
            {
                var id = GeminiLiveProtocol.Str(call, "id") ?? ("call_" + Guid.NewGuid().ToString("N")[..12]);
                var name = GeminiLiveProtocol.Str(call, "name") ?? "";
                lock (_calls)
                {
                    if (_cancelledCalls.Contains(id))
                    {
                        continue;
                    }

                    _callNames[id] = name;
                    _outstanding.Add(id);
                }

                contents.Add(FunctionCall(id, name, call));
            }

            if (contents.Count > 0)
            {
                var item = new RealtimeConversationItem(contents, NextItemId(), ChatRole.Assistant) { RawRepresentation = toolCall.Clone() };
                _items.Add(item);
                list.Add(new ResponseOutputItemRealtimeServerMessage(RealtimeServerMessageType.ResponseOutputItemDone)
                {
                    ResponseId = _responseId,
                    OutputIndex = _items.Count - 1,
                    Item = item,
                });
            }
        }

        if (raw.TryGetProperty("serverContent", out var content) && content.ValueKind == JsonValueKind.Object)
        {
            ServerContent(content, list);
        }

        if (raw.TryGetProperty("goAway", out _))
        {
            // Announced end of the connection (timeLeft field in the raw content); the session switches to a new one by itself.
            list.Add(Message(GoAway));
        }

        foreach (var message in list)
        {
            message.RawRepresentation ??= raw;
        }

        return list;
    }

    /// <summary>The message that carries the calls also says that the user interrupted the turn.</summary>
    private static bool Interrupts(JsonElement raw) =>
        raw.TryGetProperty("serverContent", out var content) && content.ValueKind == JsonValueKind.Object && GeminiLiveProtocol.True(content, "interrupted");

    private void ServerContent(JsonElement content, List<RealtimeServerMessage> list)
    {
        if (content.TryGetProperty("inputTranscription", out var heard) && GeminiLiveProtocol.Str(heard, "text") is { Length: > 0 } text)
        {
            _inputItemId ??= NextItemId();
            _input.Append(text);

            // A transcription may be late: of a question that the model is already answering, which does not open a new turn, or of the one whose
            // answer was interrupted, which does not undo the interruption.
            UserTurnOpen |= !ResponseActive;
            list.Add(new InputAudioTranscriptionRealtimeServerMessage(RealtimeServerMessageType.InputAudioTranscriptionDelta)
            {
                ItemId = _inputItemId,
                Transcription = text,
            });
        }

        if (content.TryGetProperty("inputTranscription", out heard) && GeminiLiveProtocol.True(heard, "finished"))
        {
            CompleteInput(list);
        }

        if (content.TryGetProperty("modelTurn", out var turn) && turn.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (GeminiLiveProtocol.True(part, "thought"))
                {
                    continue; // the model's thoughts are not speech (their cost is in thoughtsTokenCount anyway)
                }

                if (part.TryGetProperty("inlineData", out var inline) && GeminiLiveProtocol.Str(inline, "data") is { Length: > 0 } data
                    && (GeminiLiveProtocol.Str(inline, "mimeType") ?? "audio/pcm").StartsWith("audio", StringComparison.OrdinalIgnoreCase))
                {
                    if (Begin(list))
                    {
                        _audio = true;
                        list.Add(Output(RealtimeServerMessageType.OutputAudioDelta, audio: data));
                    }
                }
                else if (GeminiLiveProtocol.Str(part, "text") is { Length: > 0 } partText && Begin(list))
                {
                    _text.Append(partText);
                    list.Add(Output(RealtimeServerMessageType.OutputTextDelta, text: partText));
                }
            }
        }

        if (content.TryGetProperty("outputTranscription", out var said) && GeminiLiveProtocol.Str(said, "text") is { Length: > 0 } spoken && Begin(list))
        {
            _transcript.Append(spoken);
            list.Add(Output(RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: spoken));
        }

        if (GeminiLiveProtocol.True(content, "interrupted"))
        {
            // The user barged in. Usually voiceActivity ACTIVITY_START precedes this; without it (older models) Ziarno gives the signal
            // to stop playback.
            if (!_speechInResponse)
            {
                _speechInResponse = true;
                list.Add(new SpeechActivityRealtimeServerMessage(ZiarnoRealtimeMessageTypes.SpeechStarted));
            }
            else if (list.Count == 0)
            {
                // The start of speech has been reported already, but an application that passes the raw frames on needs this one too.
                list.Add(Message(RealtimeServerMessageType.RawContentOnly));
            }

            // Also before the first output fragment (the model is still thinking): a turn closed by turnComplete with thought usage then has
            // status cancelled, not completed.
            // An interruption that comes when the last turn is closed and the user has not said anything since belongs to no turn.
            _interruptedEarly = !ResponseActive && (UserTurnOpen || !HadTurn || _usage is not null);
            _interrupted = true;
            UserTurnOpen = true;
        }

        // generationComplete does not end the utterance: transcript fragments can arrive between it and turnComplete, so
        // OutputAudioDone / OutputAudioTranscriptionDone are sent on turnComplete.
        if (GeminiLiveProtocol.True(content, "turnComplete"))
        {
            Complete(list);
        }
    }

    /// <summary>
    /// The connection dropped during a turn: the turn ends as interrupted (without usage if Gemini had not reported it yet), because after
    /// resumption the model does not finish that utterance.
    /// </summary>
    public List<RealtimeServerMessage> ConnectionLost()
    {
        var list = new List<RealtimeServerMessage>();
        _interruptedEarly = false;
        // A partial transcription belongs to the old connection, never to the next utterance.
        _input.Clear();
        _inputItemId = null;
        if (ResponseActive || _usage is not null)   // usage without output (thoughts) is billed as well
        {
            _cancelReason ??= "connection_lost";
            Complete(list);
        }

        // Calls from the dropped connection no longer block sending results (after resumption they go over the new connection).
        lock (_calls)
        {
            _outstanding.Clear();
        }

        return list;
    }

    /// <summary>
    /// The application cancels the current response (null, or its id). Gemini Live has no command to interrupt a turn: further fragments of this turn do not reach the
    /// application, and the turn ends with status <c>cancelled</c> (reason <c>client_cancelled</c>); Gemini still bills the tokens generated
    /// until the end of the turn (they are in the usage). Gemini does not report the start of a response before its first fragment, so a cancellation
    /// while the model thinks about a sent text, a push-to-talk utterance or a tool result concerns the response that is still to come. With speech
    /// detection nobody knows whether the user has finished speaking, so there a cancellation without a response does nothing.
    /// </summary>
    public bool CancelResponse(string? responseId)
    {
        if (!ResponseActive && responseId is null && _cancelNext is not null)
        {
            _cancelNext = true;
            return true;
        }

        if (!ResponseActive || (responseId is not null && responseId != _responseId))
        {
            return false;
        }

        _cancelReason ??= "client_cancelled";
        return true;
    }

    /// <summary>These calls are not to be run any more: their results are not waited for and not sent.</summary>
    public void CancelCalls(IEnumerable<string> ids)
    {
        lock (_calls)
        {
            foreach (var id in ids)
            {
                _cancelledCalls.Add(id);
                _outstanding.Remove(id);
            }
        }
    }

    public bool IsCancelled(string callId)
    {
        lock (_calls)
        {
            return _cancelledCalls.Contains(callId);
        }
    }

    /// <summary>Function name by call identifier (Gemini requires it in <c>functionResponse</c>, MEAI does not provide it).</summary>
    public bool TryGetCallName(string callId, out string name, out bool cancelled)
    {
        lock (_calls)
        {
            cancelled = _cancelledCalls.Contains(callId);
            return _callNames.TryGetValue(callId, out name!);
        }
    }

    public void ResultsReady(IEnumerable<string> callIds)
    {
        lock (_calls)
        {
            foreach (var id in callIds) _outstanding.Remove(id);
        }
    }

    /// <summary>Whether the model is still waiting for the results of any calls (results are sent together once all have arrived).</summary>
    public bool HasOutstandingCalls
    {
        get
        {
            lock (_calls)
            {
                return _outstanding.Count > 0;
            }
        }
    }

    /// <summary>The user has started a turn, so whatever the model says next is a new turn and not the one interrupted earlier.</summary>
    private void UserInput()
    {
        UserTurnOpen = true;
        _interruptedEarly = false;
        _cancelNext = null;
    }

    /// <summary>Start of a model turn (once); false when the application interrupted the turn and its output must be skipped.</summary>
    private bool Begin(List<RealtimeServerMessage> list, bool closing = false)
    {
        if (_responseId is null)
        {
            if (!closing)
            {
                // Output of the turn interrupted earlier, unless turnComplete or new input from the user came in between: then it is
                // the next turn, which the interruption does not concern.
                _interrupted = _interruptedEarly;
            }

            _interruptedEarly = false;
            if (_cancelNext is true)
            {
                _cancelReason ??= "client_cancelled";
            }

            _cancelNext = null;
            UserTurnOpen &= _interrupted; // interrupted before it said anything: the user is still waiting for a response
            CompleteInput(list);
            HadTurn = true;
            _responseId = idPrefix + "resp_" + (++_responses).ToString(System.Globalization.CultureInfo.InvariantCulture);
            _itemId = NextItemId();
            _speechInResponse = false;
            list.Add(new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseCreated)
            {
                ResponseId = _responseId,
                Status = "in_progress",
            });
        }

        return _cancelReason is null;
    }

    internal static List<RealtimeServerMessage> InterruptedUsage(UsageDetails usage) =>
        new GeminiLiveTranslator($"gemini_{Guid.NewGuid():N}_") { _usage = usage }.ConnectionLost();

    private void CompleteInput(List<RealtimeServerMessage> list)
    {
        if (_input.Length == 0)
        {
            return;
        }

        list.Add(new InputAudioTranscriptionRealtimeServerMessage(RealtimeServerMessageType.InputAudioTranscriptionCompleted)
        {
            ItemId = _inputItemId,
            Transcription = _input.ToString().Trim(),
        });
        _input.Clear();
        _inputItemId = null;
    }

    private void FinishOutput(List<RealtimeServerMessage> list)
    {
        if (_outputDone || _responseId is null)
        {
            return;
        }

        _outputDone = true;
        if (_audio)
        {
            list.Add(Output(RealtimeServerMessageType.OutputAudioDone));
        }

        if (_transcript.Length > 0)
        {
            list.Add(Output(RealtimeServerMessageType.OutputAudioTranscriptionDone, text: _transcript.ToString()));
        }

        if (_text.Length > 0)
        {
            list.Add(Output(RealtimeServerMessageType.OutputTextDone, text: _text.ToString()));
        }
    }

    /// <summary>End of a turn: the model's utterance as an item and <c>ResponseDone</c> with the usage of the turn.</summary>
    private void Complete(List<RealtimeServerMessage> list)
    {
        TurnJustCompleted = true;
        _interruptedEarly = false;
        if (_responseId is null)
        {
            if (_usage is null)
            {
                UserTurnOpen &= _interrupted;
                _interrupted = false;
                return; // empty turn without usage — nothing to settle
            }

            Begin(list, closing: true); // usage without output (thoughts, interruption) must also reach the usage records
        }

        FinishOutput(list);
        var said = _transcript.Length > 0 ? _transcript.ToString() : _text.ToString();
        if (said.Length > 0 || _audio)
        {
            var item = new RealtimeConversationItem([new TextContent(said)], _itemId, ChatRole.Assistant);
            _items.Add(item);
            list.Add(new ResponseOutputItemRealtimeServerMessage(RealtimeServerMessageType.ResponseOutputItemDone)
            {
                ResponseId = _responseId,
                OutputIndex = _items.Count - 1,
                Item = item,
            });
        }

        var done = new ResponseCreatedRealtimeServerMessage(RealtimeServerMessageType.ResponseDone)
        {
            ResponseId = _responseId,
            Status = _cancelReason is null && !_interrupted ? "completed" : "cancelled",
            Usage = _usage,
            Items = [.. _items],
        };
        if ((_cancelReason ?? (_interrupted ? "turn_detected" : null)) is { } reason)
        {
            done.AdditionalProperties = new() { ["status_reason"] = reason };
        }

        list.Add(done);
        var interrupted = _interrupted;
        _responseId = null;
        _itemId = null;
        _audio = false;
        _outputDone = false;
        _interrupted = false;
        _cancelReason = null;
        _usage = null;
        _items.Clear();
        _transcript.Clear();
        _text.Clear();

        // After an interruption the user is usually still speaking; the start of the next turn closes that sentence, not this turn.
        if (!interrupted)
        {
            CompleteInput(list);
        }
    }

    private OutputTextAudioRealtimeServerMessage Output(RealtimeServerMessageType type, string? text = null, string? audio = null) =>
        new(type) { ResponseId = _responseId, ItemId = _itemId, ContentIndex = 0, Text = text, Audio = audio };

    private string NextItemId() => idPrefix + "item_" + (++_itemsCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static RealtimeServerMessage Message(RealtimeServerMessageType type) => new() { Type = type };

    private static FunctionCallContent FunctionCall(string id, string name, JsonElement call)
    {
        if (call.TryGetProperty("args", out var given) && given.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
        {
            // Arguments that are not an object: a call with an error and the raw text, as in chat, not an empty dictionary,
            // so the voice tool loop returns an argument error to the model instead of running the tool without arguments.
            var unreadable = ZiarnoJson.CreateFunctionCall(id, name, given);
            unreadable.RawRepresentation = call.Clone();
            return unreadable;
        }

        try
        {
            var arguments = call.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object
                ? ZiarnoJson.ParseArguments(args.GetRawText())
                : new Dictionary<string, object?>();
            return new FunctionCallContent(id, name, arguments) { RawRepresentation = call.Clone() };
        }
        catch (JsonException ex)
        {
            return new FunctionCallContent(id, name) { Exception = ex };
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>
/// Session options that Ziarno passes to the provider: what <see cref="RealtimeSessionOptions"/> from Microsoft.Extensions.AI does not
/// have yet (reasoning, end-of-utterance detection details, noise reduction). An application can use them in code instead of the plain
/// options; values from code take precedence over the task configuration, except for the model, voice and limits.
/// </summary>
[Experimental("MEAI001")]
public sealed class ZiarnoRealtimeSessionOptions : RealtimeSessionOptions
{
    /// <summary>Model reasoning (<c>low</c> — shorter silence before the answer).</summary>
    public ReasoningEffort? Reasoning { get; init; }

    /// <summary>
    /// End-of-utterance detection. When null, taken from <see cref="RealtimeSessionOptions.VoiceActivityDetection"/> (Enabled = false →
    /// push-to-talk) or the provider's default.
    /// </summary>
    public RealtimeTurnDetectionOptions? TurnDetection { get; init; }

    /// <summary>Noise reduction: <c>near_field</c>, <c>far_field</c>, <c>none</c>.</summary>
    public string? NoiseReduction { get; init; }

    /// <summary>Conversation language (BCP-47, e.g. <c>pl-PL</c>). In Gemini Live, the language the model speaks.</summary>
    public string? Language { get; init; }

    /// <summary>
    /// Truncation of the conversation context (OpenAI and Azure OpenAI, session field <c>truncation</c>). Takes precedence over
    /// <c>Realtime:Tasks:{t}:Truncation</c>. Ignored by Gemini Live (it has a sliding window in the provider settings).
    /// </summary>
    public RealtimeTruncationOptions? Truncation { get; init; }

    /// <summary>
    /// Sideband channel: identifier of an existing WebRTC call (<c>rtc_…</c> from <c>POST /v1/realtime/calls</c>) that the session attaches
    /// to instead of starting a new conversation. The browser talks to the provider directly, while through this session the server sees
    /// events, executes tools, counts the cost and enforces limits; ending the session (also by a limit) hangs up the call.
    /// OpenAI and Azure OpenAI only. No failover: the call exists at one model (<see cref="CallModel"/>).
    /// </summary>
    public string? CallId { get; init; }

    /// <summary>Alias of the model on which the call <see cref="CallId"/> was created (null — the task's primary model).</summary>
    public string? CallModel { get; init; }

    /// <summary>
    /// Continues a conversation whose session at another model has just failed: counters and limits carry on, and the new model receives the
    /// conversation history. Null — a new conversation.
    /// </summary>
    public RealtimeContinuation? Continuation { get; init; }
}

/// <summary>
/// A conversation taken over by the task's next model after its session failed midway. A session established with this value counts cost,
/// turns and time from the start of the whole conversation, so the task's limits and the summary cover all its parts. Not used in the sideband channel.
/// </summary>
[Experimental("MEAI001")]
public sealed class RealtimeContinuation(RealtimeSessionInfo previous)
{
    /// <summary>State of the conversation from the session that failed. Its model is not considered again.</summary>
    public RealtimeSessionInfo Previous { get; } = previous ?? throw new ArgumentNullException(nameof(previous));

    /// <summary>Aliases of other models that failed earlier in this conversation. They are skipped too, so that it does not circle between failed models.</summary>
    public IReadOnlyCollection<string> ExcludedModels { get; init; } = [];

    /// <summary>The error that ended the previous session; it is recorded in model health (circuit breaker). Null — an ordinary close by the provider.</summary>
    public LlmException? Failure { get; init; }

    /// <summary>
    /// Conversation history for the new model, prepared by the caller, with user and tool content already marked as data
    /// (<see cref="Tools.UntrustedData"/>). OpenAI and Azure receive it as a conversation item after the configuration is confirmed, Gemini Live
    /// at the end of the session instructions (it does not accept history during a session without a model response).
    /// </summary>
    public string? History { get; init; }
}

/// <summary>Cancel the model's response (e.g. the application detected a barge-in on its side).</summary>
[Experimental("MEAI001")]
public sealed class CancelResponseRealtimeClientMessage : RealtimeClientMessage
{
    /// <summary>Response to cancel; null — the current one.</summary>
    public string? ResponseId { get; init; }
}

/// <summary>Clear the user's uncommitted audio (push-to-talk: the button was released without an utterance).</summary>
[Experimental("MEAI001")]
public sealed class ClearInputAudioBufferRealtimeClientMessage : RealtimeClientMessage;

/// <summary>
/// Truncate the model's utterance in the history to what the user actually heard (after a barge-in); otherwise the model "remembers"
/// sentences nobody heard. Only the application knows the playback time (the browser plays the audio in real time).
/// </summary>
[Experimental("MEAI001")]
public sealed class TruncateConversationItemRealtimeClientMessage(string itemId, int audioEndMs, int contentIndex = 0) : RealtimeClientMessage
{
    public string ItemId { get; } = itemId;

    public int ContentIndex { get; } = contentIndex;

    /// <summary>How many milliseconds of the utterance's audio the user heard.</summary>
    public int AudioEndMs { get; } = audioEndMs;
}

/// <summary>
/// Server message types that Microsoft.Extensions.AI does not name, shared by all providers. Provider events without an equivalent get
/// a type equal to the event name (e.g. <c>conversation.item.truncated</c>) and the raw content in
/// <see cref="RealtimeServerMessage.RawRepresentation"/> (<see cref="System.Text.Json.JsonElement"/>).
/// </summary>
[Experimental("MEAI001")]
public static class ZiarnoRealtimeMessageTypes
{
    /// <summary>The session was created at the provider (with the provider's default configuration).</summary>
    public static RealtimeServerMessageType SessionCreated { get; } = new("ziarno.session_created");

    /// <summary>The provider accepted the session configuration.</summary>
    public static RealtimeServerMessageType SessionUpdated { get; } = new("ziarno.session_updated");

    /// <summary>
    /// The user started speaking (VAD): the signal to stop playback (barge-in). Message:
    /// <see cref="SpeechActivityRealtimeServerMessage"/>.
    /// </summary>
    public static RealtimeServerMessageType SpeechStarted { get; } = new("ziarno.speech_started");

    /// <summary>The user stopped speaking (VAD).</summary>
    public static RealtimeServerMessageType SpeechStopped { get; } = new("ziarno.speech_stopped");

    /// <summary>The user's audio was committed as an utterance (by VAD or <c>InputAudioBufferCommit</c>); a <see cref="SpeechActivityRealtimeServerMessage"/> with <c>ItemId</c>.</summary>
    public static RealtimeServerMessageType InputAudioCommitted { get; } = new("ziarno.input_audio_committed");

    /// <summary>Provider limits (requests, tokens) after a response.</summary>
    public static RealtimeServerMessageType RateLimitsUpdated { get; } = new("ziarno.rate_limits_updated");

    /// <summary>Ziarno ended the session (time limit, cost limit or budget): <see cref="RealtimeSessionEndedMessage"/>.</summary>
    public static RealtimeServerMessageType SessionEnded { get; } = new("ziarno.session_ended");

    /// <summary>
    /// The session moved to a new provider connection and continues the same conversation (Gemini Live: resumption handle after
    /// <c>goAway</c> or a dropped connection). Informational: the application does not have to do anything. A response interrupted by the
    /// drop ends earlier as <c>ResponseDone</c> with status <c>cancelled</c>.
    /// </summary>
    public static RealtimeServerMessageType SessionResumed { get; } = new("ziarno.session_resumed");

    /// <summary>
    /// The provider cancelled tool calls (Gemini Live <c>toolCallCancellation</c> — the user barged in):
    /// <see cref="ToolCallsCancelledRealtimeServerMessage"/>. The result of such a call is no longer sent to the model.
    /// </summary>
    public static RealtimeServerMessageType ToolCallsCancelled { get; } = new("ziarno.tool_calls_cancelled");
}

/// <summary>Start or end of the user's speech according to VAD, or the commit of an utterance (then without <see cref="AudioMs"/>).</summary>
[Experimental("MEAI001")]
public sealed class SpeechActivityRealtimeServerMessage : RealtimeServerMessage
{
    /// <param name="type"><see cref="ZiarnoRealtimeMessageTypes.SpeechStarted"/>, <see cref="ZiarnoRealtimeMessageTypes.SpeechStopped"/> or <see cref="ZiarnoRealtimeMessageTypes.InputAudioCommitted"/>.</param>
    public SpeechActivityRealtimeServerMessage(RealtimeServerMessageType type) => Type = type;

    /// <summary>The conversation item that will be created from this utterance.</summary>
    public string? ItemId { get; init; }

    /// <summary>Point in the session's input audio (ms from the start) at which the speech started or ended.</summary>
    public int? AudioMs { get; init; }
}

/// <summary>
/// Tool calls cancelled by the provider (Gemini Live). The MEAI tool loop may already be executing them; they cannot be stopped, but
/// the result does not reach the model. The application can, for example, undo the effect of a write operation.
/// </summary>
[Experimental("MEAI001")]
public sealed class ToolCallsCancelledRealtimeServerMessage : RealtimeServerMessage
{
    public ToolCallsCancelledRealtimeServerMessage(IReadOnlyList<string> callIds)
    {
        Type = ZiarnoRealtimeMessageTypes.ToolCallsCancelled;
        CallIds = callIds;
    }

    /// <summary>Identifiers of the cancelled calls (<c>FunctionCallContent.CallId</c>).</summary>
    public IReadOnlyList<string> CallIds { get; }
}

/// <summary>Why Ziarno ended the session.</summary>
public enum RealtimeEndReason
{
    /// <summary>The session time was exceeded (<see cref="RealtimeTaskOptions.MaxSessionSeconds"/>).</summary>
    MaxDuration,

    /// <summary>The session cost was exceeded (<see cref="RealtimeTaskOptions.MaxSessionCost"/>).</summary>
    MaxCost,

    /// <summary>The budget of the tenant or user (<see cref="Budgets.ILlmBudget"/>) does not allow the conversation to continue.</summary>
    BudgetExceeded,

    /// <summary>The number of model responses was reached (<see cref="RealtimeTaskOptions.MaxTurns"/>).</summary>
    MaxTurns,
}

/// <summary>
/// Last message of a session ended by Ziarno: the reason and a description for the application (e.g. for a "the conversation took too
/// long" notice). After it the stream ends and the provider connection is closed; further audio is neither sent nor charged.
/// </summary>
[Experimental("MEAI001")]
public sealed class RealtimeSessionEndedMessage : RealtimeServerMessage
{
    public RealtimeSessionEndedMessage(RealtimeEndReason reason, string detail)
    {
        Type = ZiarnoRealtimeMessageTypes.SessionEnded;
        Reason = reason;
        Detail = detail;
    }

    public RealtimeEndReason Reason { get; }

    /// <summary>Description: the limit and the value at which the session ended.</summary>
    public string Detail { get; }

    /// <summary>
    /// Details of the exceeded budget with <see cref="RealtimeEndReason.BudgetExceeded"/> (as in <see cref="LlmException.Budget"/>), for a
    /// message in the user's language; <see cref="Detail"/> then holds technical text with the payer's identifiers.
    /// </summary>
    public Budgets.BudgetExceededDetails? Budget { get; init; }
}

/// <summary>
/// What serves the session and how much it has cost so far — <c>session.GetService&lt;RealtimeSessionInfo&gt;()</c>. The cost grows after
/// every response and transcription (the same amounts as in the usage records).
/// </summary>
public sealed class RealtimeSessionInfo
{
    private readonly Lock _lock = new();
    private decimal _cost;
    private Dictionary<string, decimal>? _otherCosts;
    private int _responses;
    private long _inputTokens;
    private long _outputTokens;

    internal RealtimeSessionInfo(string task, string model, string provider, string providerModelId, string? currency, DateTimeOffset startedAt)
    {
        Task = task;
        Model = model;
        Provider = provider;
        ProviderModelId = providerModelId;
        Currency = currency;
        StartedAt = startedAt;
    }

    public string Task { get; }

    /// <summary>Configuration alias of the model that serves the session (after a possible failover while establishing it).</summary>
    public string Model { get; }

    public string Provider { get; }

    /// <summary>Identifier at the provider (deployment, model name).</summary>
    public string ProviderModelId { get; }

    public string? Currency { get; }

    public DateTimeOffset StartedAt { get; }

    /// <summary>Conversation and transcription costs by currency. Each read returns a separate snapshot.</summary>
    public IReadOnlyDictionary<string, decimal> CostByCurrency
    {
        get
        {
            lock (_lock)
            {
                var result = _otherCosts is null
                    ? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, decimal>(_otherCosts, StringComparer.OrdinalIgnoreCase);
                if (Currency is not null) result[Currency] = _cost;
                return result;
            }
        }
    }

    /// <summary>Session cost in <see cref="Currency"/>. For other currencies use <see cref="CostByCurrency"/>.</summary>
    public decimal Cost
    {
        get
        {
            lock (_lock)
            {
                return _cost;
            }
        }
    }

    /// <summary>Completed model responses (events with usage).</summary>
    public int Responses
    {
        get
        {
            lock (_lock)
            {
                return _responses;
            }
        }
    }

    public long InputTokens
    {
        get
        {
            lock (_lock)
            {
                return _inputTokens;
            }
        }
    }

    public long OutputTokens
    {
        get
        {
            lock (_lock)
            {
                return _outputTokens;
            }
        }
    }

    /// <summary>How many times the session moved to a new provider connection (Gemini Live resumption).</summary>
    public int Resumptions => Volatile.Read(ref _resumptions);

    private int _resumptions;

    internal void AddResumption() => Interlocked.Increment(ref _resumptions);

    /// <summary>
    /// Conversation turns: completed model responses, without responses that only contain tool calls (those are a step of the same turn).
    /// This is the counter for the <see cref="RealtimeTaskOptions.MaxTurns"/> limit. An interrupted response also counts (it was paid for).
    /// </summary>
    public int Turns => Volatile.Read(ref _turns);

    private int _turns;

    internal int AddTurn() => Interlocked.Increment(ref _turns);

    /// <summary>WebRTC call identifier when the session is a sideband channel; null — a regular server session.</summary>
    public string? CallId { get; internal set; }

    /// <summary>
    /// The application operation the session belongs to: <see cref="AiOperationScope.Current"/> at the time the session is established.
    /// Every usage record of the session (responses, transcriptions) carries it in <see cref="LlmUsageRecord.AiOperation"/>, also when
    /// another flow reads the stream. Null — the session was established outside an operation scope.
    /// </summary>
    public AiOperationContext? AiOperation { get; internal set; }

    /// <summary>Why Ziarno ended the session; null — the session is running, or the application or provider ended it.</summary>
    public RealtimeEndReason? EndReason { get; internal set; }

    /// <summary>Takes over the conversation counters from the session that failed, so that limits and the summary cover the whole conversation.</summary>
    internal void Continue(RealtimeSessionInfo previous)
    {
        lock (previous._lock)
        {
            (_cost, _responses, _inputTokens, _outputTokens) = (previous._cost, previous._responses, previous._inputTokens, previous._outputTokens);
            (_turns, _resumptions) = (previous.Turns, previous.Resumptions);
            _otherCosts = previous._otherCosts is null ? null : new(previous._otherCosts, StringComparer.OrdinalIgnoreCase);
            if (!string.Equals(Currency, previous.Currency, StringComparison.OrdinalIgnoreCase))
            {
                if (previous.Currency is { } old && _cost != 0m)
                    (_otherCosts ??= new(StringComparer.OrdinalIgnoreCase))[old] = _cost;
                _cost = Currency is not null && _otherCosts is not null && _otherCosts.Remove(Currency, out var current) ? current : 0m;
            }

            AiOperation ??= previous.AiOperation;
        }
    }

    internal decimal Add(decimal cost, bool response, long input, long output, string? currency = null)
    {
        lock (_lock)
        {
            if (currency is null || string.Equals(currency, Currency, StringComparison.OrdinalIgnoreCase))
            {
                _cost += cost;
            }
            else if (cost != 0m)
            {
                _otherCosts ??= new(StringComparer.OrdinalIgnoreCase);
                _otherCosts[currency] = _otherCosts.GetValueOrDefault(currency) + cost;
            }

            _inputTokens += input;
            _outputTokens += output;
            if (response)
            {
                _responses++;
            }

            return _cost;
        }
    }
}

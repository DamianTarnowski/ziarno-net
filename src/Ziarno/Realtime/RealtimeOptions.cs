namespace Ziarno;

/// <summary>
/// Realtime voice: voice tasks are separate from chat tasks because they have different settings (voice, end-of-utterance detection,
/// input transcription, session limits). Models come from the same catalog, <c>Ziarno:Models</c>. Section
/// <c>Ziarno:Realtime</c>.
/// </summary>
public sealed class RealtimeOptions
{
    /// <summary>Voice tasks of the application (<c>ai.Realtime("narrator")</c>).</summary>
    public Dictionary<string, RealtimeTaskOptions> Tasks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Longest session in seconds when the task does not set its own (default 1800 = 30 min): a forgotten session with an open microphone
    /// pays for every second of audio. 0 — no limit.
    /// </summary>
    public int MaxSessionSeconds { get; set; } = 1800;

    /// <summary>Highest session cost (sum of usage records) when the task does not set its own; null — no limit.</summary>
    public decimal? MaxSessionCost { get; set; }

    /// <summary>
    /// How long to wait for the connection and for the provider to confirm the session configuration (default 15 s); after that the task's
    /// next model is tried.
    /// </summary>
    public int ConnectTimeoutSeconds { get; set; } = 15;
}

/// <summary>Voice task: model, fallback models (only while establishing the session) and conversation settings.</summary>
public sealed class RealtimeTaskOptions
{
    /// <summary>
    /// Whether Ziarno invokes MEAI tool callbacks (default true). False leaves execution to the application while keeping transport, costs
    /// and limits; the stream does not end after a bare tool declaration.
    /// </summary>
    public bool InvokeTools { get; set; } = true;

    /// <summary>Alias of a realtime model from <c>Ziarno:Models</c> (e.g. <c>gpt-realtime-2.1-eu</c> on Azure).</summary>
    public string Model { get; set; } = "";

    /// <summary>
    /// Fallback models in order. They are tried only when establishing the session fails (connection refused, session configuration error,
    /// no answer within <see cref="RealtimeOptions.ConnectTimeoutSeconds"/>). A conversation in progress does not move to another model.
    /// </summary>
    public List<string> Fallback { get; set; } = [];

    /// <summary>Task instructions (prepended to the instructions from code, as in chat).</summary>
    public string? Instructions { get; set; }

    /// <summary>Voice (e.g. <c>marin</c>, <c>cedar</c>, <c>ash</c>; Gemini: <c>Aoede</c>, <c>Puck</c>, <c>Kore</c>). Configuration takes precedence over code.</summary>
    public string? Voice { get; set; }

    /// <summary>
    /// Voice per model (alias → voice), takes precedence over <see cref="Voice"/>: providers have different voices, and a fallback model may be
    /// at another provider (e.g. <c>{"gemini-live": "Aoede"}</c> with <c>Voice: "marin"</c> for OpenAI). An entry for a model outside the
    /// task is allowed (switching the provider by changing only <c>Model</c>); an alias that is not in <c>Models</c> stops startup.
    /// </summary>
    public Dictionary<string, string> Voices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Conversation language (BCP-47, e.g. <c>pl-PL</c>): in Gemini Live, the language the model speaks (<c>speechConfig.languageCode</c>);
    /// in OpenAI, the input transcription language when <c>Transcription:Language</c> is not set.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>Transcription of what the user says (a separate model, billed separately).</summary>
    public RealtimeTranscriptionOptions? Transcription { get; set; }

    /// <summary>End-of-utterance detection (VAD) and barge-in.</summary>
    public RealtimeTurnDetectionOptions? TurnDetection { get; set; }

    /// <summary>Model reasoning: <c>low</c> shortens the silence before the answer (gpt-realtime-2.1 accepts low…xhigh).</summary>
    public string? Reasoning { get; set; }

    /// <summary>Upper limit of one response (text + audio). Code (<c>RealtimeSessionOptions.MaxOutputTokens</c>) takes precedence.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>
    /// Response limit per model (alias → tokens); takes precedence over <see cref="MaxOutputTokens"/> and over the limit from code.
    /// Providers count audio differently — Gemini Live about 25 tokens per second of speech including thinking, OpenAI and Azure fewer — so
    /// one task limit with a fallback model at another provider either truncates one or restricts the other too little (e.g.
    /// <c>{"gemini-live": 2500}</c> with <c>MaxOutputTokens: 1000</c> for OpenAI). Keys are models from <c>Models</c>; an entry for a model
    /// outside the task is allowed (a configuration ready for a provider switch).
    /// </summary>
    public Dictionary<string, int> MaxOutputTokensByModel { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Truncation of the conversation context at OpenAI and Azure OpenAI (session field <c>truncation</c>): every turn pays for the whole
    /// conversation, so in long conversations it is worth keeping only the last part. Not set — the provider's default (<c>auto</c>).
    /// Gemini Live has its own sliding window in the provider settings (<c>Providers:{p}:Settings:LiveCompressionTriggerTokens</c>), which
    /// this field does not affect. Code (<c>ZiarnoRealtimeSessionOptions.Truncation</c>) takes precedence; a raw <c>truncation</c> field from
    /// <c>RawRepresentationFactory</c> takes precedence over both (MEAI convention).
    /// </summary>
    public RealtimeTruncationOptions? Truncation { get; set; }

    /// <summary>Input noise reduction: <c>near_field</c> (headset, phone), <c>far_field</c> (room microphone), <c>none</c>.</summary>
    public string? NoiseReduction { get; set; }

    /// <summary>Output: <c>audio</c> (default, with a transcript of the model's speech) or <c>text</c>.</summary>
    public List<string>? OutputModalities { get; set; }

    /// <summary>Longest session in seconds (null — <see cref="RealtimeOptions.MaxSessionSeconds"/>; 0 — no limit).</summary>
    public int? MaxSessionSeconds { get; set; }

    /// <summary>Highest session cost (null — <see cref="RealtimeOptions.MaxSessionCost"/>; 0 — no limit).</summary>
    public decimal? MaxSessionCost { get; set; }

    /// <summary>
    /// Maximum number of conversation turns (model responses; a response with only tool calls is not a separate turn). After the N-th
    /// response the session ends (<see cref="RealtimeEndReason.MaxTurns"/>), and a browser call with a sideband channel is hung up.
    /// Null or 0 — no limit. Works in server sessions and in the sideband channel; Ziarno does not count a browser that is connected
    /// directly without a sideband channel.
    /// </summary>
    public int? MaxTurns { get; set; }

    /// <summary>
    /// Timeout in seconds for checking this task in <c>ai.CheckAsync()</c>. Takes precedence over the timeout from the call and over the
    /// computed one (like the chat setting <c>Tasks:{t}:CheckTimeoutSeconds</c>). Not set — computed.
    /// </summary>
    public int? CheckTimeoutSeconds { get; set; }

    /// <summary>
    /// Required data residency of the voice task, like <see cref="TaskOptions.Residency"/>. It applies to the session models (primary and
    /// fallbacks) and to the transcription models, because all of them hear the user's voice. Not set — <see cref="ComplianceOptions.Residency"/>;
    /// <c>any</c> — no requirement.
    /// </summary>
    public string? Residency { get; set; }

    /// <summary>
    /// Sensitive data: like <see cref="TaskOptions.Sensitive"/>, the task may use only <see cref="ModelOptions.Local"/> models, fallback models
    /// included and the models of the transcription too.
    /// </summary>
    public bool Sensitive { get; set; }
}

/// <summary>Input transcription: a model from the catalog, plus hints.</summary>
public sealed class RealtimeTranscriptionOptions
{
    /// <summary>
    /// Alias of the transcription model from <c>Ziarno:Models</c> (e.g. <c>gpt-4o-transcribe</c>, <c>gpt-live-transcribe</c>). Azure looks for
    /// a deployment with this name on the same resource as the realtime model (exception: the built-in <c>whisper-1</c>), so the
    /// transcription model must have the same provider as the session model.
    /// </summary>
    public string Model { get; set; } = "";

    /// <summary>
    /// Transcription models at other providers, for the task's fallback models at another provider (e.g. OpenAI → Azure). For each session
    /// model the first transcription model of the same provider is chosen.
    /// </summary>
    public List<string> Fallback { get; set; } = [];

    /// <summary>Language of the utterances (ISO-639-1, e.g. <c>pl</c>); improves accuracy and latency.</summary>
    public string? Language { get; set; }

    /// <summary>Hint for the transcription (proper names, vocabulary).</summary>
    public string? Prompt { get; set; }
}

/// <summary>
/// Truncation of the conversation context (OpenAI Realtime GA, session field <c>truncation</c>). <c>auto</c> — the provider's default
/// (truncates when the conversation exceeds the model's window); <c>disabled</c> — no truncation (an error once the window is exceeded);
/// <c>retention_ratio</c> — once the limit is exceeded, the fraction <see cref="RetentionRatio"/> of the conversation after the
/// instructions is kept, and <see cref="PostInstructionsTokens"/> sets that limit lower than the model's window (e.g. 12,000: every turn
/// pays for at most that much context).
/// </summary>
public sealed class RealtimeTruncationOptions
{
    /// <summary><c>auto</c>, <c>disabled</c> or <c>retention_ratio</c>.</summary>
    public string Type { get; set; } = "auto";

    /// <summary>Only <c>retention_ratio</c> (required): what part of the conversation after the instructions is kept after truncation, 0–1 (e.g. 0.8).</summary>
    public double? RetentionRatio { get; set; }

    /// <summary>
    /// Only <c>retention_ratio</c>: maximum tokens of the conversation after the instructions (including tool definitions) before truncation
    /// (<c>token_limits.post_instructions</c>); not more than the model's window minus the response limit. Not set — the provider's limit.
    /// </summary>
    public int? PostInstructionsTokens { get; set; }
}

/// <summary>Detection of the end of the user's utterance (VAD).</summary>
public sealed class RealtimeTurnDetectionOptions
{
    /// <summary>
    /// <c>server_vad</c> (volume threshold and silence — predictable, suited to loud backgrounds), <c>semantic_vad</c> (ends by the meaning of
    /// the sentence) or <c>none</c> (push-to-talk: the application commits the utterance and requests the response itself).
    /// </summary>
    public string? Type { get; set; }

    /// <summary>Activation threshold 0–1 (server_vad; higher — fewer reactions to background noise).</summary>
    public double? Threshold { get; set; }

    /// <summary>How much audio from before the detected speech to include (server_vad, ms).</summary>
    public int? PrefixPaddingMs { get; set; }

    /// <summary>How much silence ends an utterance (server_vad, ms).</summary>
    public int? SilenceMs { get; set; }

    /// <summary>Whether the user's speech interrupts the model's response (barge-in; default yes).</summary>
    public bool? Interrupt { get; set; }

    /// <summary>Whether the end of an utterance triggers a response by itself (default yes).</summary>
    public bool? CreateResponse { get; set; }

    /// <summary>How quickly semantic_vad ends the turn: <c>low</c>, <c>medium</c>, <c>high</c>, <c>auto</c>.</summary>
    public string? Eagerness { get; set; }
}

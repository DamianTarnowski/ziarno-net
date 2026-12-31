using System.Diagnostics.CodeAnalysis;
using Ziarno.Providers;

namespace Ziarno;

/// <summary>
/// Ziarno configuration (by default the <c>Ziarno</c> section in appsettings). Three levels:
/// <list type="bullet">
/// <item><b>Providers</b>: where requests are sent (type, endpoint, key),</item>
/// <item><b>Models</b>: aliases of models at the providers (deployment, default reasoning, pricing),</item>
/// <item><b>Tasks</b>: application tasks ("ocr", "chat", "classification") that point to a model and its fallback models.</item>
/// </list>
/// Application code asks for a task (<c>ai.Chat("ocr")</c>), not for a model, so changing the model is a configuration change.
/// </summary>
public sealed class ZiarnoOptions
{
    public const string SectionName = "Ziarno";

    /// <summary>
    /// Language of the texts that Ziarno itself writes for a model or an end user (<see cref="ZiarnoTexts"/>). The setting applies to the whole
    /// process as soon as the client is created. Null (default) leaves <see cref="ZiarnoTexts.Language"/> as it is: English unless changed.
    /// </summary>
    public ZiarnoLanguage? Language { get; set; }

    /// <summary>
    /// Format of the audit JSON: 2 (default, English names) or 1 (Polish names, for journals that already use them). It applies to the whole process
    /// as soon as the client is created. Null leaves <c>AiAuditSchema.Version</c> as it is.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.Evidence)]
    public int? AuditSchema { get; set; }

    public Dictionary<string, ProviderOptions> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, ModelOptions> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, TaskOptions> Tasks { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, EmbeddingModelOptions> Embeddings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Retired model names → successors (for example <c>gpt-6-sol</c> → <c>gpt-6.1-sol-eu</c>). They are replaced at startup, with a warning
    /// in the log: one place for model migration instead of searching for names in code.
    /// </summary>
    public Dictionary<string, string> RetiredModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public RetryOptions Retry { get; set; } = new();

    public FailoverOptions Failover { get; set; } = new();

    /// <summary>Network connections to providers: detection of dead connections (<c>Ziarno:Transport</c>).</summary>
    public TransportOptions Transport { get; set; } = new();

    public ToolOptions Tools { get; set; } = new();

    /// <summary>Realtime voice: voice tasks and session limits (<c>ai.Realtime("task")</c>).</summary>
    public RealtimeOptions Realtime { get; set; } = new();

    /// <summary>Speech: synthesis (<c>ai.TextToSpeech("task")</c>) and transcription (<c>ai.SpeechToText("task")</c>).</summary>
    public SpeechOptions Speech { get; set; } = new();

    /// <summary>Images: generation and editing (<c>ai.Images("task")</c>, section <c>Ziarno:Images:Tasks</c>).</summary>
    public ImagesOptions Images { get; set; } = new();

    /// <summary>Video: clip generation in the background (<c>ai.Video("task")</c>, section <c>Ziarno:Video:Tasks</c>).</summary>
    public VideoOptions Video { get; set; } = new();

    /// <summary>
    /// OpenTelemetry traces (GenAI conventions) for every chat model and embedding call, without prompt content. Source:
    /// <see cref="ZiarnoTelemetry.SourceName"/> (decision models and reranking are always traced; without a listener this costs nothing).
    /// </summary>
    public bool Telemetry { get; set; } = true;

    /// <summary>
    /// Whether missing provider credentials (API key, Google ADC file) stop application startup; true by default. With false
    /// (<c>Ziarno:FailOnMissingCredentials</c>) such a provider only means non-working models: a warning in the log at startup, the state
    /// <see cref="ModelState.NotConfigured"/> in <see cref="IZiarno.ModelStatuses"/>, a Degraded health check, and the task moves
    /// on to the next model immediately (without an HTTP call) or, without a next model, ends immediately with an
    /// <see cref="LlmException"/> (<see cref="LlmErrorKind.Unauthorized"/>). Intended for environments where the credentials of a fallback
    /// provider may be missing (a server without a Vertex ADC file, a developer machine without an OpenAI key). Structural configuration errors
    /// (unknown model, provider or type, missing Endpoint for Azure) always stop startup.
    /// </summary>
    public bool FailOnMissingCredentials { get; set; } = true;

    /// <summary>
    /// Fills in missing pricing (<c>Pricing == null</c>) of models and embeddings not marked <c>Local: true</c>
    /// from the verified catalog <see cref="KnownModelPricing"/>. <see langword="false"/> by default. An explicit
    /// <c>Pricing</c> in the configuration always takes precedence, and unknown models stay without pricing.
    /// </summary>
    public bool UseKnownPricing { get; set; }

    /// <summary>
    /// Legal requirements on the configuration: data residency (<see cref="ComplianceOptions.Residency"/>, <c>Tasks:{t}:Residency</c>)
    /// and sensitive data (<see cref="TaskOptions.Sensitive"/>). Enforced strictly in production and leniently (a warning instead of
    /// stopping startup) in development and test environments. Section <c>Ziarno:Compliance</c>.
    /// </summary>
    public ComplianceOptions Compliance { get; set; } = new();
}

/// <summary>Provider: type (for example <c>AzureOpenAI</c>, <c>OpenAI</c>, <c>Ollama</c>), endpoint and key.</summary>
public sealed class ProviderOptions
{
    public string Type { get; set; } = "";

    /// <summary>
    /// The complete base address. For <c>OpenAI</c> and <c>OpenAICompatible</c> it usually ends with <c>/v1</c>, because Ziarno adds only the last part,
    /// such as <c>/responses</c>; for Azure it is the address of the resource. Not set: the public address of the provider.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>API key. Keep it in user secrets or an environment variable, not in appsettings in the repository.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Timeout of a whole non-streaming call (600 s by default).</summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>Settings specific to the provider type (for example <c>Store</c>, <c>StrictTools</c>, <c>KeepAlive</c>).</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A copy with the task's timeouts. When you add a property to this class, add it here too; otherwise the client of a task with its own
    /// limit would not get it.
    /// </summary>
    internal ProviderOptions WithTimeouts(int? timeoutSeconds, int? headersTimeoutSeconds)
    {
        var copy = new ProviderOptions
        {
            Type = Type,
            Endpoint = Endpoint,
            ApiKey = ApiKey,
            TimeoutSeconds = timeoutSeconds ?? TimeoutSeconds,
            Settings = new(Settings, StringComparer.OrdinalIgnoreCase),
        };
        if (headersTimeoutSeconds is int headers)
        {
            copy.Settings["HeadersTimeoutSeconds"] = headers.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return copy;
    }
}

/// <summary>Alias of a model at a provider.</summary>
public sealed class ModelOptions
{
    /// <summary>Provider name from the <c>Providers</c> section.</summary>
    public string Provider { get; set; } = "";

    /// <summary>Identifier at the provider (for Azure, the deployment name, for example <c>gpt-6.1-sol-eu</c>).</summary>
    public string Model { get; set; } = "";

    /// <summary>Optional pinning of the transport to an approved LiteLLM deployment.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public LiteLlmModelPin? LiteLlmPin { get; set; }

    /// <summary>Default reasoning effort: <c>none</c>, <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>.</summary>
    public string? Reasoning { get; set; }

    /// <summary>
    /// The lowest effort the model accepts (for example <c>low</c> for <c>gpt-6.1-sol</c>, which rejects <c>none</c> with a 400 error).
    /// A lower request is raised to this level.
    /// </summary>
    public string? MinReasoning { get; set; }

    /// <summary>
    /// Default speed mode of the model (<c>standard</c> or <c>fast</c>, for example Anthropic Fast Mode: about 2.5 × faster at 2 × the rate).
    /// Overridden by <see cref="TaskOptions.Speed"/> and <see cref="ZiarnoKeys.Speed"/>.
    /// </summary>
    public string? Speed { get; set; }

    public int? MaxOutputTokens { get; set; }

    /// <summary>
    /// The model runs on your own hardware. Only such models serve <c>Sensitive</c> tasks; they also meet every residency
    /// requirement (<see cref="Residency"/>), because the data does not leave your own infrastructure.
    /// </summary>
    public bool Local { get; set; }

    /// <summary>
    /// Where the provider processes this model's data: a region or several comma-separated regions, for example <c>eu</c> for
    /// Azure Data Zone EU deployments (<c>gpt-6.1-sol-eu</c>, <c>gpt-6-luna-eu</c>) and Vertex in <c>europe-west4</c>/<c>eu</c>. The declaration
    /// is explicit: Ziarno does not guess the region from the model or provider name (OpenAI with a key and Vertex <c>global</c> have no
    /// EU residency). A task with a residency requirement (<see cref="TaskOptions.Residency"/>, <see cref="ComplianceOptions.Residency"/>)
    /// accepts only models with that region or <see cref="Local"/>.
    /// </summary>
    public string? Residency { get; set; }

    public ModelPricing? Pricing { get; set; }

    /// <summary>
    /// Local tokenizer of the token counter, for example <c>o200k_base</c> (from a separate tokenizer package registered in DI),
    /// or <c>none</c> to always use characters-per-token ratios. By default, models of <c>OpenAI</c>/<c>AzureOpenAI</c> providers count with
    /// <c>o200k_base</c> when it is registered, and the rest use the measured ratios of their family. The name of a tokenizer that is not in DI
    /// stops startup.
    /// </summary>
    public string? Tokenizer { get; set; }

    /// <summary>
    /// A single characters-per-token ratio for this model instead of the measured family profile, for example for a local model
    /// with a known tokenizer. Replaces the tokenizer. Calibrated from real usage, like every ratio-based estimate.
    /// </summary>
    public double? CharsPerToken { get; set; }
}

/// <summary>Application task: which model to use, what replaces it during an outage and with which settings.</summary>
public sealed class TaskOptions
{
    /// <summary>Uses the `ILiteLlmBudgetPolicy` service to authorize spending in this task.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public bool UseLiteLlmBudgetPolicy { get; set; }

    /// <summary>Model alias from Models for the explicitly allowed switch after the budget is exhausted.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public string? LiteLlmBudgetLocalModel { get; set; }

    /// <summary>Model alias from the <c>Models</c> section.</summary>
    public string Model { get; set; } = "";

    /// <summary>Approved prompt and requirements for the LiteLLM deployments intended for this task.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public LiteLlmTaskApproval? LiteLlmApproval { get; set; }

    /// <summary>Fallback models in order, used when the primary is unavailable, overloaded or out of quota.</summary>
    public List<string> Fallback { get; set; } = [];

    /// <summary>System instructions of the task (placed before the instructions from the call).</summary>
    public string? Instructions { get; set; }

    public string? Reasoning { get; set; }

    public int? MaxOutputTokens { get; set; }

    public float? Temperature { get; set; }

    /// <summary>
    /// Maximum number of tool rounds in one call (<see cref="ToolOptions.MaxRounds"/> by default). Once exhausted, the last
    /// model round is sent with <c>tool_choice: none</c>, and the tool definitions stay in the request.
    /// </summary>
    public int? MaxToolRounds { get; set; }

    /// <summary>
    /// Maximum number of tool calls in one turn (one <c>GetResponseAsync</c> / <c>GetStreamingResponseAsync</c>), in all rounds
    /// together, counted before execution; null means no limit. When the limit is reached, the last model round is sent with
    /// <c>tool_choice: none</c> and with the tool definitions (for the prompt cache; Anthropic requires the definitions when the
    /// history contains <c>tool_use</c>). Calls above the limit in the same round are not executed and the model gets a short
    /// notice about the limit, also with <see cref="ToolErrors"/> = <see cref="ToolErrorMode.Fail"/> (the limit is a boundary of the turn, not
    /// a model error). The calls that run are the first ones in the order of the model's response.
    /// </summary>
    public int? MaxToolCalls { get; set; }

    /// <summary>
    /// Limit of attempts to execute writing tools in one turn (all rounds): <see cref="Tools.Toolbox.Write"/> or
    /// <see cref="Tools.GeneratedAIFunction.Writes"/>. Reads do not use up this limit; an excess write gets a notice
    /// about the limit and is not executed. Not set means no limit; the value must be positive. The counter is independent of <see cref="MaxToolCalls"/>.
    /// A slot is taken after the guard and the cancellation check, before the callback or the journal: an execution error, a business
    /// refusal returned by the callback and a journal replay use up a slot; merely waiting for approval in Suggest mode does not.
    /// Concurrent writes reserve slots atomically.
    /// </summary>
    public int? MaxWriteCalls { get; set; }

    /// <summary>
    /// What a tool call error does: <see cref="ToolErrorMode.Model"/> (default): the model gets "Error: …" and can
    /// correct itself; <see cref="ToolErrorMode.Fail"/>: no second chance, an unknown tool, invalid arguments or a tool exception
    /// end the turn with a <see cref="Tools.ToolCallException"/>. Calls above <see cref="MaxToolCalls"/> or <see cref="MaxWriteCalls"/> are not
    /// an error (they are not executed and the model gets a notice about the limit).
    /// </summary>
    public ToolErrorMode ToolErrors { get; set; }

    /// <summary>
    /// With <see cref="ToolErrors"/> = <see cref="ToolErrorMode.Fail"/> and <c>ChatOptions.AllowMultipleToolCalls = false</c>, several
    /// calls in one round also end the turn with an exception (<see cref="Tools.ToolCallFailure.ParallelCalls"/>). Off by default: the flag
    /// is honored by OpenAI/Azure (Responses: <c>parallel_tool_calls: false</c>) and Anthropic (<c>disable_parallel_tool_use</c>), but
    /// Gemini has no equivalent and was measured to return several calls. Enable it only in tasks without Gemini models.
    /// </summary>
    public bool FailOnParallelToolCalls { get; set; }

    /// <summary>
    /// Timeout of one model round in seconds: from sending the request to the end of the response, in streaming to the last
    /// chunk. Tools run between rounds, so the clock is stopped during that time. Exceeding it is a model timeout
    /// (<see cref="LlmErrorKind.Timeout"/>): with a fallback model, an immediate failover of this round; without one,
    /// retries as for any timeout. Not set means no round limit (the provider limits remain).
    /// </summary>
    public int? RoundTimeoutSeconds { get; set; }

    /// <summary>
    /// How many times to retry a transient error (429, 5xx, broken connection, timeout) on the same model in this task;
    /// replaces <see cref="RetryOptions.MaxRetries"/> (for example 4 for Vertex in chat, 2 in invoice reading). In chat it also replaces
    /// <see cref="RetryOptions.RetriesWithFallback"/>, so it applies with a fallback model too, together with the ordinary
    /// <see cref="RetryOptions.MaxRetryAfterSeconds"/>. The other retry settings (delays, a timeout when a fallback exists) come from
    /// <see cref="ZiarnoOptions.Retry"/>. 0 means no retries. Not set means the global value.
    /// </summary>
    public int? MaxRetries { get; set; }

    /// <summary>
    /// Strict mode of tool schemas in this task; replaces the provider setting <c>Settings:StrictTools</c> (OpenAI,
    /// Azure, Anthropic; true by default). False sends tool definitions without <c>strict</c> (OpenAI/Azure: <c>strict: false</c>), with the
    /// schema as declared. From code: <see cref="ZiarnoKeys.StrictTools"/> in <c>ChatOptions.AdditionalProperties</c> (takes precedence).
    /// Gemini and Ollama do not use it. Not set means the provider setting.
    /// </summary>
    public bool? StrictTools { get; set; }

    /// <summary>
    /// Prompt cache lifetime in this task (<c>5m</c>, <c>1h</c> or <c>off</c>, which means no cache write, for single-use prompts, also in
    /// GPT-6 and Gemini 4): for Anthropic it sets <c>ttl: "1h"</c> for long
    /// sessions with pauses above 5 minutes (a 1h write costs 2 × input instead of 1.25 ×). From code: <see cref="ZiarnoKeys.PromptCacheTtl"/>
    /// (takes precedence). Not set means the provider setting (<c>Settings:PromptCacheTtl</c>, 5m by default). Only Anthropic sets the lifetime.
    /// </summary>
    public string? PromptCacheTtl { get; set; }

    /// <summary>
    /// Whether this task places an explicit rolling cache point on the last cacheable history block before the current user turn
    /// (Anthropic; not set by default = <c>false</c>). From code: <see cref="ZiarnoKeys.CacheConversationPrefix"/>
    /// (takes precedence). Other providers ignore it.
    /// </summary>
    public bool? CacheConversationPrefix { get; set; }

    /// <summary>
    /// Nudge after an empty turn in this task; replaces <see cref="ToolOptions.EmptyTurnNudge"/>. Empty text turns it off.
    /// Not set means the global setting.
    /// </summary>
    public string? EmptyTurnNudge { get; set; }

    /// <summary>
    /// Verbosity of the answer in the Responses API (<c>text.verbosity</c>: <c>low</c>, <c>medium</c>, <c>high</c>) for OpenAI
    /// and Azure models in this task; other providers ignore it. From code: <see cref="ZiarnoKeys.Verbosity"/> in
    /// <c>ChatOptions.AdditionalProperties</c> (takes precedence).
    /// </summary>
    public string? Verbosity { get; set; }

    /// <summary>
    /// Which reasoning from previous turns the model sees in the Responses API (<c>reasoning.context</c>: <c>auto</c>, <c>all_turns</c>,
    /// <c>current_turn</c>) for OpenAI and Azure models in this task; other providers ignore it. From code:
    /// <see cref="ZiarnoKeys.ReasoningContext"/> (takes precedence).
    /// </summary>
    public string? ReasoningContext { get; set; }

    /// <summary>
    /// Speed mode of the task (<c>standard</c> or <c>fast</c>, for example Anthropic Fast Mode for Claude Fable 5.2 and Opus).
    /// Models without a fast mode (for example Haiku after a failover) and the Batch API ignore <c>fast</c>; the higher rate is charged
    /// only when the provider confirms <c>usage.speed == "fast"</c>. From code: <see cref="ZiarnoKeys.Speed"/>.
    /// </summary>
    public string? Speed { get; set; }

    /// <summary>
    /// Timeout of a non-streaming call in this task; replaces <see cref="ProviderOptions.TimeoutSeconds"/> of its models' providers.
    /// Intended for tasks that take long by nature (generating a course, a long document) when the provider has a short limit
    /// suited to interactive tasks: with a fallback model, exceeding the limit is an immediate failover, so too short a limit
    /// would interrupt a generation that is running correctly. It can also shorten the provider limit.
    /// </summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>
    /// Timeout for the response headers in streaming in this task; replaces the provider setting
    /// <c>Settings:HeadersTimeoutSeconds</c>.
    /// </summary>
    public int? HeadersTimeoutSeconds { get; set; }

    /// <summary>
    /// Sensitive data: the task may go only to <see cref="ModelOptions.Local"/> models, fallback models included.
    /// A configuration that breaks this fails validation at startup (fail-closed).
    /// </summary>
    public bool Sensitive { get; set; }

    /// <summary>
    /// Required data residency of the task, for example <c>eu</c>: every model of the route, primary and fallback, must have this region
    /// in <see cref="ModelOptions.Residency"/> or be <see cref="ModelOptions.Local"/>. Not set means <see cref="ComplianceOptions.Residency"/>;
    /// <c>any</c> means no requirement in this task (an exception to the global setting, for example a task on public data). A violation
    /// stops startup in strict mode (fail-closed, like <see cref="Sensitive"/>) and is a warning in relaxed mode
    /// (<see cref="ComplianceOptions.Mode"/>).
    /// </summary>
    public string? Residency { get; set; }

    /// <summary>
    /// Timeout for checking this task in <c>ai.CheckAsync()</c>, in seconds; takes precedence over the limit
    /// given in the call. Not set means the limit from the call, and without it 60 s or more when the task has longer limits of its own
    /// (<see cref="TimeoutSeconds"/>, <see cref="RoundTimeoutSeconds"/>): then that limit + 15 s.
    /// </summary>
    public int? CheckTimeoutSeconds { get; set; }

    /// <summary>
    /// Tool preselection in this task (on by default when <see cref="Tools.IToolSelector"/> is in DI); with false the model
    /// always gets the full tool list from the call.
    /// </summary>
    /// <remarks>
    /// With enforced <see cref="Sensitive"/> or a residency requirement, the global selector is skipped, because it does not declare
    /// the locality or the regions of the services to which it sends the conversation. The chat model then gets the full tool catalog.
    /// </remarks>
    public bool ToolPreselection { get; set; } = true;

    /// <summary>
    /// Hedging in this task: after how many seconds of silence the fallback model starts in parallel; null means <see cref="FailoverOptions.HedgeAfterSeconds"/>,
    /// 0 means no hedging. Enable it in live chat with a small context, not in document reading and long tasks: the loser
    /// of the race is cancelled, but the provider usually charges its input tokens anyway.
    /// </summary>
    public double? HedgeAfterSeconds { get; set; }

    /// <summary>
    /// In chat, a billing refusal recognized by the provider ends the task before a retry or a model change.
    /// It turns off hedging in the task. When the circuit breaker is open because of a known billing refusal, the model cannot be bypassed
    /// in favor of later fallbacks. Rate limits still allow failover. False by default.
    /// </summary>
    public bool StopOnBillingFailure { get; set; }

    /// <summary>
    /// Compaction of long conversations: when the history exceeds <see cref="CompactionOptions.ThresholdTokens"/>, the oldest full
    /// turns are replaced by a summary from an inexpensive task. The application still sends the whole history; Ziarno compacts the request once
    /// per call, before the tool loop, with cut points in steps (the prefix is stable between steps, so the provider cache is hit).
    /// Not set means no compaction (default).
    /// </summary>
    public CompactionOptions? Compaction { get; set; }
}

/// <summary>Embedding model.</summary>
public sealed class EmbeddingModelOptions
{
    public string Provider { get; set; } = "";

    public string Model { get; set; } = "";

    /// <summary>Vector truncation (for example 1024 for <c>text-embedding-3-large</c>), if the model supports it.</summary>
    public int? Dimensions { get; set; }

    /// <summary>How many texts to send in one request (128 by default).</summary>
    public int? BatchSize { get; set; }

    /// <summary>
    /// Maximum estimated token budget of one embedding batch (for example 24,000 for OpenAI/Azure).
    /// <c>null</c> means batching only by <see cref="BatchSize"/>. The estimate uses the family profile with a conservative
    /// lower bound for dense strings without spaces and CJK (for <c>cl100k_base</c> models leave about 15% of margin); retries
    /// cover the whole <c>GenerateAsync</c> call.
    /// </summary>
    public int? MaxTokensPerBatch { get; set; }

    /// <summary>
    /// Maximum estimated token limit of a single text before it is sent to the embedding API (for example 7,000 for windows of 8,192).
    /// <c>null</c> means no local block of a single item. Exceeding it ends with an <see cref="LlmException"/> of kind
    /// <see cref="LlmErrorKind.ContextTooLong"/> before anything is sent over HTTP. It must not exceed <see cref="MaxTokensPerBatch"/>.
    /// </summary>
    public int? MaxTokensPerItem { get; set; }

    public bool Local { get; set; }

    /// <summary>
    /// Where the provider processes texts of this embedding model, as in <see cref="ModelOptions.Residency"/>. Embeddings do not
    /// belong to tasks, so the requirement comes from <see cref="ComplianceOptions.Residency"/> (the whole application).
    /// </summary>
    public string? Residency { get; set; }

    public ModelPricing? Pricing { get; set; }
}

/// <summary>Model pricing in the currency <see cref="Currency"/> per million tokens.</summary>
public sealed class ModelPricing
{
    public string Currency { get; set; } = "USD";

    public decimal InputPerMillion { get; set; }

    /// <summary>Input tokens from the prefix cache (not set = the regular input price).</summary>
    public decimal? CachedInputPerMillion { get; set; }

    /// <summary>Output tokens, including reasoning tokens.</summary>
    public decimal OutputPerMillion { get; set; }

    /// <summary>
    /// Input tokens written to the provider's prompt cache. Anthropic: 1.25 × input for the 5-minute cache (the one Ziarno sets:
    /// instructions, documents in reading windows, RAG context), 2 × for the 1-hour cache (<see cref="CacheWrite1hInputPerMillion"/>).
    /// Not set means the regular input price.
    /// </summary>
    public decimal? CacheWriteInputPerMillion { get; set; }

    /// <summary>
    /// Input tokens written to the 1-hour prompt cache (<see cref="ZiarnoKeys.CacheWrite1hTokens"/>; Anthropic: 2 × input).
    /// Not set means <see cref="CacheWriteInputPerMillion"/> (or <see cref="InputPerMillion"/>).
    /// </summary>
    public decimal? CacheWrite1hInputPerMillion { get; set; }

    /// <summary>
    /// Long context threshold in input tokens (including cache reads and writes): a call with input <b>above</b> the
    /// threshold is charged entirely (input, cache and output) at the <c>LongContext…</c> rates. Not set means a model without a more
    /// expensive long context. Values as of November 2026: OpenAI GPT-6.x / 5.6: 272,000 ("more than 272K input tokens … for the full
    /// request"; Azure has the same "LongCo" meters, the threshold is assumed after OpenAI); Vertex Gemini 3.1 Pro: 200,000 (Flash 3.x has
    /// no threshold); Anthropic Claude Haiku 5.5: 100,000 (other 4.6+ models have no surcharge).
    /// </summary>
    public long? LongContextThresholdTokens { get; set; }

    /// <summary>Input above the threshold. Not set means <see cref="InputPerMillion"/>.</summary>
    public decimal? LongContextInputPerMillion { get; set; }

    /// <summary>
    /// Cache reads above the threshold. Not set means <see cref="CachedInputPerMillion"/> multiplied by the same multiplier as the input
    /// (for all three providers the cache is a constant fraction of the input price in long context too).
    /// </summary>
    public decimal? LongContextCachedInputPerMillion { get; set; }

    /// <summary>Cache writes above the threshold. Not set means <see cref="CacheWriteInputPerMillion"/> multiplied by the input multiplier.</summary>
    public decimal? LongContextCacheWriteInputPerMillion { get; set; }

    /// <summary>Writes to the 1-hour cache above the threshold. Not set means <see cref="CacheWrite1hInputPerMillion"/> multiplied by the input multiplier.</summary>
    public decimal? LongContextCacheWrite1hInputPerMillion { get; set; }

    /// <summary>
    /// Output above the threshold. Not set means <see cref="OutputPerMillion"/> (the output multiplier differs between providers: OpenAI and
    /// Gemini 1.5 ×, Haiku 5.5 5 ×, so it has to be given).
    /// </summary>
    public decimal? LongContextOutputPerMillion { get; set; }

    /// <summary>
    /// Takes the cost of a chat call from the provider's response instead of the rates: when the usage carries
    /// <see cref="ZiarnoKeys.ProviderCostNanos"/> (OpenRouter returns <c>usage.cost</c> in every response), the record, the budget and
    /// <c>GetCost()</c> use that value. When it is missing (not reported by the provider, a response without usage, an interrupted call), the
    /// rates of this pricing apply. The rates are also used to reserve budget before the call, so give at least approximate ones
    /// here too. The currency of the provider cost must be the pricing currency (OpenRouter: USD). The provider cost concerns one model call and
    /// the pipeline counts it per round; <see cref="Calculate(Microsoft.Extensions.AI.UsageDetails?)"/> on usage summed over rounds of which
    /// some had no provider cost counts only the rounds that had it. Not set means false.
    /// </summary>
    public bool? UseProviderCost { get; set; }

    /// <summary>Official Batch API discount of OpenAI and Anthropic: 50% of every rate.</summary>
    public const decimal DefaultBatchMultiplier = 0.5m;

    /// <summary>
    /// Cost multiplier of requests sent through the Batch API (<c>ai.Batch(task)</c>), applied to the whole cost at
    /// regular rates, including cache, cache writes and long context (the threshold is unchanged). Not set means 0.5, which is how OpenAI
    /// charges (price list of November 2026: the Batch column is half of every GPT-6.x rate, including cache, 30 min / 12 h writes and the rates
    /// above 272K) and Anthropic ("All usage is charged at 50 percent of the standard API prices"; cache and batch discounts
    /// combine; Haiku 5.5 above 100K: 0.25 / 1.25 = half of long context). Use another value only for a provider with a different
    /// discount (range 0–1].
    /// </summary>
    public decimal? BatchMultiplier { get; set; }

    /// <summary>Batch API cost multiplier: <see cref="BatchMultiplier"/> or <see cref="DefaultBatchMultiplier"/>.</summary>
    public decimal BatchRate => Current is var p && !ReferenceEquals(p, this) ? p.BatchRate : BatchMultiplier ?? DefaultBatchMultiplier;

    /// <summary>Cost of a request sent through the Batch API: the cost at regular pricing × <see cref="BatchRate"/>.</summary>
    public decimal CalculateBatch(Microsoft.Extensions.AI.UsageDetails? usage) => Current is var p && !ReferenceEquals(p, this)
        ? p.CalculateBatch(usage)
        : Calculate(usage) * BatchRate;

    /// <summary>Default cost multiplier of fast mode (<c>speed: "fast"</c>, Anthropic Fast Mode: 2 × every rate).</summary>
    public const decimal DefaultFastMultiplier = 2.0m;

    /// <summary>
    /// Cost multiplier of a call handled in fast mode (<see cref="ZiarnoKeys.FastSpeed"/> in <c>AdditionalCounts</c>): Claude with <c>speed: "fast"</c>
    /// and OpenAI with <c>service_tier</c> <c>fast</c> or <c>priority</c>.
    /// Not set means <see cref="DefaultFastMultiplier"/> (2.0 for Claude Fable 5.2 and Opus 5.5 and for GPT-6.1 Sol). The value must be ≥ 1.
    /// </summary>
    public decimal? FastMultiplier { get; set; }

    /// <summary>Cost multiplier of fast mode: <see cref="FastMultiplier"/> or <see cref="DefaultFastMultiplier"/>.</summary>
    public decimal FastRate => Current is var p && !ReferenceEquals(p, this) ? p.FastRate : FastMultiplier ?? DefaultFastMultiplier;

    /// <summary>
    /// From when this pricing applies; only in <see cref="Changes"/> entries. Give the offset, for example <c>2026-12-01T00:00:00Z</c>: .NET
    /// configuration reads a date without one in the time zone of the server.
    /// </summary>
    public DateTimeOffset? EffectiveFrom { get; set; }

    /// <summary>
    /// Announced price changes (for example the end of a provider's introductory price): from the entry's <see cref="EffectiveFrom"/>, costs are
    /// calculated at its rates without restarting the application. An entry gives <see cref="InputPerMillion"/> and <see cref="OutputPerMillion"/>;
    /// other rates and multipliers that it does not give are taken from the base pricing. The currency is always the base one. Rates read
    /// directly from the properties (not through <c>Calculate…</c>) come from the base pricing.
    /// </summary>
    public List<ModelPricing>? Changes { get; set; }

    private CompiledChanges? _compiledChanges;

    private sealed record CompiledChanges(List<ModelPricing> Source, ModelPricing BaseOnly, ModelPricing[] Merged);

    /// <summary>
    /// Pricing in effect at <paramref name="moment"/>: the latest <see cref="Changes"/> entry dated no later than that (completed
    /// with base rates), and before the first change the base pricing without <see cref="Changes"/>. Without changes, the same object.
    /// </summary>
    public ModelPricing At(DateTimeOffset moment)
    {
        if (Changes is not { Count: > 0 } changes)
        {
            return this;
        }

        var compiled = Volatile.Read(ref _compiledChanges);
        if (compiled is null || !ReferenceEquals(compiled.Source, changes) || compiled.Merged.Length != changes.Count)
        {
            compiled = new CompiledChanges(changes, Merge(this), [.. changes.Select(Merge)]);
            Volatile.Write(ref _compiledChanges, compiled);
        }

        // Before the first change: a copy without Changes, so that its Calculate does not select the price again for the current moment.
        ModelPricing result = compiled.BaseOnly;
        DateTimeOffset? best = null;
        foreach (var entry in compiled.Merged)
        {
            if (entry.EffectiveFrom is { } from && from <= moment && (best is null || from >= best))
            {
                best = from;
                result = entry;
            }
        }

        return result;
    }

    private ModelPricing Current => Changes is { Count: > 0 } ? At(DateTimeOffset.UtcNow) : this;

    internal bool HasZeroTextRates
    {
        get
        {
            var price = Current;
            return price.InputPerMillion == 0 && price.OutputPerMillion == 0 && price.UseProviderCost != true
                && price.CachedInputPerMillion.GetValueOrDefault() == 0 && price.CacheWriteInputPerMillion.GetValueOrDefault() == 0
                && price.CacheWrite1hInputPerMillion.GetValueOrDefault() == 0 && price.LongContextInputPerMillion.GetValueOrDefault() == 0
                && price.LongContextOutputPerMillion.GetValueOrDefault() == 0 && price.LongContextCachedInputPerMillion.GetValueOrDefault() == 0
                && price.LongContextCacheWriteInputPerMillion.GetValueOrDefault() == 0
                && price.LongContextCacheWrite1hInputPerMillion.GetValueOrDefault() == 0 && !price.HasModalityPrices;
        }
    }

    /// <summary>
    /// A voice conversation with this pricing costs nothing: only zeros, also in the audio and image rates. A price change within a day counts too,
    /// because it may come during the conversation.
    /// </summary>
    internal bool IsFreeVoice
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            return IsFree(At(now)) && (Changes ?? []).All(change => change.EffectiveFrom is not { } from || from <= now || from > now.AddDays(1) || IsFree(At(from)));

            static bool IsFree(ModelPricing price) => price.UseProviderCost != true && new[]
            {
                price.InputPerMillion, price.CachedInputPerMillion, price.OutputPerMillion, price.LongContextInputPerMillion,
                price.LongContextCachedInputPerMillion, price.LongContextOutputPerMillion, price.AudioInputPerMillion,
                price.CachedAudioInputPerMillion, price.AudioOutputPerMillion, price.ImageInputPerMillion, price.CachedImageInputPerMillion,
                price.AudioInputPerMinute,
            }.All(static rate => rate.GetValueOrDefault() == 0);
        }
    }

    private ModelPricing Merge(ModelPricing change) => new()
    {
        Currency = Currency,
        EffectiveFrom = change.EffectiveFrom,
        InputPerMillion = change.InputPerMillion,
        OutputPerMillion = change.OutputPerMillion,
        CachedInputPerMillion = change.CachedInputPerMillion ?? CachedInputPerMillion,
        CacheWriteInputPerMillion = change.CacheWriteInputPerMillion ?? CacheWriteInputPerMillion,
        CacheWrite1hInputPerMillion = change.CacheWrite1hInputPerMillion ?? CacheWrite1hInputPerMillion,
        LongContextThresholdTokens = change.LongContextThresholdTokens ?? LongContextThresholdTokens,
        LongContextInputPerMillion = change.LongContextInputPerMillion ?? LongContextInputPerMillion,
        LongContextCachedInputPerMillion = change.LongContextCachedInputPerMillion ?? LongContextCachedInputPerMillion,
        LongContextCacheWriteInputPerMillion = change.LongContextCacheWriteInputPerMillion ?? LongContextCacheWriteInputPerMillion,
        LongContextCacheWrite1hInputPerMillion = change.LongContextCacheWrite1hInputPerMillion ?? LongContextCacheWrite1hInputPerMillion,
        LongContextOutputPerMillion = change.LongContextOutputPerMillion ?? LongContextOutputPerMillion,
        BatchMultiplier = change.BatchMultiplier ?? BatchMultiplier,
        FastMultiplier = change.FastMultiplier ?? FastMultiplier,
        UseProviderCost = change.UseProviderCost ?? UseProviderCost,
        AudioInputPerMillion = change.AudioInputPerMillion ?? AudioInputPerMillion,
        CachedAudioInputPerMillion = change.CachedAudioInputPerMillion ?? CachedAudioInputPerMillion,
        AudioOutputPerMillion = change.AudioOutputPerMillion ?? AudioOutputPerMillion,
        ImageInputPerMillion = change.ImageInputPerMillion ?? ImageInputPerMillion,
        CachedImageInputPerMillion = change.CachedImageInputPerMillion ?? CachedImageInputPerMillion,
        ImageOutputPerMillion = change.ImageOutputPerMillion ?? ImageOutputPerMillion,
        PerImage = change.PerImage ?? PerImage,
        AudioInputPerMinute = change.AudioInputPerMinute ?? AudioInputPerMinute,
        CharactersPerMillion = change.CharactersPerMillion ?? CharactersPerMillion,
        VideoOutputPerMillion = change.VideoOutputPerMillion ?? VideoOutputPerMillion,
        VideoPerSecond = change.VideoPerSecond ?? VideoPerSecond,
        VideoWithAudioPerSecond = change.VideoWithAudioPerSecond ?? VideoWithAudioPerSecond,
        VideoPerSecondByResolution = change.VideoPerSecondByResolution ?? VideoPerSecondByResolution,
        VideoWithAudioPerSecondByResolution = change.VideoWithAudioPerSecondByResolution ?? VideoWithAudioPerSecondByResolution,
    };

    /// <summary>Whether a call with <paramref name="input"/> input tokens is charged at long context rates.</summary>
    public bool IsLongContext(long input) => Current is var p && !ReferenceEquals(p, this)
        ? p.IsLongContext(input)
        : LongContextThresholdTokens is { } threshold && input > threshold;

    /// <summary>Rates for a call with <paramref name="input"/> input tokens (cache included): short or long context.</summary>
    private (decimal Input, decimal Cached, decimal Write, decimal Write1h, decimal Output) Rates(long input)
    {
        var cached = CachedInputPerMillion ?? InputPerMillion;
        var write = CacheWriteInputPerMillion ?? InputPerMillion;
        var write1h = CacheWrite1hInputPerMillion ?? write;
        if (!IsLongContext(input))
        {
            return (InputPerMillion, cached, write, write1h, OutputPerMillion);
        }

        var longInput = LongContextInputPerMillion ?? InputPerMillion;

        // Rate × (long input / input): multiplication before division, without a rounded quotient (0.15 × 0.50 / 0.30 = 0.25).
        decimal Scaled(decimal rate) => InputPerMillion > 0 ? rate * longInput / InputPerMillion : rate;
        var longWrite = LongContextCacheWriteInputPerMillion ?? (CacheWriteInputPerMillion is { } w ? Scaled(w) : longInput);
        var longWrite1h = LongContextCacheWrite1hInputPerMillion ?? (CacheWrite1hInputPerMillion is { } w1h ? Scaled(w1h) : longWrite);
        return (
            longInput,
            LongContextCachedInputPerMillion ?? (CachedInputPerMillion is { } c ? Scaled(c) : longInput),
            longWrite,
            longWrite1h,
            LongContextOutputPerMillion ?? OutputPerMillion);
    }

    /// <summary>Pricing configuration errors (long context rates without a threshold, a non-positive threshold, negative rates).</summary>
    internal void Validate(string path, List<string> errors)
    {
        var hasLongRates = LongContextInputPerMillion is not null || LongContextCachedInputPerMillion is not null
            || LongContextCacheWriteInputPerMillion is not null || LongContextCacheWrite1hInputPerMillion is not null
            || LongContextOutputPerMillion is not null;
        if (LongContextThresholdTokens is <= 0)
        {
            errors.Add($"{path}:LongContextThresholdTokens must be positive (not set: no long context).");
        }
        else if (hasLongRates && LongContextThresholdTokens is null)
        {
            errors.Add($"{path}: LongContext… rates without LongContextThresholdTokens; set the threshold (for example 272000 for GPT-6.x, 200000 for Gemini Pro).");
        }
        else if (LongContextThresholdTokens is not null && LongContextInputPerMillion is null && LongContextOutputPerMillion is null)
        {
            // A threshold without rates changes nothing: usually a typo in the rate key name, and the cost of long calls would be understated.
            errors.Add($"{path}: LongContextThresholdTokens without LongContextInputPerMillion or LongContextOutputPerMillion.");
        }

        decimal?[] rates = [InputPerMillion, CachedInputPerMillion, OutputPerMillion, CacheWriteInputPerMillion, CacheWrite1hInputPerMillion,
            LongContextInputPerMillion, LongContextCachedInputPerMillion, LongContextCacheWriteInputPerMillion,
            LongContextCacheWrite1hInputPerMillion, LongContextOutputPerMillion, AudioInputPerMillion,
            CachedAudioInputPerMillion, AudioOutputPerMillion, ImageInputPerMillion, AudioInputPerMinute, CharactersPerMillion,
            CachedImageInputPerMillion, ImageOutputPerMillion, PerImage, VideoOutputPerMillion, VideoPerSecond, VideoWithAudioPerSecond];
        if (rates.Any(r => r < 0)
            || (VideoPerSecondByResolution?.Values.Any(static v => v < 0) == true)
            || (VideoWithAudioPerSecondByResolution?.Values.Any(static v => v < 0) == true))
        {
            errors.Add($"{path}: pricing rates must not be negative.");
        }

        if (BatchMultiplier is <= 0 or > 1)
        {
            errors.Add($"{path}:BatchMultiplier must be in the range (0, 1] (not set: 0.5, the OpenAI and Anthropic discount).");
        }

        if (FastMultiplier is < 1)
        {
            errors.Add($"{path}:FastMultiplier must be ≥ 1 (not set: 2.0, the Anthropic fast mode multiplier; the batch discount is BatchMultiplier).");
        }

        if (Changes is { Count: > 0 } changes)
        {
            DateTimeOffset? previous = null;
            for (var i = 0; i < changes.Count; i++)
            {
                var changePath = $"{path}:Changes:{i}";
                var change = changes[i];
                if (change is null)
                {
                    errors.Add($"{changePath}: empty pricing change entry.");
                    continue;
                }

                if (change.EffectiveFrom is not { } from)
                {
                    errors.Add($"{changePath}: missing EffectiveFrom, the moment from which the new price applies (for example 2026-12-01T00:00:00Z).");
                }
                else if (previous is { } before && from <= before)
                {
                    errors.Add($"{changePath}:EffectiveFrom must be later than in the previous entry (changes in date order).");
                }
                else
                {
                    previous = from;
                }

                if (change.Changes is { Count: > 0 })
                {
                    errors.Add($"{changePath}: a pricing change cannot have its own Changes.");
                }

                if (!string.Equals(change.Currency, Currency, StringComparison.OrdinalIgnoreCase) && !string.Equals(change.Currency, "USD", StringComparison.Ordinal))
                {
                    errors.Add($"{changePath}:Currency must be the same as in the base pricing ({Currency}).");
                }

                Merge(change).Validate(changePath, errors);
            }
        }
    }

    /// <summary>Cost of a call. <paramref name="input"/> includes the tokens from the cache (the OpenAI and Microsoft.Extensions.AI convention).</summary>
    public decimal Calculate(long input, long cachedInput, long output) => Calculate(input, cachedInput, output, 0);

    /// <summary>
    /// Cost of a call with a cache write: <paramref name="input"/> includes the tokens read from the cache and written to it (Anthropic
    /// reports them separately, Ziarno sums them as MEAI does), each part at its own price. With input above
    /// <see cref="LongContextThresholdTokens"/>, the whole call is charged at long context rates.
    /// </summary>
    public decimal Calculate(long input, long cachedInput, long output, long cacheWriteInput) =>
        Calculate(input, cachedInput, output, cacheWriteInput, cacheWrite1hInput: 0);

    /// <summary>
    /// Cost of a call with writes to the 5-minute and the 1-hour cache: <paramref name="cacheWrite1hInput"/> is the subset of
    /// <paramref name="cacheWriteInput"/> billed at <see cref="CacheWrite1hInputPerMillion"/>, and the remaining writes are billed at
    /// <see cref="CacheWriteInputPerMillion"/>.
    /// </summary>
    public decimal Calculate(long input, long cachedInput, long output, long cacheWriteInput, long cacheWrite1hInput)
    {
        if (Current is var p && !ReferenceEquals(p, this))
        {
            return p.Calculate(input, cachedInput, output, cacheWriteInput, cacheWrite1hInput);
        }

        var total = Math.Max(input, 0);
        var cached = Math.Clamp(cachedInput, 0, total);
        var written = Math.Clamp(cacheWriteInput, 0, total - cached);
        var written1h = Math.Clamp(cacheWrite1hInput, 0, written);
        var written5m = written - written1h;
        var fresh = total - cached - written;
        var rates = Rates(total);
        return ((fresh * rates.Input)
            + (cached * rates.Cached)
            + (written5m * rates.Write)
            + (written1h * rates.Write1h)
            + (Math.Max(output, 0) * rates.Output)) / 1_000_000m;
    }

    /// <summary>Audio input tokens (realtime, transcription). Not set means the same as text (<see cref="InputPerMillion"/>).</summary>
    public decimal? AudioInputPerMillion { get; set; }

    /// <summary>
    /// Audio input tokens from the cache. Not set means the audio price (conservative: the cost is overstated, not understated; for example
    /// a mini model has audio cache at 0.30 and text cache at 0.06).
    /// </summary>
    public decimal? CachedAudioInputPerMillion { get; set; }

    /// <summary>Audio output tokens (the model's voice). Not set means the same as text (<see cref="OutputPerMillion"/>).</summary>
    public decimal? AudioOutputPerMillion { get; set; }

    /// <summary>Image input tokens (realtime with a camera, the source image of an edit). Not set means the same as text.</summary>
    public decimal? ImageInputPerMillion { get; set; }

    /// <summary>
    /// Image input tokens from the cache (gpt-image-*: USD 2.00 versus 8.00 for regular ones). Not set means the text cache price
    /// (<see cref="CachedInputPerMillion"/>).
    /// </summary>
    public decimal? CachedImageInputPerMillion { get; set; }

    /// <summary>
    /// Image output tokens, for image generation billed by tokens: OpenAI gpt-image-2 / 2.5 / 2.6 USD 30,
    /// gpt-image-1.5 USD 32 (Azure Data Zone 35.20), gpt-image-1-mini USD 8; Gemini 3.1 Flash Image USD 60, Lite USD 30,
    /// 3 Pro Image USD 120 per million. The number comes from <see cref="ZiarnoKeys.ImageOutputTokens"/> (a part of <c>OutputTokenCount</c>);
    /// the rest of the output (text, reasoning) is billed at <see cref="OutputPerMillion"/>. Not set means the same as text.
    /// </summary>
    public decimal? ImageOutputPerMillion { get; set; }

    /// <summary>
    /// Fixed price per image (models billed per piece, for example the former Imagen), × <see cref="ZiarnoKeys.Images"/>. It is added
    /// to the token cost; gpt-image-* and Gemini Image models are billed by tokens, so this usually stays empty.
    /// </summary>
    public decimal? PerImage { get; set; }

    /// <summary>
    /// Transcription billed by audio duration (for example <c>gpt-live-transcribe</c>, <c>gpt-transcribe</c>, <c>whisper-1</c>, where the
    /// provider reports seconds instead of tokens), per minute.
    /// </summary>
    public decimal? AudioInputPerMinute { get; set; }

    /// <summary>
    /// Speech synthesis billed by text characters (Azure Speech: HD voices USD 22, regular neural voices USD 15 per million characters; OpenAI
    /// tts-1 USD 15 / tts-1-hd USD 30), per million characters from <see cref="ZiarnoKeys.Characters"/>.
    /// </summary>
    public decimal? CharactersPerMillion { get; set; }

    /// <summary>
    /// Video output tokens, for clip generation billed by tokens (Gemini Omni 1.2 Flash in the Interactions API):
    /// the number from <see cref="ZiarnoKeys.VideoOutputTokens"/> (a part of <c>OutputTokenCount</c>). Not set means <see cref="OutputPerMillion"/>.
    /// </summary>
    public decimal? VideoOutputPerMillion { get; set; }

    /// <summary>Price per second of generated video without audio (Veo 3.1: lite about USD 0.05/s, fast 0.10, standard 0.20).</summary>
    public decimal? VideoPerSecond { get; set; }

    /// <summary>Price per second of generated video with audio (Veo 3.1: fast about USD 0.15/s, standard 0.40; not set means <see cref="VideoPerSecond"/>).</summary>
    public decimal? VideoWithAudioPerSecond { get; set; }

    /// <summary>Per-second rates of video without audio by resolution (for example <c>720p</c>, <c>1080p</c>, <c>4K</c>; they override <see cref="VideoPerSecond"/>).</summary>
    public Dictionary<string, decimal>? VideoPerSecondByResolution { get; set; }

    /// <summary>Per-second rates of video with audio by resolution (they override <see cref="VideoWithAudioPerSecond"/>).</summary>
    public Dictionary<string, decimal>? VideoWithAudioPerSecondByResolution { get; set; }

    /// <summary>Per-second video rate for the given resolution and audio flag; null for a model billed by tokens or without pricing.</summary>
    public decimal? VideoRatePerSecond(string? resolution, bool withAudio)
    {
        if (Current is var p && !ReferenceEquals(p, this))
        {
            return p.VideoRatePerSecond(resolution, withAudio);
        }

        // Any rate with audio comes before the rates without it.
        return (withAudio ? ByResolution(VideoWithAudioPerSecondByResolution) ?? VideoWithAudioPerSecond : null)
            ?? ByResolution(VideoPerSecondByResolution) ?? VideoPerSecond;

        decimal? ByResolution(Dictionary<string, decimal>? rates) =>
            rates is not null && !string.IsNullOrWhiteSpace(resolution) && TryLookup(rates, resolution.Trim(), out var rate) ? rate : null;

        static bool TryLookup(Dictionary<string, decimal> map, string key, out decimal value)
        {
            if (map.TryGetValue(key, out value))
            {
                return true;
            }

            foreach (var (k, v) in map)
            {
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = v;
                    return true;
                }
            }

            value = 0m;
            return false;
        }
    }

    /// <summary>Whether the pricing has audio, image or video rates; usage broken down by modality is then charged at its own prices.</summary>
    public bool HasModalityPrices => Current is var p && !ReferenceEquals(p, this) ? p.HasModalityPrices :
        AudioInputPerMillion is not null || AudioOutputPerMillion is not null || CachedAudioInputPerMillion is not null
        || ImageInputPerMillion is not null || AudioInputPerMinute is not null || CharactersPerMillion is not null
        || CachedImageInputPerMillion is not null || ImageOutputPerMillion is not null || PerImage is not null
        || VideoOutputPerMillion is not null || VideoPerSecond is not null || VideoWithAudioPerSecond is not null
        || VideoPerSecondByResolution is { Count: > 0 } || VideoWithAudioPerSecondByResolution is { Count: > 0 };

    /// <summary>
    /// Cost from MEAI usage: cache reads from <c>CachedInputTokenCount</c>, writes from <see cref="ZiarnoKeys.CacheWriteTokens"/>.
    /// When the pricing has audio/image rates and the usage has a breakdown by modality (realtime, transcription), each part is charged at its
    /// own price (<see cref="CalculateByModality"/>); without them the chat formula applies.
    /// </summary>
    public decimal Calculate(Microsoft.Extensions.AI.UsageDetails? usage)
    {
        if (usage is null)
        {
            return 0;
        }

        if (Current is var p && !ReferenceEquals(p, this))
        {
            return p.Calculate(usage);
        }

        // The cost reported by the provider already covers cache, reasoning and provider modes, so no rates are added.
        if (UseProviderCost == true && usage.AdditionalCounts?.TryGetValue(ZiarnoKeys.ProviderCostNanos, out var nanos) == true && nanos >= 0)
        {
            return nanos / 1_000_000_000m;
        }

        var baseCost = HasModalityPrices && HasModalityBreakdown(usage)
            ? CalculateByModality(usage)
            : Calculate(usage.InputTokenCount ?? 0, usage.CachedInputTokenCount ?? 0, usage.OutputTokenCount ?? 0, CacheWriteTokens(usage), CacheWrite1hTokens(usage));

        if (Count(usage, "ziarno.internal.fast_mixed") > 0)
        {
            var fastCost = Calculate(
                Count(usage, "ziarno.internal.fast_input_tokens"),
                Count(usage, "ziarno.internal.fast_cached_tokens"),
                Count(usage, "ziarno.internal.fast_output_tokens"),
                Count(usage, "ziarno.internal.fast_write_tokens"),
                Count(usage, "ziarno.internal.fast_write_1h_tokens"));
            return baseCost + ((FastRate - 1m) * fastCost);
        }

        return baseCost * (Count(usage, ZiarnoKeys.FastSpeed) > 0 ? FastRate : Count(usage, ZiarnoKeys.FlexTier) > 0 ? BatchRate : 1m);
    }

    /// <summary>
    /// Cost broken down into text, audio and images: text input = <c>InputTextTokenCount</c> (without it, the rest of the
    /// input after subtracting audio and images), the cached part according to <see cref="ZiarnoKeys.CachedAudioInputTokens"/> /
    /// <see cref="ZiarnoKeys.CachedImageInputTokens"/> (the rest of the cache is text); text output = the whole output without audio
    /// (with reasoning, as the provider counts it); audio duration from <see cref="ZiarnoKeys.AudioDurationMs"/> at
    /// <see cref="AudioInputPerMinute"/>.
    /// </summary>
    public decimal CalculateByModality(Microsoft.Extensions.AI.UsageDetails usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        if (Current is var p && !ReferenceEquals(p, this))
        {
            return p.CalculateByModality(usage);
        }

        var input = Math.Max(usage.InputTokenCount ?? 0, 0);
        var audioIn = Math.Clamp(usage.InputAudioTokenCount ?? 0, 0, input);
        var imageIn = Math.Clamp(Count(usage, ZiarnoKeys.ImageInputTokens), 0, input - audioIn);
        var textIn = Math.Clamp(usage.InputTextTokenCount ?? (input - audioIn - imageIn), 0, input - audioIn - imageIn);
        var cached = Math.Max(usage.CachedInputTokenCount ?? 0, 0);
        var cachedAudio = Math.Clamp(Count(usage, ZiarnoKeys.CachedAudioInputTokens), 0, audioIn);
        var cachedImage = Math.Clamp(Count(usage, ZiarnoKeys.CachedImageInputTokens), 0, imageIn);
        var cachedText = Math.Clamp(cached - cachedAudio - cachedImage, 0, textIn);
        var writtenText = Math.Clamp(CacheWriteTokens(usage), 0, textIn - cachedText);
        var writtenText1h = Math.Clamp(CacheWrite1hTokens(usage), 0, writtenText);
        var writtenText5m = writtenText - writtenText1h;
        var output = Math.Max(usage.OutputTokenCount ?? 0, 0);
        var audioOut = Math.Clamp(usage.OutputAudioTokenCount ?? 0, 0, output);
        var imageOut = Math.Clamp(Count(usage, ZiarnoKeys.ImageOutputTokens), 0, output - audioOut);
        var videoOut = Math.Clamp(Count(usage, ZiarnoKeys.VideoOutputTokens), 0, output - audioOut - imageOut);
        var textOut = output - audioOut - imageOut - videoOut;

        // Long context changes the rates of text, cache and text output; audio and image rates given in the pricing stay
        // (no voice model price list has a threshold), and without them audio and images are charged like text, in long context too.
        var rates = Rates(input);
        var tokens = ((textIn - cachedText - writtenText) * rates.Input)
            + (cachedText * rates.Cached)
            + (writtenText5m * rates.Write)
            + (writtenText1h * rates.Write1h)
            + ((audioIn - cachedAudio) * (AudioInputPerMillion ?? rates.Input))
            + (cachedAudio * (CachedAudioInputPerMillion ?? AudioInputPerMillion ?? rates.Cached))
            + ((imageIn - cachedImage) * (ImageInputPerMillion ?? rates.Input))
            + (cachedImage * (CachedImageInputPerMillion ?? rates.Cached))
            + (textOut * rates.Output)
            + (audioOut * (AudioOutputPerMillion ?? rates.Output))
            + (imageOut * (ImageOutputPerMillion ?? rates.Output))
            + (videoOut * (VideoOutputPerMillion ?? rates.Output));
        var minutes = Math.Max(Count(usage, ZiarnoKeys.AudioDurationMs), 0) / 60_000m;
        var characters = Math.Max(Count(usage, ZiarnoKeys.Characters), 0);
        var images = Math.Max(Count(usage, ZiarnoKeys.Images), 0);
        var videoSeconds = Math.Max(Count(usage, ZiarnoKeys.VideoDurationMs), 0) / 1_000m;
        var videoWithAudio = Count(usage, ZiarnoKeys.VideoWithAudio) > 0;
        var videoRate = videoOut > 0 ? 0m : (VideoRatePerSecond(null, videoWithAudio) ?? 0m);
        return (tokens / 1_000_000m) + (minutes * (AudioInputPerMinute ?? 0)) + (characters * (CharactersPerMillion ?? 0) / 1_000_000m)
            + (images * (PerImage ?? 0)) + (videoSeconds * videoRate);
    }

    /// <summary>
    /// Cost of video generation: from tokens (when the provider reports <see cref="ZiarnoKeys.VideoOutputTokens"/>, as Gemini Omni does)
    /// or from the per-second rate for the requested resolution and audio (Veo 3.1).
    /// </summary>
    public decimal CalculateVideo(Microsoft.Extensions.AI.UsageDetails? usage, string? resolution, bool withAudio)
    {
        if (usage is null)
        {
            return 0m;
        }

        if (Current is var p && !ReferenceEquals(p, this))
        {
            return p.CalculateVideo(usage, resolution, withAudio);
        }

        if (Count(usage, ZiarnoKeys.VideoOutputTokens) > 0 && (VideoOutputPerMillion is > 0 || OutputPerMillion > 0))
        {
            return Calculate(usage);
        }

        var videoSeconds = Math.Max(Count(usage, ZiarnoKeys.VideoDurationMs), 0) / 1_000m;
        var rate = VideoRatePerSecond(resolution, withAudio) ?? 0m;
        var withoutDuration = new Microsoft.Extensions.AI.UsageDetails
        {
            InputTokenCount = usage.InputTokenCount,
            CachedInputTokenCount = usage.CachedInputTokenCount,
            OutputTokenCount = usage.OutputTokenCount,
            ReasoningTokenCount = usage.ReasoningTokenCount,
            InputTextTokenCount = usage.InputTextTokenCount,
            InputAudioTokenCount = usage.InputAudioTokenCount,
            OutputAudioTokenCount = usage.OutputAudioTokenCount,
        };
        if (usage.AdditionalCounts is { } counts)
        {
            withoutDuration.AdditionalCounts = [];
            foreach (var (k, v) in counts)
            {
                if (k is not ZiarnoKeys.VideoDurationMs and not ZiarnoKeys.VideoWithAudio)
                {
                    withoutDuration.AdditionalCounts[k] = v;
                }
            }
        }

        return Calculate(withoutDuration) + (videoSeconds * rate);
    }

    private static bool HasModalityBreakdown(Microsoft.Extensions.AI.UsageDetails usage) =>
        usage.InputAudioTokenCount is not null || usage.OutputAudioTokenCount is not null || usage.InputTextTokenCount is not null
        || Count(usage, ZiarnoKeys.AudioDurationMs) > 0 || Count(usage, ZiarnoKeys.ImageInputTokens) > 0
        || Count(usage, ZiarnoKeys.Characters) > 0 || Count(usage, ZiarnoKeys.ImageOutputTokens) > 0 || Count(usage, ZiarnoKeys.Images) > 0
        || Count(usage, ZiarnoKeys.VideoOutputTokens) > 0 || Count(usage, ZiarnoKeys.VideoDurationMs) > 0;

    private static long Count(Microsoft.Extensions.AI.UsageDetails usage, string key) =>
        usage.AdditionalCounts?.TryGetValue(key, out var value) == true ? value : 0;

    /// <summary>Tokens written to the prompt cache (<see cref="ZiarnoKeys.CacheWriteTokens"/> in <c>AdditionalCounts</c>).</summary>
    public static long CacheWriteTokens(Microsoft.Extensions.AI.UsageDetails? usage) =>
        usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.CacheWriteTokens, out var written) == true ? written : 0;

    /// <summary>The part of <see cref="CacheWriteTokens"/> written to the 1-hour cache (<see cref="ZiarnoKeys.CacheWrite1hTokens"/>).</summary>
    public static long CacheWrite1hTokens(Microsoft.Extensions.AI.UsageDetails? usage) =>
        usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.CacheWrite1hTokens, out var written1h) == true ? written1h : 0;
}

/// <summary>Retries on transient errors (429, 5xx, broken connection, timeout).</summary>
public sealed class RetryOptions
{
    public int MaxRetries { get; set; } = 3;

    public int BaseDelayMs { get; set; } = 1000;

    public int MaxDelayMs { get; set; } = 30_000;

    /// <summary>A Retry-After longer than this limit ends the retries (the fallback model then takes over).</summary>
    public int MaxRetryAfterSeconds { get; set; } = 60;

    /// <summary>
    /// How many times to retry on the same model a call that timed out (<see cref="LlmErrorKind.Timeout"/>:
    /// <c>TimeoutSeconds</c> without streaming, <c>HeadersTimeoutSeconds</c>, or silence before the first stream chunk)
    /// when the task still has a model that failover can try. 0 by default, so the next model is used immediately: a silent
    /// provider would otherwise cost (1 + <see cref="MaxRetries"/>) × the timeout before the fallback. Without a fallback (a single model, the
    /// last one in order, the others without credentials) retries go up to <see cref="MaxRetries"/>. Other errors (429, 5xx, broken
    /// connection) follow <see cref="RetriesWithFallback"/>. To retry timeouts like other errors, set it equal to <see cref="MaxRetries"/>.
    /// </summary>
    public int TimeoutRetriesWithFallback { get; set; }

    /// <summary>
    /// How many times chat retries 429, 5xx or a broken connection on the same model while a healthy fallback model is waiting.
    /// 1 by default: a short disturbance passes at the first retry, and a longer outage does not hold the user for 1 + 2 + 4 s.
    /// A fallback that is itself skipped after errors does not count. <see cref="TaskOptions.MaxRetries"/> of the task takes precedence.
    /// For the behavior before 0.3.1 set it equal to <see cref="MaxRetries"/> and raise <see cref="MaxRetryAfterSecondsWithFallback"/>.
    /// </summary>
    public int RetriesWithFallback { get; set; } = 1;

    /// <summary>
    /// Longest Retry-After that chat waits for while a healthy fallback model is waiting. A longer one switches at once.
    /// It does not raise <see cref="MaxRetryAfterSeconds"/> and does not apply to tasks with their own <see cref="TaskOptions.MaxRetries"/>.
    /// </summary>
    public int MaxRetryAfterSecondsWithFallback { get; set; } = 5;
}

/// <summary>Network connections to providers.</summary>
public sealed class TransportOptions
{
    /// <summary>
    /// LiteLLM address in the profile where models are accessed exclusively through the gateway. The setting is fixed until the host restarts.
    /// With the profile enabled, the catalog may still contain tasks of unavailable modalities, for example speech and video.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public string? LiteLlmOnlyEndpoint { get; set; }

    /// <summary>Path to the atomically replaced virtual application key in the LiteLLM-only profile.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public string? LiteLlmApplicationKeyFile { get; set; }

    /// <summary>Content classes, allowed deployments and a separate local key for the LiteLLM-only profile.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public LiteLlmDataClassOptions? LiteLlmDataClasses { get; set; }

    /// <summary>Durable runs require the application rule to currently approve the identity and the right to execute the step.</summary>
    [Experimental(ZiarnoDiagnostics.DurableRuns)]
    public bool RequireVerifiedAgentIdentity { get; set; }

    /// <summary>
    /// The agent reads the history of its own run, assigned to a verified person and case.
    /// The profile requires the LiteLLM-only route and identity support. Registering a PostgreSQL memory store is not allowed.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.DurableRuns)]
    public bool IsolateAgentHistory { get; set; }

    /// <summary>Connection to LiteLLM with control of TLS and retries for the listed providers.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public LiteLlmReliabilityOptions? LiteLlmReliability { get; set; }

    /// <summary>Attribution of user and operation to calls through explicitly listed LiteLLM gateways.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public LiteLlmAttributionOptions? LiteLlmAttribution { get; set; }

    /// <summary>
    /// TCP keep-alive on the providers' HTTP connections: after this many seconds of silence the system sends probes (3 probes, every 5 s).
    /// When the network path is gone (a link change, a mobile signal loss), the connection is dropped after about <c>KeepAliveSeconds</c> + 15 s
    /// and the call ends with a connection error (<see cref="LlmErrorKind.Unavailable"/>, retried like every broken connection)
    /// instead of waiting for the timeout. It does not shorten long generations: probes are acknowledged by the server's operating system, not
    /// by the model. 15 by default; 0 turns it off. It does not apply to a client for which the application set its own
    /// <c>ConnectCallback</c> or HTTP handling, nor to realtime voice sockets (there, the probes are always on,
    /// after 15 s of silence).
    /// </summary>
    public int KeepAliveSeconds { get; set; } = 15;
}

/// <summary>Identification of a call based on the trusted application context.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class LiteLlmAttributionOptions
{
    /// <summary>Base addresses of the gateways. The server and the path restrict where the metadata is sent.</summary>
    public string[] Endpoints { get; set; } = [];

    /// <summary>Key of 32–128 bytes for stable pseudonyms, Base64-encoded and stored as an application secret.</summary>
    public string? HmacKey { get; set; }

    /// <summary>Send the full user identifier with a tenant pseudonym. The default value sends a user pseudonym.</summary>
    public bool SendUserId { get; set; }

    /// <summary>Names of HTTP clients outside the provider catalog that send to LiteLLM, for example ziarno-rerank.</summary>
    public string[] AdditionalClientNames { get; set; } = [];
}

/// <summary>Failover to fallback models and the circuit breaker for models that fail.</summary>
public sealed class FailoverOptions
{
    /// <summary>After this many consecutive transient errors the model is skipped for <see cref="BreakSeconds"/>.</summary>
    public int BreakAfterFailures { get; set; } = 3;

    /// <summary>The first break; each further failed attempt after a break doubles it, up to <see cref="MaxBreakSeconds"/>.</summary>
    public int BreakSeconds { get; set; } = 60;

    /// <summary>
    /// The longest break, also applied immediately after a hard error (no funds, disabled billing, wrong key) that does not go away on its own
    /// after a minute. After the break the first call checks whether the model works again.
    /// </summary>
    public int MaxBreakSeconds { get; set; } = 900;

    /// <summary>
    /// Whether a rejection by the content filter switches to the fallback model (no by default). It covers an error and an answer that the provider
    /// ended for this reason without any content. With <see cref="TaskOptions.HedgeAfterSeconds"/> only an error switches.
    /// </summary>
    public bool OnContentFilter { get; set; }

    /// <summary>
    /// Hedging: when the model is silent for longer than this (no response, or in streaming no first chunk), the next one starts in parallel
    /// and the faster one wins; the loser is cancelled. Null = off. It costs a second call on slow responses, because the
    /// provider charges the input of a cancelled call too, so prefer enabling it per task (<see cref="TaskOptions.HedgeAfterSeconds"/>)
    /// in live chat rather than here for all tasks.
    /// </summary>
    public double? HedgeAfterSeconds { get; set; }

    /// <summary>
    /// Hedging only for requests of up to this many estimated input tokens (16,000 by default; 0 means no limit) and without files passed by
    /// address: large input (a document, a long history) is slow by nature, and a second call would double its cost.
    /// </summary>
    public int HedgeMaxInputTokens { get; set; } = 16_000;
}

/// <summary>What a tool call error does in a turn (<see cref="TaskOptions.ToolErrors"/>).</summary>
public enum ToolErrorMode
{
    /// <summary>The model gets the result "Error: …" and can correct itself in the next round (the Microsoft.Extensions.AI behavior).</summary>
    Model,

    /// <summary>No second chance: the turn ends with a <see cref="Tools.ToolCallException"/> before the model sees the error.</summary>
    Fail,
}

/// <summary>Tool loop (function calling).</summary>
public sealed class ToolOptions
{
    public int MaxRounds { get; set; } = 10;

    /// <summary>Concurrent execution of multiple calls from one turn (sequential by default, which is safer for writes).</summary>
    public bool Concurrent { get; set; }

    /// <summary>Whether the text of a tool exception reaches the model (it helps the model correct itself, but may reveal details).</summary>
    public bool DetailedErrors { get; set; }

    /// <summary>
    /// Request sent when, after tool results, the model ends the turn without text and without another call (the round is retried
    /// once; Gemini Flash sometimes behaves this way). Default: a built-in text in <see cref="ZiarnoOptions.Language"/>. Null or empty = off.
    /// </summary>
    public string? EmptyTurnNudge
    {
        get => _emptyTurnNudgeSet
            ? _emptyTurnNudge
            : ZiarnoTexts.Polish
                ? "Na podstawie wyników narzędzi powyżej napisz teraz odpowiedź dla użytkownika (zwykły tekst)."
                : "Based on the tool results above, now write the answer for the user (plain text).";
        set
        {
            _emptyTurnNudge = value;
            _emptyTurnNudgeSet = true;
        }
    }

    private string? _emptyTurnNudge;
    private bool _emptyTurnNudgeSet;

    /// <summary>
    /// Tool preselection (when <see cref="Tools.IToolSelector"/> is in DI) starts only above this many functions in a call;
    /// the model gets a smaller set in full.
    /// </summary>
    public int PreselectAbove { get; set; } = 20;

    /// <summary>
    /// With preselection, the tool set of a conversation only grows (off by default: every turn gets its own selection). The next turn
    /// keeps the tools selected earlier, in the same order, and appends new ones at the end. A changed set invalidates the prompt cache at the
    /// providers, and for Claude also the reasoning from earlier turns. Newer Claude models get the new tools at the point of the conversation
    /// where they were added, so nothing is lost. The selection is saved on the user's question (<see cref="ZiarnoKeys.ToolSet"/>); an
    /// application that rebuilds the history from plain texts loses this record and works as without the option.
    /// </summary>
    public bool StablePreselection { get; set; }
}

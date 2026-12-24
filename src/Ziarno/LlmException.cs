using System.Diagnostics.CodeAnalysis;

namespace Ziarno;

/// <summary>Kind of provider error, common to all providers so that retries and failover work the same way.</summary>
public enum LlmErrorKind
{
    Unknown,

    /// <summary>429: a temporary request/token limit. Transient.</summary>
    RateLimited,

    /// <summary>Exhausted daily limit, budget or no funds. Not retried; the call fails over to the fallback model.</summary>
    QuotaExhausted,

    /// <summary>
    /// The application budget (of the tenant/user) does not allow this call. Not retried; a (cheaper) fallback model may still fit. It is
    /// not a model failure, so the model's circuit breaker does not count it.
    /// </summary>
    BudgetExceeded,

    /// <summary>401/403: wrong key or no access to the model.</summary>
    Unauthorized,

    /// <summary>400/404/422: a request the provider will not accept (wrong parameter, unknown model).</summary>
    InvalidRequest,

    /// <summary>The provider's content filter blocked the request or the response.</summary>
    ContentFiltered,

    /// <summary>The input context is too long.</summary>
    ContextTooLong,

    /// <summary>The response was truncated inside a tool call: the arguments are incomplete and the tool cannot run.</summary>
    OutputTruncated,

    /// <summary>5xx on the provider side. Transient.</summary>
    ServerError,

    /// <summary>No connection, provider down, or an interrupted stream. Transient.</summary>
    Unavailable,

    /// <summary>Timeout exceeded. Transient.</summary>
    Timeout,
}

/// <summary>Restricts recovery after an error the chat pipeline has already received.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public enum ChatRecoveryMode
{
    /// <summary>The rules of the error kind and the task configuration apply.</summary>
    Default,
    /// <summary>If the error is transient, a retry may use only the same route.</summary>
    SameRouteOnly,
    /// <summary>The call ends with the error, without a retry and without choosing a fallback model.</summary>
    Stop,
}

/// <summary>A model call error, normalized across providers.</summary>
public sealed class LlmException : Exception
{
    public LlmException(
        LlmErrorKind kind,
        string message,
        string? provider = null,
        string? model = null,
        int? statusCode = null,
        string? providerCode = null,
        TimeSpan? retryAfter = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        _provider = provider;
        _providerModel = model;
        StatusCode = statusCode;
        ProviderCode = providerCode;
        RetryAfter = retryAfter;
    }

    /// <summary>
    /// <see cref="ProviderCode"/> of the Anthropic 400 error "The block is bound to a different conversation": a thinking block from an earlier
    /// turn does not match the beginning of the request, because the system prompt, the set of tools or an earlier message has changed since
    /// that turn. <see cref="Kind"/> stays <see cref="LlmErrorKind.InvalidRequest"/> (no retry and no failover: the same request always gets
    /// the same error); <see cref="ProviderStatus"/> is the provider's <c>invalid_request_error</c>.
    /// </summary>
    public const string ThinkingPrefixMismatchCode = "thinking_prefix_mismatch";

    /// <summary>
    /// <see cref="ProviderCode"/> of the Anthropic 400 errors about the grammar of strict schemas: "The compiled grammar is too large", "Schema
    /// is too complex" and the explicit strict limits (union fields, optional fields, number of strict tools). The set of tools with
    /// <c>strict: true</c> (and the response schema) is too large for the API. In the <c>Settings:StrictGrammarTooLarge = Recover</c> mode
    /// (the default) the client retries with a smaller strict set, and this exception surfaces only after the retries are exhausted; in the
    /// <c>Fail</c> mode it surfaces immediately, with the names of the strict tools in <see cref="Exception.Message"/>. <see cref="Kind"/>
    /// stays <see cref="LlmErrorKind.InvalidRequest"/> (no retry and no failover); <see cref="ProviderMessage"/> is the API text.
    /// </summary>
    public const string StrictGrammarTooLargeCode = "strict_grammar_too_large";

    /// <summary>
    /// <see cref="ProviderCode"/> of a response from Claude models newer than 5.5 in which the output does not match the schema
    /// (<c>stop_reason: schema_enforcement_failed</c>). The same request may succeed, so <see cref="Kind"/> is
    /// <see cref="LlmErrorKind.ServerError"/>, but the pipeline retries it at most once (every attempt is charged) and then goes to the
    /// fallback model. It does not open the model's circuit breaker.
    /// </summary>
    public const string SchemaEnforcementFailedCode = "schema_enforcement_failed";

    /// <summary>
    /// <see cref="ProviderCode"/> of a <see cref="LlmErrorKind.BudgetExceeded"/> error from <see cref="ModelTransportGuard"/>:
    /// an HTTP transport attempt was blocked before <c>HttpClient.SendAsync</c>. The pipeline does not retry the call, does not fail over
    /// to a fallback model and does not open the model's circuit breaker.
    /// </summary>
    public const string TransportAttemptLimitCode = "transport_attempt_limit";

    /// <summary>
    /// <see cref="ProviderCode"/> of an <see cref="LlmErrorKind.InvalidRequest"/> error when <see cref="Providers.PrivateNetworkPolicy"/>
    /// rejects a connection: a disallowed IP address, an empty or mixed DNS result, or a blocked URI. The pipeline does not retry the call
    /// and does not fail over to a fallback model.
    /// </summary>
    public const string PrivateNetworkBlockedCode = "private_network_blocked";

    internal const string LiteLlmDataClassRejectedCode = "litellm_data_class_rejected";

    private string? _provider;
    private string? _providerModel;
    private string? _modelAlias;

    public LlmErrorKind Kind { get; }

    /// <summary>
    /// Provider name from configuration (<c>Ziarno:Providers:{name}</c>, e.g. <c>azure</c>, <c>openai</c>; for decision models it is
    /// <c>Decisions:Models:{m}:Provider</c>, <c>typesafe</c> by default). Filled in by the pipeline when the provider did not set it.
    /// </summary>
    public string? Provider { get => _provider; init => _provider = value; }

    /// <summary>
    /// Model alias in Ziarno: a key from <c>Ziarno:Models</c> (chat, voice, speech, images, moderation, batches), a name from
    /// <c>Ziarno:Embeddings</c> or a name given by another library that uses Ziarno. It is the model the error concerns (with failover and hedging, the
    /// last one that failed). Filled in by the model layer of the pipeline; null means the error arose outside a model (e.g. configuration).
    /// </summary>
    public string? ModelAlias { get => _modelAlias; init => _modelAlias = value; }

    /// <summary>
    /// Model at the provider: the model name (OpenAI, Vertex, Gemini API, Anthropic, Ollama, TypeSafe) or the deployment name (Azure,
    /// e.g. <c>gpt-6.1-sol-eu</c>), exactly as sent in the request.
    /// </summary>
    public string? ProviderModel { get => _providerModel; init => _providerModel = value; }

    /// <summary>
    /// Legacy model field, kept for backward compatibility: <see cref="ProviderModel"/>, or <see cref="ModelAlias"/> when it is not set.
    /// It used to hold sometimes the alias (budget, circuit breaker of decision models) and sometimes the provider's name; new code should
    /// read the explicit fields.
    /// </summary>
    public string? Model => _providerModel ?? _modelAlias;

    public int? StatusCode { get; }

    /// <summary>The provider's error code (e.g. <c>rate_limit_exceeded</c>, <c>content_filter</c>).</summary>
    public string? ProviderCode { get; }

    /// <summary>Ziarno refused to send the content to a LiteLLM route because of the local data class rules.</summary>
    public bool IsLiteLlmDataClassRejected { get; internal init; }

    /// <summary>A further AI effect was held back by the shared AI switch.</summary>
    [Experimental(ZiarnoDiagnostics.Activities)]
    public bool IsAiSwitchPaused { get; internal init; }

    /// <summary>Longest provider message kept in <see cref="ProviderMessage"/> (a longer one is truncated with "…").</summary>
    internal const int MaxProviderMessageChars = 2000;

    /// <summary>Longest entry in <see cref="ProviderStatus"/> and <see cref="ProviderReasons"/>.</summary>
    internal const int MaxProviderTokenChars = 128;

    /// <summary>Maximum number of reasons in <see cref="ProviderReasons"/>.</summary>
    internal const int MaxProviderReasons = 16;

    private readonly string? _providerMessage;
    private readonly string? _providerStatus;
    private readonly IReadOnlyList<string> _providerReasons = [];

    /// <summary>
    /// The provider's error message without Ziarno's prefix. <see cref="Exception.Message"/> starts with
    /// "provider (model) status code: " and is sometimes extended with a hint from Ziarno (the model name on 404, the daily limit reset);
    /// this property holds only the provider's text: for Google (Vertex, Gemini API) the whole <c>error.message</c>, including further lines
    /// (<see cref="Exception.Message"/> has only the first), and for a long-running operation the operation's <c>error.message</c>; for
    /// OpenAI and Azure <c>error.message</c>; for Anthropic <c>error.message</c>; for Ollama <c>error</c>. It is never the whole response
    /// body (which could contain request data); text longer than 2000 characters is truncated with "…" at the end. Null: the provider gave
    /// no message (e.g. the error body was not JSON) or the error arose in Ziarno (timeout, no connection, budget). Note: Google's message
    /// sometimes quotes the project ID or a fragment of the request, so in logs treat it as error content, not as a constant.
    /// </summary>
    public string? ProviderMessage { get => _providerMessage; init => _providerMessage = Limit(value, MaxProviderMessageChars); }

    /// <summary>
    /// Error status in the provider's API: for Google the RPC status from <c>error.status</c> (e.g. <c>PERMISSION_DENIED</c>,
    /// <c>RESOURCE_EXHAUSTED</c>, <c>INVALID_ARGUMENT</c>; for a long-running operation, the gRPC code name), for OpenAI and Azure
    /// <c>error.type</c> (e.g. <c>invalid_request_error</c>), for Anthropic <c>error.type</c> (e.g. <c>not_found_error</c>,
    /// <c>overloaded_error</c>; the same as in <see cref="ProviderCode"/>). Null: the provider did not give it (Ollama, OpenAI without
    /// <c>type</c>) or the error arose in Ziarno. Up to 128 characters.
    /// </summary>
    public string? ProviderStatus { get => _providerStatus; init => _providerStatus = Limit(value, MaxProviderTokenChars); }

    /// <summary>The provider reported a billing refusal, e.g. disabled project billing or a required payment.</summary>
    public bool IsProviderBillingFailure { get; init; }

    /// <summary>Determines the next step after the response. Parallel attempts started earlier follow the task policy.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public ChatRecoveryMode ChatRecovery { get; init; }

    private readonly string? _providerGuardrail;
    /// <summary>Name of the rule from a structured refusal of the configured LiteLLM gateway.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public string? ProviderGuardrail
    {
        get => _providerGuardrail;
        init => _providerGuardrail = value is { Length: > 0 and <= MaxProviderTokenChars }
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? value : null;
    }

    private readonly string? _providerGuardrailPhase;
    /// <summary>Phase in which the rule was enforced, from the same refusal.</summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public string? ProviderGuardrailPhase
    {
        get => _providerGuardrailPhase;
        init => _providerGuardrailPhase = value is "pre_call" or "post_call" or "during_call" ? value : null;
    }

    /// <summary>
    /// All reasons from Google's <c>error.details[].reason</c> (<c>google.rpc.ErrorInfo</c>, e.g. <c>BILLING_DISABLED</c>,
    /// <c>SERVICE_DISABLED</c>, <c>CONSUMER_INVALID</c>, <c>IAM_PERMISSION_DENIED</c>, <c>API_KEY_INVALID</c>) in response order;
    /// <see cref="ProviderCode"/> holds only the first one (and on 429, the <c>quotaId</c>). Use it for your own classification of permanent
    /// project errors without reconstructing the response body. OpenAI, Azure, Anthropic and Ollama do not return a list of reasons, so the
    /// list is empty. At most 16 entries of 128 characters each.
    /// </summary>
    public IReadOnlyList<string> ProviderReasons
    {
        get => _providerReasons;
        init => _providerReasons = value is null
            ? []
            : [.. value.Where(reason => !string.IsNullOrWhiteSpace(reason)).Take(MaxProviderReasons).Select(reason => Limit(reason, MaxProviderTokenChars)!)];
    }

    /// <summary>
    /// Text of at most <paramref name="max"/> characters: longer text is truncated with "…" at the end without splitting a surrogate pair;
    /// empty or whitespace-only text gives null (the provider reported nothing).
    /// </summary>
    private static string? Limit(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (value.Length <= max)
        {
            return value;
        }

        var keep = max - 1;
        if (char.IsHighSurrogate(value[keep - 1]))
        {
            keep--;
        }

        return string.Concat(value.AsSpan(0, keep), "…");
    }

    /// <summary>How long to wait according to the provider (the <c>retry-after-ms</c> / <c>Retry-After</c> headers).</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// When the provider will renew the exhausted limit; set with <see cref="LlmErrorKind.QuotaExhausted"/> from a daily limit (Gemini API and
    /// Vertex: a <c>quotaId</c> with <c>PerDay</c>, renewed at midnight Pacific time or after <c>retryDelay</c>). The model's circuit breaker
    /// skips the model until then instead of for <see cref="FailoverOptions.MaxBreakSeconds"/>. Null: the provider did not say (no funds,
    /// disabled billing, a per-minute limit).
    /// </summary>
    public DateTimeOffset? QuotaResetAt { get; init; }

    /// <summary>
    /// Content filter categories, when the provider reported them; set with <see cref="LlmErrorKind.ContentFiltered"/> from Azure OpenAI
    /// (<c>content_filters</c>: hate, sexual, violence, self_harm, jailbreak, with severities) and from Gemini (<c>promptFeedback</c>).
    /// Null: the provider gave no details (OpenAI without Azure; Anthropic returns only a refusal).
    /// </summary>
    public ContentFilterDetails? ContentFilter { get; init; }

    /// <summary>
    /// Details of the exceeded budget, set with <see cref="LlmErrorKind.BudgetExceeded"/> from <see cref="Budgets.LlmBudget"/>.<c>Exceeded</c>
    /// (<see cref="Budgets.InMemoryLlmBudget"/> and any other budget that calls <c>Exceeded</c>): counter, spending, limit, currency, call
    /// estimate and payer, for building a message in the user's language. <see cref="Exception.Message"/> remains a technical text with payer
    /// identifiers (for logs), not for the user. Null: another error, or an application budget that creates the exception itself.
    /// </summary>
    public Budgets.BudgetExceededDetails? Budget { get; init; }

    /// <summary>
    /// Durable handle of a long-running operation that may have started and been charged at the provider but was not collected (video:
    /// <c>zv1:…</c> after a timeout or a polling error in <c>GenerateVideoAsync</c>). In that case Ziarno did not fail over to a fallback model
    /// and did not release the budget reservation; collect the result later with <c>GetVideoAsync(handle)</c> in the context of the same
    /// payer. Null: nothing is pending at the provider.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.Video)]
    public string? PendingOperationId { get; init; }

    /// <summary>
    /// Fills in empty model fields from a layer that knows the route. It does not overwrite what the provider or a lower layer set, so in a
    /// cascade (decision model → LLM) the alias of the model that really failed is kept. Returns the same exception (stack unchanged).
    /// </summary>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public LlmException FillModel(string? alias, string? provider, string? providerModel)
    {
        _modelAlias ??= alias;
        _provider ??= provider;
        _providerModel ??= providerModel;
        return this;
    }

    /// <summary>
    /// A copy of this error with <see cref="ChatRecoveryMode.Stop"/>, for a call the provider has already accepted: a retry or a fallback model could
    /// pay for it twice. Every detail is kept, what the error says about its cost moves to the copy, and this error becomes its inner exception.
    /// </summary>
    /// <param name="message">Message of the copy; null keeps the current one.</param>
    [Experimental(ZiarnoDiagnostics.ProviderKit)]
    public LlmException WithoutRecovery(string? message = null) =>
        BilledUsage.Move(this, new LlmException(Kind, message ?? Message, Provider, ProviderModel, StatusCode, ProviderCode, RetryAfter, this)
        {
            ModelAlias = ModelAlias,
            IsLiteLlmDataClassRejected = IsLiteLlmDataClassRejected,
            IsAiSwitchPaused = IsAiSwitchPaused,
            ProviderMessage = ProviderMessage,
            ProviderStatus = ProviderStatus,
            ProviderReasons = ProviderReasons,
            ProviderGuardrail = ProviderGuardrail,
            ProviderGuardrailPhase = ProviderGuardrailPhase,
            IsProviderBillingFailure = IsProviderBillingFailure,
            QuotaResetAt = QuotaResetAt,
            ContentFilter = ContentFilter,
            Budget = Budget,
            PendingOperationId = PendingOperationId,
            ChatRecovery = ChatRecoveryMode.Stop,
        });

    /// <summary>A transient error: the same request is worth retrying.</summary>
    public bool IsTransient => ChatRecovery != ChatRecoveryMode.Stop &&
        Kind is LlmErrorKind.RateLimited or LlmErrorKind.ServerError or LlmErrorKind.Unavailable or LlmErrorKind.Timeout;
}

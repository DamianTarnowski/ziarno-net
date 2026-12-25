using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Activities;
using Ziarno.Audit;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Agents;

/// <summary>State of a durable agent run (<see cref="DurableAgentRunner"/>).</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public enum AgentRunStatus
{
    /// <summary>
    /// The run is active and a worker can pick it up after acquiring the lease. It also stays in this state after a transient provider
    /// error (the last step then has the kind <see cref="AgentRunStepKind.Failed"/>) or after an interrupted model call that the provider
    /// charged for (<see cref="AgentRunStepKind.Cancelled"/>), and waits until the application resumes it.
    /// </summary>
    Running,

    /// <summary>The run is paused on a write tool that requires human approval (HITL).</summary>
    WaitingForApproval,

    /// <summary>The run ended with the final response of the model.</summary>
    Completed,

    /// <summary>The run was stopped by a permanent provider error, a series of consecutive transient errors or a tool contract error.</summary>
    Failed,

    /// <summary>The run was cancelled (e.g. by a GDPR activity cutoff or an explicit withdrawal).</summary>
    Cancelled,

    /// <summary>The run was stopped before the next step because the limit of steps, cost, time or approval validity was exhausted.</summary>
    LimitExceeded,
}

/// <summary>Kind of a single step recorded in the journal of an agent run.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public enum AgentRunStepKind
{
    ModelTurn,
    ToolCall,
    ApprovalRequested,
    ApprovalResolved,
    Completed,
    Failed,
    LimitExceeded,
    Cancelled,
}

/// <summary>Reason why a run was stopped by a hard limit or a safety barrier.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public enum AgentRunLimitReason
{
    None,
    MaxSteps,
    MaxTotalCost,
    MaxDuration,
    ApprovalExpired,
    ActivityRefused,
    ContextVerificationFailed,
    UnknownStepCost,
    CurrencyMismatch,
}

/// <summary>Result of recording a HITL approval decision in the run store.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public enum AgentRunApprovalOutcome
{
    Resolved,
    NotFound,
    NotWaitingForApproval,
    ApprovalMismatch,
    UnauthorizedOwner,
    Expired,
    AlreadyResolved,
}

/// <summary>
/// Hard limits of a whole durable agent run: number of steps, total cost, duration, validity of the wait for human
/// approval (HITL), and the worker lease duration.
/// </summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunLimits
{
    public const int MaxAllowedSteps = 200;
    public static readonly TimeSpan MaxAllowedDuration = TimeSpan.FromDays(7);
    public static readonly TimeSpan MinLeaseDuration = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxLeaseDuration = TimeSpan.FromHours(1);

    /// <summary>Maximum number of steps (model turns and tool calls) in one run (1–200, default 16).</summary>
    public int MaxSteps { get; init; } = 16;

    /// <summary>Optional hard limit on the total cost of the run in <see cref="Currency"/> (null = no additional session limit).</summary>
    public decimal? MaxTotalCost { get; init; }

    /// <summary>
    /// Expected currency of <see cref="MaxTotalCost"/> (e.g. <c>USD</c>). When set, a response in another currency or without one
    /// ends the run fail-closed (<see cref="AgentRunLimitReason.CurrencyMismatch"/>).
    /// </summary>
    public string? Currency { get; init; }

    /// <summary>
    /// When <see langword="true"/> (default) and <see cref="MaxTotalCost"/> is set, a model turn with an unknown cost
    /// ends the run fail-closed (<see cref="AgentRunLimitReason.UnknownStepCost"/>) instead of skipping the budget check.
    /// </summary>
    public bool RequireKnownCostWhenBudgeted { get; init; } = true;

    /// <summary>
    /// Maximum lifetime of the run since its creation (default 24 hours, range (0, 7 days]). It also interrupts the verification and the
    /// admission of a step, the model call and the tool in progress, and nothing starts after it. A write interrupted this way has an unknown
    /// result: the run ends with the error code <c>ToolExecutionUncertain</c>.
    /// </summary>
    public TimeSpan MaxDuration { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Validity of a request for human approval (default 24 hours, range (0, 7 days]).</summary>
    public TimeSpan ApprovalTimeout { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Duration of the exclusive worker lease that protects against double execution (default 2 minutes, range [5 s, 1 h]).</summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Maximum size of a single tool result saved in the run state (UTF-16 characters).</summary>
    public int MaxToolResultChars { get; init; } = 64_000;

    /// <summary>Validates all limits, fail-closed.</summary>
    public void Validate()
    {
        if (MaxSteps is < 1 or > MaxAllowedSteps)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxSteps), MaxSteps, $"MaxSteps must be in the range 1–{MaxAllowedSteps}.");
        }

        if (MaxTotalCost is < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxTotalCost), MaxTotalCost, "MaxTotalCost must not be negative.");
        }

        if (Currency is not null && (string.IsNullOrWhiteSpace(Currency) || Currency.Length > 16 || Currency.Any(char.IsControl)))
        {
            throw new ArgumentException("Currency must be a non-empty currency code (up to 16 characters, no control characters).", nameof(Currency));
        }

        if (MaxDuration <= TimeSpan.Zero || MaxDuration > MaxAllowedDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDuration), MaxDuration, "MaxDuration must be in the range (0, 7 days].");
        }

        if (ApprovalTimeout <= TimeSpan.Zero || ApprovalTimeout > MaxAllowedDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(ApprovalTimeout), ApprovalTimeout, "ApprovalTimeout must be in the range (0, 7 days].");
        }

        if (LeaseDuration < MinLeaseDuration || LeaseDuration > MaxLeaseDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(LeaseDuration), LeaseDuration, "LeaseDuration must be in the range [5 s, 1 h].");
        }

        if (MaxToolResultChars is < 256 or > 512_000)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxToolResultChars), MaxToolResultChars, "MaxToolResultChars must be in the range 256–512000.");
        }
    }

    internal bool MatchesPersisted(AgentRunLimits other) =>
        MaxSteps == other.MaxSteps
        && MaxTotalCost == other.MaxTotalCost
        && string.Equals(NormalizeCurrency(Currency), NormalizeCurrency(other.Currency), StringComparison.OrdinalIgnoreCase)
        && RequireKnownCostWhenBudgeted == other.RequireKnownCostWhenBudgeted
        && MaxDuration == other.MaxDuration
        && ApprovalTimeout == other.ApprovalTimeout
        && LeaseDuration == other.LeaseDuration
        && MaxToolResultChars == other.MaxToolResultChars;

    private static string? NormalizeCurrency(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();
}

/// <summary>
/// Durable marker of a started tool call, saved before the tool is called and cleared in the checkpoint after the step ends.
/// It protects against blindly repeating the call after a failure between execution and saving.
/// </summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunActiveToolCall(
    string CallId,
    string ToolName,
    string ArgumentsJson,
    string ExecutionId,
    DateTimeOffset StartedAtUtc,
    bool IsApprovedWrite = false);

/// <summary>
/// Persisted run configuration (write mode, limits, activity owner, policy version),
/// checked every time the run is resumed.
/// </summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunPersistedConfiguration(
    ToolWriteMode WriteMode,
    AgentRunLimits Limits,
    string? ActivityOwnerApplication = null,
    string? ActivityOwnerUser = null,
    string? WritePolicyVersion = null,
    bool FailOnToolException = false)
{
    public AgentRunLiteLlmRevision? LiteLlmRevision { get; init; }
    public AiAuditRunOrigin? AuditOrigin { get; init; }

    /// <inheritdoc cref="AgentRunRecord.RequiresWritePolicyVerifier"/>
    public bool RequiresWritePolicyVerifier { get; init; }

    /// <inheritdoc cref="AgentRunRecord.UntrustedInputExemptTools"/>
    public IReadOnlyList<string>? UntrustedInputExemptTools { get; init; }

    /// <inheritdoc cref="AgentRunRecord.ToolProtection"/>
    public AgentRunToolProtection? ToolProtection { get; init; }

    public AiActivityOwner? ToActivityOwner() =>
        ActivityOwnerApplication is not null && ActivityOwnerUser is not null
            ? new AiActivityOwner(ActivityOwnerApplication, ActivityOwnerUser)
            : null;
}

/// <summary>
/// Settings of the <see cref="Toolbox"/> that hold writes after untrusted data, saved when a run is created. A run is not resumed with a
/// <see cref="Toolbox"/> that would let through a write these settings hold.
/// </summary>
/// <param name="UntrustedWritePolicy">Value of <see cref="Toolbox.UntrustedWritePolicy"/>.</param>
/// <param name="GuardFailure">Value of <see cref="Toolbox.GuardFailure"/>.</param>
/// <param name="OnInjection">Value of <see cref="Toolbox.OnInjection"/>.</param>
/// <param name="HasGuard">Whether <see cref="Toolbox.Guard"/> was set.</param>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunToolProtection(
    UntrustedDataWritePolicy UntrustedWritePolicy,
    GuardFailureMode GuardFailure,
    InjectionResponse OnInjection,
    bool HasGuard)
{
    /// <summary>
    /// Value of <see cref="Toolbox.GuardThreshold"/>; 0 when it was not set, so that the model of the guard or the default decides. Null in a
    /// record saved without it, and then a resume does not compare it.
    /// </summary>
    public double? GuardThreshold { get; init; }

    internal static AgentRunToolProtection? From(Toolbox? toolbox) =>
        toolbox is null ? null : new(toolbox.UntrustedWritePolicy, toolbox.GuardFailure, toolbox.OnInjection, toolbox.Guard is not null)
        {
            GuardThreshold = toolbox.GuardThreshold ?? 0,
        };

    /// <summary>
    /// The first setting that protects less in <paramref name="current"/>; null when there is none. Holding writes and withholding the
    /// data protect from different things, so neither replaces the other.
    /// </summary>
    internal string? WeakenedBy(AgentRunToolProtection current) =>
        UntrustedWritePolicy != UntrustedDataWritePolicy.Allow && current.UntrustedWritePolicy != UntrustedWritePolicy ? nameof(UntrustedWritePolicy)
        : GuardFailure != GuardFailureMode.Allow && current.GuardFailure != GuardFailure ? nameof(GuardFailure)
        : OnInjection != InjectionResponse.Warn && current.OnInjection != OnInjection ? nameof(OnInjection)
        : HasGuard && !current.HasGuard ? nameof(Toolbox.Guard)
        : HasGuard && RaisesThreshold(current.GuardThreshold ?? 0) ? nameof(Toolbox.GuardThreshold)
        : null;

    /// <summary>
    /// Zero stands for the threshold of the guard's model, which is not known here: it can be lower or higher than any value from the code, so
    /// only zero is certainly not higher than zero, and zero may be higher than a value from the code.
    /// </summary>
    private bool RaisesThreshold(double current) => GuardThreshold switch
    {
        null => false,
        0 => current != 0,
        { } saved => current == 0 || current > saved,
    };
}

internal sealed record AgentRunToolJournalOutcome(
    string ResultText,
    bool IsError,
    bool TouchedUntrusted,
    AgentRunGuardState? GuardState = null);

/// <summary>
/// Durable safety latches of tools from <see cref="Toolbox"/>, carried between steps and process restarts:
/// a detected prompt injection attempt, a guard that failed, and the changed/first observed version of the write policy. They record what happened;
/// <see cref="Toolbox.OnInjection"/> and <see cref="Toolbox.GuardFailure"/> of each <see cref="Toolbox"/> decide whether it holds writes.
/// </summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunGuardState(
    bool InjectionDetected = false,
    bool GuardFailed = false,
    bool PolicyChanged = false,
    string? ObservedPolicyVersion = null)
{
    /// <summary>Merges the previous and the new latch state monotonically (flags never go back from true to false).</summary>
    public static AgentRunGuardState? Merge(AgentRunGuardState? existing, AgentRunGuardState? incoming)
    {
        if (existing is null && incoming is null)
        {
            return null;
        }

        return new AgentRunGuardState(
            InjectionDetected: (existing?.InjectionDetected == true) || (incoming?.InjectionDetected == true),
            GuardFailed: (existing?.GuardFailed == true) || (incoming?.GuardFailed == true),
            PolicyChanged: (existing?.PolicyChanged == true) || (incoming?.PolicyChanged == true),
            ObservedPolicyVersion: existing?.ObservedPolicyVersion ?? incoming?.ObservedPolicyVersion);
    }
}

/// <summary>Tool call saved in the durable snapshot of an assistant message (no reflection, AOT).</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunToolCallSnapshot(string CallId, string ToolName, string ArgumentsJson, bool InvalidArguments = false);

/// <summary>Tool result saved in the durable snapshot of a message with the <c>tool</c> role (no reflection, AOT).</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunToolResultSnapshot(string CallId, string ResultText, bool IsError = false);

/// <summary>
/// Reflection-free (Native AOT) snapshot of one conversation message of a durable agent run. It keeps the text,
/// tool calls, tool results and the <see cref="ZiarnoTurnState"/> replay metadata.
/// </summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunMessageSnapshot(
    string Role,
    string? Text = null,
    IReadOnlyList<AgentRunToolCallSnapshot>? ToolCalls = null,
    IReadOnlyList<AgentRunToolResultSnapshot>? ToolResults = null,
    string? TurnStateJson = null)
{
    /// <summary>Converts an MEAI message to an AOT-safe snapshot.</summary>
    public static AgentRunMessageSnapshot FromChatMessage(ChatMessage message) => FromChatMessage(message, withCalls: true);

    /// <summary>Without the calls when the caller converts them itself: their arguments may give a value only once.</summary>
    internal static AgentRunMessageSnapshot FromChatMessage(ChatMessage message, bool withCalls)
    {
        ArgumentNullException.ThrowIfNull(message);
        var role = NormalizeRole(message.Role);
        var textBuilder = new StringBuilder();
        List<AgentRunToolCallSnapshot>? calls = null;
        List<AgentRunToolResultSnapshot>? results = null;

        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text when !string.IsNullOrEmpty(text.Text):
                    if (textBuilder.Length > 0)
                    {
                        textBuilder.Append('\n');
                    }

                    textBuilder.Append(text.Text);
                    break;
                case FunctionCallContent call when withCalls && !call.InformationalOnly:
                    (calls ??= []).Add(FromCall(call));
                    break;
                case FunctionResultContent result:
                    results ??= [];
                    var isError = ZiarnoJson.IsFailedToolResult(result);
                    var resultText = isError
                        ? (ZiarnoTexts.Polish ? "Błąd wykonania narzędzia." : "Tool execution error.")
                        : FormatResultObject(result.Result);
                    results.Add(new AgentRunToolResultSnapshot(result.CallId ?? "", resultText, isError));
                    break;
            }
        }

        string? turnStateJson = null;
        if (role == "assistant")
        {
            var captured = ZiarnoTurnState.Capture(message);
            if (captured is { ValueKind: JsonValueKind.Object } elem)
            {
                turnStateJson = elem.GetRawText();
            }
        }

        return new AgentRunMessageSnapshot(
            role,
            textBuilder.Length > 0 ? textBuilder.ToString() : null,
            calls,
            results,
            turnStateJson);
    }

    internal static AgentRunToolCallSnapshot FromCall(FunctionCallContent call)
    {
        var invalid = ZiarnoJson.HasUnreadableArguments(call);
        return new AgentRunToolCallSnapshot(
            string.IsNullOrWhiteSpace(call.CallId) ? Guid.NewGuid().ToString("N") : call.CallId,
            call.Name ?? "",
            invalid ? "{}" : SerializeArguments(call.Arguments),
            invalid);
    }

    /// <summary>Restores the MEAI message together with the <see cref="ZiarnoTurnState"/> metadata.</summary>
    public ChatMessage ToChatMessage()
    {
        var role = Role switch
        {
            "system" => ChatRole.System,
            "user" => ChatRole.User,
            "assistant" => ChatRole.Assistant,
            "tool" => ChatRole.Tool,
            _ => throw new InvalidDataException($"Unknown message role in the run record: '{Role}'."),
        };

        var contents = new List<AIContent>();
        if (!string.IsNullOrEmpty(Text))
        {
            contents.Add(new TextContent(Text));
        }

        if (ToolCalls is { Count: > 0 })
        {
            foreach (var call in ToolCalls)
            {
                var args = ParseArguments(call.ArgumentsJson);
                contents.Add(new FunctionCallContent(call.CallId, call.ToolName, args));
            }
        }

        if (ToolResults is { Count: > 0 })
        {
            foreach (var result in ToolResults)
            {
                contents.Add(new FunctionResultContent(result.CallId, result.ResultText));
            }
        }

        var message = new ChatMessage(role, contents);
        if (role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(TurnStateJson))
        {
            using var doc = JsonDocument.Parse(TurnStateJson);
            ZiarnoTurnState.Restore(message, doc.RootElement.Clone());
        }

        return message;
    }

    internal static string SerializeArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return "{}";
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var key in arguments.Keys.OrderBy(static k => k, StringComparer.Ordinal))
            {
                writer.WritePropertyName(key);
                WriteArgumentValue(writer, arguments[key]);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, checked((int)ms.Length));
    }

    internal static Dictionary<string, object?> ParseArguments(string? argumentsJson)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return result;
        }

        using var doc = JsonDocument.Parse(argumentsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Tool arguments in the run record must be a JSON object.");
        }

        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            result[prop.Name] = prop.Value.Clone();
        }

        return result;
    }

    internal static string FormatResultObject(object? value) => value switch
    {
        null => "",
        string s => s,
        JsonElement el => el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.GetRawText(),
        bool b => b ? "true" : "false",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    private static void WriteArgumentValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement el:
                el.WriteTo(writer);
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case sbyte sb:
                writer.WriteNumberValue(sb);
                break;
            case byte by:
                writer.WriteNumberValue(by);
                break;
            case short sh:
                writer.WriteNumberValue(sh);
                break;
            case ushort ush:
                writer.WriteNumberValue(ush);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case uint ui:
                writer.WriteNumberValue(ui);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case ulong ul:
                writer.WriteNumberValue(ul);
                break;
            case double d when double.IsFinite(d):
                writer.WriteNumberValue(d);
                break;
            case float f when float.IsFinite(f):
                writer.WriteNumberValue(f);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case IDictionary<string, object?> dict:
                writer.WriteStartObject();
                foreach (var k in dict.Keys.OrderBy(static x => x, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(k);
                    WriteArgumentValue(writer, dict[k]);
                }

                writer.WriteEndObject();
                break;
            case IEnumerable list:
                writer.WriteStartArray();
                foreach (var item in list)
                {
                    WriteArgumentValue(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(value.ToString() ?? "");
                break;
        }
    }

    private static string NormalizeRole(ChatRole role)
    {
        if (role == ChatRole.System) return "system";
        if (role == ChatRole.User) return "user";
        if (role == ChatRole.Assistant) return "assistant";
        if (role == ChatRole.Tool) return "tool";
        throw new ArgumentException($"Unsupported message role in a durable run: '{role.Value}'.", nameof(role));
    }
}

/// <summary>Request for approval of a write tool (HITL) in a paused agent run.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunApproval(
    string ApprovalId,
    string CallId,
    string ToolName,
    string ArgumentsJson,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    bool? Approved = null,
    string? DecisionReason = null,
    DateTimeOffset? ResolvedAtUtc = null,
    string? ResolvedByUser = null);

/// <summary>Single entry in the step history of an agent run (no secrets and no full response text).</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunStepRecord(
    int Sequence,
    AgentRunStepKind Kind,
    DateTimeOffset TimestampUtc,
    string? Summary = null,
    string? ToolName = null,
    string? CallId = null,
    string? ModelAlias = null,
    decimal? StepCost = null,
    string? Currency = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    AgentRunLimitReason LimitReason = AgentRunLimitReason.None);

/// <summary>Pinned deployment and prompt of a durable run, without request content.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunLiteLlmRevision(
    string DeploymentId, string ModelRevision, string PromptSha256, string RouteFingerprint);

/// <summary>Complete durable state of an agent run, read from and written to <see cref="IAgentRunStore"/>.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunRecord
{
    public required string RunId { get; init; }
    public required string Tenant { get; init; }
    public string? User { get; init; }
    public string? Scope { get; init; }
    public string? IdempotencyKey { get; init; }
    public required string RequestFingerprint { get; init; }
    public required string TaskName { get; init; }
    public AgentRunLiteLlmRevision? LiteLlmRevision { get; init; }
    /// <summary>Sources and object assigned when the run was created, without the address, role and class of the current call.</summary>
    public AiAuditRunOrigin? AuditOrigin { get; init; }
    public ToolWriteMode WriteMode { get; init; } = ToolWriteMode.Suggest;
    public AgentRunLimits Limits { get; init; } = new();
    public AiActivityOwner? ActivityOwner { get; init; }
    public string? WritePolicyVersion { get; init; }

    /// <summary>
    /// Whether the run was created with <see cref="AgentRunRequest.WritePolicyVerifierAsync"/>. Such a run cannot be resumed without a
    /// verifier. A store has to save this value with the other settings of the run; a record without it reads as <see langword="false"/>.
    /// </summary>
    public bool RequiresWritePolicyVerifier { get; init; }

    /// <summary>
    /// Tools exempt from the hold on writes after untrusted input (<see cref="AgentRunRequest.UntrustedInputExemptTools"/>), as given when
    /// the run was created. A resume may leave some out, but it cannot add any. A store has to save this list with the other settings of
    /// the run; a record without it has no exemptions.
    /// </summary>
    public IReadOnlyList<string>? UntrustedInputExemptTools { get; init; }

    /// <summary>
    /// Settings of the <see cref="Toolbox"/> that hold writes, from the worker that created the run. A store has to save them with the other
    /// settings of the run; null (no <see cref="Toolbox"/>, or a record without them) means that a resume does not compare them.
    /// </summary>
    public AgentRunToolProtection? ToolProtection { get; init; }
    public bool FailOnToolException { get; init; }
    public AgentRunStatus Status { get; init; } = AgentRunStatus.Running;
    public AgentRunLimitReason LimitReason { get; init; } = AgentRunLimitReason.None;
    public int Version { get; init; } = 1;
    public int StepsCompleted { get; init; }
    public decimal TotalCost { get; init; }
    public string? Currency { get; init; }
    public long TotalInputTokens { get; init; }
    public long TotalOutputTokens { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public DateTimeOffset DeadlineUtc { get; init; }
    public string? LeaseOwner { get; init; }
    public DateTimeOffset? LeaseUntilUtc { get; init; }
    public Guid LeaseFence { get; init; }
    public bool InitialUntrustedInput { get; init; }
    public bool HasUntrustedToolData { get; init; }
    public AgentRunGuardState? GuardState { get; init; }
    public AgentRunActiveToolCall? ActiveToolCall { get; init; }

    /// <summary>The final answer can be incomplete when <see cref="ErrorCode"/> is <c>OutputTruncated</c>.</summary>
    public string? FinalText { get; init; }

    /// <summary>
    /// Reason for stopping. A completed run can report <c>OutputTruncated</c> for a partial answer.
    /// </summary>
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public AgentRunApproval? PendingApproval { get; init; }
    public IReadOnlyList<AgentRunToolCallSnapshot> PendingToolCalls { get; init; } = [];
    public IReadOnlyList<AgentRunMessageSnapshot> Messages { get; init; } = [];
    public IReadOnlyList<AgentRunStepRecord> Steps { get; init; } = [];
    public bool Anonymized { get; init; }

    /// <summary>Whether the run has reached a final state and will not be resumed.</summary>
    public bool IsTerminal => Status is AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.LimitExceeded;
}

/// <summary>Request to create a durable run in <see cref="IAgentRunStore"/> or to get an existing one idempotently.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunCreateRequest(
    string RunId,
    string Tenant,
    string? User,
    string? Scope,
    string? IdempotencyKey,
    string RequestFingerprint,
    string TaskName,
    DateTimeOffset DeadlineUtc,
    bool InitialUntrustedInput,
    IReadOnlyList<AgentRunMessageSnapshot> InitialMessages)
{
    public ToolWriteMode WriteMode { get; init; } = ToolWriteMode.Suggest;
    public AgentRunLimits? Limits { get; init; }
    public AiActivityOwner? ActivityOwner { get; init; }
    public string? WritePolicyVersion { get; init; }

    /// <inheritdoc cref="AgentRunRecord.RequiresWritePolicyVerifier"/>
    public bool RequiresWritePolicyVerifier { get; init; }

    /// <inheritdoc cref="AgentRunRecord.UntrustedInputExemptTools"/>
    public IReadOnlyList<string>? UntrustedInputExemptTools { get; init; }

    /// <inheritdoc cref="AgentRunRecord.ToolProtection"/>
    public AgentRunToolProtection? ToolProtection { get; init; }
    public bool FailOnToolException { get; init; }
    public AiAuditRunOrigin? AuditOrigin { get; init; }

    internal AgentRunPersistedConfiguration BuildPersistedConfiguration() =>
        new(
            WriteMode,
            Limits ?? new AgentRunLimits(),
            ActivityOwner?.Application,
            ActivityOwner?.User,
            WritePolicyVersion,
            FailOnToolException)
        {
            AuditOrigin = AuditOrigin,
            RequiresWritePolicyVerifier = RequiresWritePolicyVerifier,
            UntrustedInputExemptTools = UntrustedInputExemptTools,
            ToolProtection = ToolProtection,
        };
}

/// <summary>Result of <see cref="IAgentRunStore.CreateOrGetAsync"/>.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunCreateResult(AgentRunRecord Run, bool CreatedNew, bool FingerprintConflict);

/// <summary>Active exclusive lease of a run with a monotonic fencing token (<see cref="Fence"/>).</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunLease(
    string RunId,
    string LeaseOwner,
    Guid Fence,
    int Version,
    DateTimeOffset ExpiresAtUtc,
    AgentRunRecord Run);

/// <summary>Atomic state change after a single step of a run (with a version and fencing token check).</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunCheckpoint
{
    public required int ExpectedVersion { get; init; }
    public required Guid LeaseFence { get; init; }
    public required AgentRunStatus NewStatus { get; init; }
    public AgentRunLimitReason LimitReason { get; init; } = AgentRunLimitReason.None;
    public required AgentRunStepRecord Step { get; init; }
    public AgentRunLiteLlmRevision? LiteLlmRevision { get; init; }
    public IReadOnlyList<AgentRunMessageSnapshot> AppendMessages { get; init; } = [];
    public AgentRunApproval? PendingApproval { get; init; }
    public IReadOnlyList<AgentRunToolCallSnapshot> PendingToolCalls { get; init; } = [];
    public bool HasUntrustedToolData { get; init; }
    public AgentRunGuardState? GuardState { get; init; }
    public string? FinalText { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public decimal TotalCost { get; init; }
    public string? Currency { get; init; }
    public long TotalInputTokens { get; init; }
    public long TotalOutputTokens { get; init; }
    public int StepsCompleted { get; init; }

    /// <summary>Request to extend the lease; it never shortens it, because a renewal may have extended it while the step was being saved. A store with its own clock (a database server) computes the time itself from <see cref="AgentRunLimits.LeaseDuration"/>.</summary>
    public DateTimeOffset? ExtendLeaseUntilUtc { get; init; }
}

/// <summary>Human decision (HITL) for a paused write tool call.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunApprovalDecision(string ApprovalId, bool Approved, string? Reason = null);

/// <summary>Result of recording a HITL decision in the store.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunApprovalResult(AgentRunApprovalOutcome Outcome, AgentRunRecord? Run = null);

/// <summary>Request to start or resume a durable run in <see cref="DurableAgentRunner"/>.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunRequest
{
    /// <summary>
    /// Tenant that owns the run and pays for it. <see cref="Tenant"/>, <see cref="User"/> and <see cref="Scope"/> must not start or end with
    /// white space, because the payer is built without it.
    /// </summary>
    public required string Tenant { get; init; }

    /// <summary>Person who owns the run and to whom it is charged; null for a run without a person.</summary>
    public string? User { get; init; }

    /// <summary>Cost scope of the run, for example a case.</summary>
    public string? Scope { get; init; }
    public string? IdempotencyKey { get; init; }
    public required string TaskName { get; init; }
    public required string Prompt { get; init; }
    public string? SystemInstructions { get; init; }
    public IReadOnlyList<ChatMessage>? InitialHistory { get; init; }
    public ToolWriteMode WriteMode { get; init; } = ToolWriteMode.Suggest;
    public bool UntrustedInput { get; init; }
    public InjectionGuardCriteria? GuardCriteria { get; init; }
    public string? WritePolicyVersion { get; init; }

    /// <summary>
    /// Check of the current write permission before each write. A run created with a verifier can be resumed only with a verifier.
    /// </summary>
    public Func<ToolContext, CancellationToken, ValueTask<ToolWritePolicySnapshot?>>? WritePolicyVerifierAsync { get; init; }

    /// <summary>
    /// Tools exempt from the hold on automatic writes after untrusted input (<see cref="ToolContext.UntrustedInputExemptTools"/>). The list
    /// is saved when the run is created; a resume may leave some tools out, but it cannot add any.
    /// </summary>
    public IReadOnlyCollection<string>? UntrustedInputExemptTools { get; init; }
    public IReadOnlyDictionary<string, object?>? ToolItems { get; init; }
    public AgentRunLimits Limits { get; init; } = new();

    /// <summary>
    /// Options of the model calls. Tools run only from the <see cref="Toolbox"/> of the runner, so an <see cref="OnDemandToolSession"/>
    /// is refused, and so are functions when the runner has no Toolbox. The run is always paid by its own tenant, user and scope: another
    /// payer from <see cref="Budgets.LlmBudget.WithBudget"/> is refused.
    /// </summary>
    public ChatOptions? ChatOptions { get; init; }
    public string? WorkerId { get; init; }
    public AiActivityOwner? ActivityOwner { get; init; }
    public bool FailOnToolException { get; init; }
    /// <summary>Sources and object passed when the run is created. They are persisted together with its state.</summary>
    public AiAuditRunOrigin? AuditOrigin { get; init; }

    internal string ComputeFingerprint()
    {
        var sb = new StringBuilder();
        AppendField(sb, "v3");
        AppendField(sb, Tenant);
        AppendField(sb, User);
        AppendField(sb, Scope);
        AppendField(sb, TaskName);
        AppendField(sb, ((int)WriteMode).ToString(CultureInfo.InvariantCulture));
        AppendField(sb, UntrustedInput ? "1" : "0");
        AppendField(sb, WritePolicyVersion);
        AppendField(sb, FailOnToolException ? "1" : "0");
        AppendField(sb, ActivityOwner?.Application);
        AppendField(sb, ActivityOwner?.User);
        AppendField(sb, Limits.MaxSteps.ToString(CultureInfo.InvariantCulture));
        AppendField(sb, Limits.MaxTotalCost?.ToString(CultureInfo.InvariantCulture));
        AppendField(sb, Limits.Currency?.Trim().ToUpperInvariant());
        AppendField(sb, Limits.RequireKnownCostWhenBudgeted ? "1" : "0");
        AppendField(sb, Limits.MaxDuration.Ticks.ToString(CultureInfo.InvariantCulture));
        AppendField(sb, Limits.ApprovalTimeout.Ticks.ToString(CultureInfo.InvariantCulture));
        AppendField(sb, Limits.LeaseDuration.Ticks.ToString(CultureInfo.InvariantCulture));
        AppendField(sb, Limits.MaxToolResultChars.ToString(CultureInfo.InvariantCulture));

        if (UntrustedInputExemptTools is { Count: > 0 })
        {
            var sorted = UntrustedInputExemptTools.OrderBy(static t => t, StringComparer.Ordinal).ToArray();
            AppendField(sb, sorted.Length.ToString(CultureInfo.InvariantCulture));
            foreach (var tool in sorted)
            {
                AppendField(sb, tool);
            }
        }
        else
        {
            AppendField(sb, "0");
        }

        AppendField(sb, SystemInstructions);
        if (InitialHistory is { Count: > 0 })
        {
            AppendField(sb, InitialHistory.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var msg in InitialHistory)
            {
                var snap = AgentRunMessageSnapshot.FromChatMessage(msg);
                AppendField(sb, snap.Role);
                AppendField(sb, snap.Text);
                AppendField(sb, snap.TurnStateJson);
                AppendField(sb, (snap.ToolCalls?.Count ?? 0).ToString(CultureInfo.InvariantCulture));
                if (snap.ToolCalls is not null)
                {
                    foreach (var c in snap.ToolCalls)
                    {
                        AppendField(sb, c.CallId);
                        AppendField(sb, c.ToolName);
                        AppendField(sb, c.ArgumentsJson);
                        AppendField(sb, c.InvalidArguments ? "1" : "0");
                    }
                }

                AppendField(sb, (snap.ToolResults?.Count ?? 0).ToString(CultureInfo.InvariantCulture));
                if (snap.ToolResults is not null)
                {
                    foreach (var r in snap.ToolResults)
                    {
                        AppendField(sb, r.CallId);
                        AppendField(sb, r.ResultText);
                        AppendField(sb, r.IsError ? "1" : "0");
                    }
                }
            }
        }
        else
        {
            AppendField(sb, "0");
        }

        AppendField(sb, Prompt);
        if (AuditOrigin is { } origin)
        {
            AppendField(sb, "audit-origin");
            AppendField(sb, origin.ObjectId);
            AppendField(sb, origin.Sources.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var source in origin.Sources)
            {
                AppendField(sb, source.Document);
                AppendField(sb, source.Page?.ToString(CultureInfo.InvariantCulture));
                AppendField(sb, source.Sha256.ToLowerInvariant());
            }
        }
        if (AuditOrigin is { } published && published.Sources.Any(source => source.IndexedRevision is not null))
        {
            AppendField(sb, "published-source-versions");
            foreach (var source in published.Sources)
            {
                AppendField(sb, source.PublishedVersion);
                AppendField(sb, source.IndexedRevision?.ToString("D"));
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static void AppendField(StringBuilder sb, string? value)
    {
        if (value is null)
        {
            sb.Append("-;");
            return;
        }

        sb.Append(value.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':')
            .Append(value)
            .Append(';');
    }
}

/// <summary>Result of a <see cref="DurableAgentRunner"/> call.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunExecutionResult(AgentRunRecord Run, bool ExecutedAnyStep, bool LeaseContended = false)
{
    /// <summary>The next step is waiting to be admitted again by the AI switch.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AiSwitchPaused { get; init; }
}

/// <summary>
/// Durable store of agent run checkpoints. <see cref="InMemoryAgentRunStore"/> is the in-memory implementation; a database-backed
/// implementation keeps runs across process restarts.
/// </summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public interface IAgentRunStore
{
    Task EnsureCreatedAsync(CancellationToken cancellationToken = default);

    Task<AgentRunCreateResult> CreateOrGetAsync(AgentRunCreateRequest request, CancellationToken cancellationToken = default);

    Task<AgentRunRecord?> GetAsync(string tenant, string runId, CancellationToken cancellationToken = default);

    Task<AgentRunLease?> TryAcquireLeaseAsync(string tenant, string runId, string leaseOwner, TimeSpan leaseDuration, CancellationToken cancellationToken = default);

    /// <summary>
    /// Extends the exclusive lease of an ongoing run (without changing the version number) if the fencing token is still current.
    /// Returns the new expiration date, or <see langword="null"/> when the lease has been lost or the run has ended.
    /// </summary>
    Task<DateTimeOffset?> TryRenewLeaseAsync(string tenant, string runId, Guid leaseFence, TimeSpan leaseDuration, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically saves the durable marker of a started tool call before the tool runs.
    /// Returns <see langword="null"/> on a version conflict or a lost lease.
    /// A store with its own clock extends the lease by <see cref="AgentRunLimits.LeaseDuration"/> from its own moment, not to the given time.
    /// </summary>
    Task<AgentRunRecord?> MarkToolCallStartedAsync(
        string tenant,
        string runId,
        int expectedVersion,
        Guid leaseFence,
        AgentRunActiveToolCall activeToolCall,
        DateTimeOffset? extendLeaseUntilUtc = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically saves the next step and the run state only when <see cref="AgentRunCheckpoint.ExpectedVersion"/>
    /// and <see cref="AgentRunCheckpoint.LeaseFence"/> match the current record in the store. Returns <see langword="null"/>
    /// on a lost lease or a version conflict.
    /// </summary>
    Task<AgentRunRecord?> AppendCheckpointAsync(string tenant, string runId, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default);

    Task ReleaseLeaseAsync(string tenant, string runId, Guid leaseFence, CancellationToken cancellationToken = default);

    Task<AgentRunApprovalResult> RecordApprovalDecisionAsync(
        string tenant, string? user, string runId, AgentRunApprovalDecision decision, CancellationToken cancellationToken = default);

    /// <summary>
    /// GDPR anonymization of a user within a tenant: removes the user identifier, scope, idempotency key, request fingerprint,
    /// message history, approval arguments, step summaries and final texts, and keeps step counts, status and cost totals for billing.
    /// </summary>
    Task<int> AnonymizeUserAsync(string tenant, string user, CancellationToken cancellationToken = default);

    Task<int> DeleteTenantAsync(string tenant, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentRunRecord>> ListRunsAsync(
        string tenant, AgentRunStatus? status = null, int limit = 50, CancellationToken cancellationToken = default);
}

internal static class AgentRunValidation
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string ValidateId(string value, string paramName, int maxLength = 256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        if (value.Length > maxLength || value.Any(char.IsControl))
        {
            throw new ArgumentException($"{paramName}: at most {maxLength} characters, no control characters.", paramName);
        }

        try { _ = StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException ex) { throw new ArgumentException($"{paramName} contains invalid UTF-16.", paramName, ex); }
        return value;
    }

    public static string? ValidateOptionalId(string? value, string paramName, int maxLength = 256) =>
        value is null ? null : ValidateId(value, paramName, maxLength);

    /// <summary>The payer is built without white space at the ends of an identifier, so with it somebody else would pay.</summary>
    public static void ValidatePayerId(string? value, string paramName)
    {
        if (value is not null && value.Length != value.AsSpan().Trim().Length)
        {
            throw new ArgumentException($"{paramName} must not start or end with white space.", paramName);
        }
    }

    public static string? Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars)
        {
            return value;
        }

        var cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return value[..cut] + "…";
    }
}

/// <summary>Internal state envelope serialized without reflection (Native AOT) in the JSON column of durable stores.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed record AgentRunStatePayload(
    IReadOnlyList<AgentRunMessageSnapshot> Messages,
    IReadOnlyList<AgentRunToolCallSnapshot> PendingToolCalls,
    AgentRunApproval? PendingApproval,
    AgentRunGuardState? GuardState = null,
    AgentRunPersistedConfiguration? Configuration = null,
    AgentRunActiveToolCall? ActiveToolCall = null);

/// <summary>Native AOT JSON serialization context (no reflection) for the <c>Ziarno.Agents</c> DTO types.</summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [
        typeof(JsonStringEnumConverter<AgentRunStatus>),
        typeof(JsonStringEnumConverter<AgentRunStepKind>),
        typeof(JsonStringEnumConverter<AgentRunLimitReason>),
        typeof(JsonStringEnumConverter<AgentRunApprovalOutcome>),
        typeof(JsonStringEnumConverter<ToolWriteMode>),
        typeof(JsonStringEnumConverter<UntrustedDataWritePolicy>),
        typeof(JsonStringEnumConverter<GuardFailureMode>),
        typeof(JsonStringEnumConverter<InjectionResponse>),
    ])]
[JsonSerializable(typeof(AgentRunStatePayload))]
[JsonSerializable(typeof(AgentRunPersistedConfiguration))]
[JsonSerializable(typeof(AgentRunActiveToolCall))]
[JsonSerializable(typeof(AiActivityOwner))]
[JsonSerializable(typeof(AgentRunGuardState))]
[JsonSerializable(typeof(AgentRunMessageSnapshot))]
[JsonSerializable(typeof(AgentRunToolCallSnapshot))]
[JsonSerializable(typeof(AgentRunToolResultSnapshot))]
[JsonSerializable(typeof(AgentRunApproval))]
[JsonSerializable(typeof(AgentRunStepRecord))]
[JsonSerializable(typeof(AgentRunRecord))]
[JsonSerializable(typeof(AgentRunLimits))]
[JsonSerializable(typeof(AgentRunCreateRequest))]
[JsonSerializable(typeof(AgentRunCreateResult))]
[JsonSerializable(typeof(AgentRunLease))]
[JsonSerializable(typeof(AgentRunCheckpoint))]
[JsonSerializable(typeof(AgentRunApprovalDecision))]
[JsonSerializable(typeof(AgentRunApprovalResult))]
[JsonSerializable(typeof(AgentRunExecutionResult))]
[JsonSerializable(typeof(List<AgentRunMessageSnapshot>))]
[JsonSerializable(typeof(List<AgentRunToolCallSnapshot>))]
[JsonSerializable(typeof(List<AgentRunStepRecord>))]
[JsonSerializable(typeof(List<AgentRunRecord>))]
public sealed partial class AgentRunJson : JsonSerializerContext;

[Experimental(ZiarnoDiagnostics.DurableRuns)]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentRunToolJournalOutcome))]
internal sealed partial class AgentRunInternalJson : JsonSerializerContext;

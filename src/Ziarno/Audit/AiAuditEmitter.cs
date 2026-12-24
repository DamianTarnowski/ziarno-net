using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Ziarno.Agents;
using Ziarno.Budgets;
using Ziarno.Tools;

namespace Ziarno.Audit;

internal sealed partial class AiAuditEmitter(IEnumerable<IAiAuditSink> sinks, ILogger<AiAuditEmitter> logger)
{
    private readonly IAiAuditSink[] _sinks = [.. sinks];
    internal bool Enabled => _sinks.Length > 0;
    internal IDisposable UseRun(AgentRunRecord run) =>
        AiAuditAmbient<RunIdentity>.Use(new(run.Tenant, run.User, run.Scope, run.RunId, run.Version, PersistedOrigin(run)?.ObjectId));

    internal async ValueTask BudgetPolicyAsync(AiAuditContext context, string task, LiteLlmBudgetDecision decision, bool afterGateway)
    {
        var type = decision switch
        {
            LiteLlmBudgetDecision.Warn => "budget.warning",
            LiteLlmBudgetDecision.Local => "budget.local",
            _ => "budget.exceeded",
        };
        await PublishAsync(type, DateTimeOffset.UtcNow,
            new Origin(context.Tenant, context.User, context.Scope, AiOperationScope.Current?.Id, null, context.ObjectId, context),
            w =>
            {
                Label(w, "task", task);
                w.WriteString("outcome", decision.ToString());
                w.WriteString("code", decision switch
                {
                    LiteLlmBudgetDecision.Warn => "BudgetWarning",
                    LiteLlmBudgetDecision.Local => "LocalAfterBudget",
                    _ => "BudgetExceeded",
                });
                w.WriteBoolean("after_gateway_denial", afterGateway);
            }).ConfigureAwait(false);
    }

    internal async ValueTask BudgetKeyWarningAsync(AiAuditContext context, string alias, string dataClass, decimal spend, decimal limit)
    {
        await PublishAsync("budget.warning", DateTimeOffset.UtcNow,
            new Origin(context.Tenant, context.User, context.Scope, AiOperationScope.Current?.Id, null, context.ObjectId, context),
            w =>
            {
                w.WriteConstant("outcome", "warning");
                w.WriteString("code", "GatewayKeyNearLimit");
                Model(w, alias, null, dataClass, null, null);
                w.WriteNumber("spent", spend);
                w.WriteNumber("limit", limit);
                w.WriteString("currency", "USD");
            }).ConfigureAwait(false);
    }

    internal async ValueTask ModelAsync(LlmUsageRecord record, BudgetSubject? subject)
    {
        if (!Enabled) return;
        var scope = subject is not null && (subject.Tenant, subject.User) == (record.Tenant, record.User) ? subject.Scope : null;
        var run = AiAuditAmbient<RunIdentity>.Current;
        if (run is not null && record.Tenant is not null && ((run.Tenant, run.User) != (record.Tenant, record.User)
            || scope is not null && run.Scope != scope))
            run = null;
        var context = AiAuditContext.Current;
        var tenant = record.Tenant ?? run?.Tenant ?? context?.Tenant;
        var user = record.Tenant is not null ? record.User : run is not null ? run.User : context?.User;
        scope ??= run is not null ? run.Scope : context is not null && (context.Tenant, context.User) == (tenant, user) ? context.Scope : null;
        var origin = new Origin(tenant, user, scope, record.AiOperation?.Id ?? run?.RunId, run?.RunId,
            run?.ObjectId, AiAuditContext.For(tenant, user, scope));
        var declaredClass = origin.Context?.ObjectId is { } observedObject && run?.ObjectId is { } runObject && observedObject != runObject
            ? null : origin.Context?.DataClass;
        // When the attempts have different data classes, the application's label does not describe what was actually sent.
        var dataClass = record.LiteLlmCalls is { Count: > 0 } observed
            && observed.Any(attempt => !string.IsNullOrWhiteSpace(attempt.DataClass))
            ? LlmUsageRecord.CommonDataClass(observed) : declaredClass;
        var filtered = record.AuditContentFiltered || record.Error == LlmErrorKind.ContentFiltered;
        var publishKnowledge = record.LiteLlmCalls?.Any(HasPublishedSources) == true;
        var call = await PublishAsync("ai.call", record.Timestamp, origin, w =>
        {
            w.WriteConstant("outcome", filtered ? "content_blocked" : record.Success ? "success" : "error");
            Label(w, "task", record.Task);
            Label(w, "operation", record.Operation);
            Label(w, "provider", record.Provider);
            Label(w, "provider_model", Identifier(record.ProviderModelId));
            Label(w, "code", record.Error?.ToString());
            Model(w, record.Model, record.LiteLlmCalls?.LastOrDefault(c => c.StatusCode is >= 200 and < 300
                && !c.OutcomeUnknown)?.PinnedModelRevision, dataClass, record.InputTokens, record.OutputTokens);
            Number(w, "duration_ms", (long)record.Duration.TotalMilliseconds);
            Number(w, "http_attempts", record.ModelTransportAttempts);
            Number(w, "run_version", run?.Version);
            w.WriteString("token_source", record.TokenSource.ToString());
            if (record.Cost is { } cost) w.WriteNumber("cost", cost);
            Label(w, "currency", record.Currency);
            if (record.LiteLlmCalls is { Count: > 0 } calls)
            {
                w.WriteStartArray("attempts");
                foreach (var attempt in calls)
                {
                    w.WriteStartObject();
                    Label(w, "client_attempt_id", attempt.ClientAttemptId);
                    Label(w, "gateway_call_id", Identifier(attempt.CallId));
                    Label(w, "deployment", Identifier(attempt.DeploymentId));
                    Label(w, "data_class", attempt.DataClass);
                    if (attempt.StatusCode is >= 100 and < 600) Number(w, "http_status", attempt.StatusCode);
                    w.WriteBoolean("outcome_unknown", attempt.OutcomeUnknown);
                    if (HasPublishedSources(attempt))
                    {
                        w.WriteStartArray("published_sources");
                        foreach (var source in attempt.PublishedKnowledge!.Sources)
                        {
                            w.WriteStartObject();
                            w.WriteString("document", source.Document);
                            w.WriteString("version", source.PublishedVersion);
                            w.WriteString("indexed_revision", source.IndexedRevision!.Value);
                            w.WriteString("sha256", source.Sha256.ToLowerInvariant());
                            Number(w, "page", source.Page);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
        }, requireDelivery: publishKnowledge).ConfigureAwait(false);

        if (record.LiteLlmCalls is { } accepted)
            foreach (var attempt in accepted.Where(HasPublishedSources))
                attempt.PublishedKnowledge!.Confirm();

        if (record.Error is LlmErrorKind.BudgetExceeded or LlmErrorKind.RateLimited)
        {
            await PublishAsync(record.Error == LlmErrorKind.BudgetExceeded ? "budget.exceeded" : "limit.exceeded",
                record.Timestamp, origin, w =>
                {
                    w.WriteConstant("outcome", "denied");
                    w.WriteString("code", record.Error.Value.ToString());
                    w.WriteString("call_event_id", call);
                    Label(w, "provider", record.Provider);
                }).ConfigureAwait(false);
        }
        if (filtered)
        {
            await PublishAsync("guardrail.triggered", record.Timestamp, origin, w =>
            {
                w.WriteConstant("outcome", "content_blocked");
                w.WriteString("filter", record.AuditGuardrail is not null ? "litellm" : "model");
                w.WriteString("rule", Value(record.AuditGuardrail) ?? "content_filter");
                Label(w, "phase", record.AuditGuardrailPhase);
                w.WriteString("call_event_id", call);
            }).ConfigureAwait(false);
        }
    }

    internal async ValueTask RunAsync(AgentRunRecord run)
    {
        var origin = ForRun(run, run.User) with { Context = null };
        await PublishAsync("agent.run", run.UpdatedAtUtc, origin, w =>
        {
            Label(w, "agent", run.TaskName);
            w.WriteNumber("run_version", run.Version);
            Label(w, "request_ref", run.RunId);
            if (run.LiteLlmRevision is { } pin) Label(w, "model_revision", pin.ModelRevision);
            w.WriteStartArray("steps");
            foreach (var step in run.Steps)
            {
                w.WriteStartObject();
                w.WriteNumber("number", step.Sequence);
                w.WriteString("kind", step.Kind.ToString());
                w.WriteString("time", step.TimestampUtc);
                w.WriteConstant("performed_by", step.ModelAlias is not null ? "model" : "code");
                if (step.ModelAlias is { } alias)
                    Model(w, alias, null, null, step.InputTokens, step.OutputTokens);
                w.WriteStartArray("tools");
                if (AiAuditContext.IsLabel(step.ToolName))
                {
                    w.WriteStartObject();
                    Label(w, "name", step.ToolName);
                    Label(w, "call_id", step.CallId);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("sources");
            foreach (var source in PersistedOrigin(run)?.Sources ?? [])
            {
                w.WriteStartObject();
                w.WriteString("document", source.Document);
                Number(w, "page", source.Page);
                w.WriteString("sha256", source.Sha256.ToLowerInvariant());
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("filters");
            if (run.GuardState?.InjectionDetected == true) w.WriteStringValue("prompt-injection");
            if (run.GuardState?.GuardFailed == true) w.WriteStringValue("guard-unavailable");
            w.WriteEndArray();
            w.WriteStartObject("result");
            w.WriteString("status", run.Status.ToString());
            w.WriteNumber("steps_completed", run.StepsCompleted);
            Label(w, "code", run.IsTerminal && run.LimitReason != AgentRunLimitReason.None ? run.LimitReason.ToString() : null);
            w.WriteEndObject();
        }).ConfigureAwait(false);
        if (run.LimitReason == AgentRunLimitReason.ContextVerificationFailed)
        {
            await PublishAsync("application.access.denied", run.UpdatedAtUtc, origin, w =>
            {
                w.WriteConstant("outcome", "denied");
                w.WriteString("operation", run.TaskName);
                w.WriteString("code", "agent_step_authorization");
                w.WriteNumber("run_version", run.Version);
            }).ConfigureAwait(false);
        }
        if (run.Status == AgentRunStatus.LimitExceeded)
        {
            await PublishAsync("limit.exceeded", run.UpdatedAtUtc, origin, w =>
            {
                w.WriteConstant("outcome", "denied");
                w.WriteString("code", run.LimitReason.ToString());
                w.WriteNumber("run_version", run.Version);
            }).ConfigureAwait(false);
        }
    }

    internal ValueTask<Guid> AgentAccessDeniedAsync(AgentRunAuthorizationRequest request) =>
        PublishAsync("application.access.denied", DateTimeOffset.UtcNow,
            new(request.Tenant, request.User, request.Scope, null, request.RunId, null, null), w =>
            {
                w.WriteConstant("outcome", "denied");
                w.WriteString("operation", request.Kind.ToString());
                w.WriteString("code", "agent_run_authorization");
            });

    internal async ValueTask ApprovalAsync(AgentRunRecord run, AgentRunApproval approval)
    {
        if (approval.Approved is not { } approved || approval.ResolvedAtUtc is not { } time) return;
        await PublishAsync(approved ? "approval.granted" : "approval.rejected", time, ForRun(run, approval.ResolvedByUser), w =>
        {
            w.WriteConstant("outcome", approved ? "approved" : "rejected");
            Label(w, "approval_id", approval.ApprovalId);
            Label(w, "call_id", approval.CallId);
            Label(w, "tool", approval.ToolName);
        }).ConfigureAwait(false);
    }

    internal IToolAuditSink WrapTool(IToolAuditSink? existing, AgentRunRecord run, AgentRunToolCallSnapshot call,
        string? executionId, Toolbox toolbox) =>
        new ToolSink(this, existing, run, call, executionId, toolbox.OnInjection, toolbox.GuardFailure);

    private sealed class ToolSink(AiAuditEmitter events, IToolAuditSink? existing, AgentRunRecord run,
        AgentRunToolCallSnapshot call, string? executionId, InjectionResponse onInjection, GuardFailureMode guardFailure) : IToolAuditSink
    {
        public async ValueTask RecordAsync(ToolAuditRecord record, CancellationToken cancellationToken)
        {
            var origin = ForRun(run, run.User);
            var auditId = await events.PublishAsync("agent.tool.called", record.Timestamp, origin, w =>
            {
                w.WriteConstant("outcome", record.AuditInvocationStarted is false ? "denied_before_call"
                    : record.Success ? "call_completed" : "failed_after_start");
                Label(w, "tool", record.Tool);
                Label(w, "call_id", call.CallId);
                Label(w, "execution_id", executionId);
                w.WriteNumber("run_version", run.Version);
                w.WriteBoolean("write_tool", record.Writes);
                if (record.AuditJournaled) w.WriteBoolean("tool_journal", true);
                if (record.Writes && record.AuditInvocationStarted is not false && !record.Success)
                    w.WriteBoolean("outcome_unknown", true);
                Number(w, "duration_ms", (long)record.Duration.TotalMilliseconds);
            }).ConfigureAwait(false);
            if (record.InjectionDetected || record.GuardFailed)
            {
                await events.PublishAsync("guardrail.triggered", record.Timestamp, origin, w =>
                {
                    w.WriteConstant("outcome", record.GuardFailed ? "not_checked" : "detected");
                    w.WriteString("filter", "prompt-injection");
                    w.WriteString("rule", "toolbox");
                    w.WriteString("action", record.GuardFailed ? guardFailure.ToString() : onInjection.ToString());
                    w.WriteString("call_event_id", auditId);
                    Label(w, "tool", record.Tool);
                    Label(w, "call_id", call.CallId);
                    if (record.InjectionThreshold is { } threshold && double.IsFinite(threshold)) w.WriteNumber("threshold", threshold);
                }).ConfigureAwait(false);
            }
            if (existing is not null) await existing.RecordAsync(record, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool HasPublishedSources(LiteLlmCall attempt) => !attempt.OutcomeUnknown
        && attempt.StatusCode is >= 200 and < 300 && Identifier(attempt.CallId) is not null
        && attempt.PublishedKnowledge is { } proof && proof.IsCurrent();

    private async ValueTask<Guid> PublishAsync(string type, DateTimeOffset time, Origin origin,
        Action<AuditJsonWriter> detail, bool requireDelivery = false)
    {
        var audit = CreateEvent(type, time, origin, detail);
        foreach (var sink in _sinks)
        {
            try { await sink.RecordAsync(audit, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                LogDeliveryFailed(logger, type, audit.Id, error.GetType().Name);
                if (requireDelivery)
                    throw new LlmException(LlmErrorKind.Unavailable, "The audit of published knowledge use was not saved.")
                    { ChatRecovery = ChatRecoveryMode.Stop };
            }
        }
        return audit.Id;
    }

    internal static AiAuditEvent CreateEvent(string type, DateTimeOffset time, Origin origin, Action<AuditJsonWriter> detail,
        Guid? eventId = null)
    {
        var id = eventId ?? Guid.CreateVersion7();
        var tenant = Value(origin.Tenant);
        var scope = tenant is not null ? Value(origin.Scope) : null;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            var json = new AuditJsonWriter(writer);
            json.WriteStartObject();
            json.WriteString("id", id);
            json.WriteNumber("schema_version", json.SchemaVersion);
            json.WriteString("time", time.ToUniversalTime());
            json.WriteString("type", type);
            Label(json, "tenant", tenant);
            Label(json, "user", origin.User);
            Label(json, "scope", scope);
            Label(json, "run", origin.RunId);
            Label(json, "role", origin.Context?.Role);
            Label(json, "address", origin.Context?.SourceAddress);
            Label(json, "object", origin.ObjectId ?? origin.Context?.ObjectId);
            json.WriteString("correlation", Value(origin.Correlation) ?? Value(origin.RunId) ?? id.ToString("N"));
            detail(json);
            json.WriteEndObject();
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return new AiAuditEvent(id, type, time.ToUniversalTime(), tenant, scope, document.RootElement.Clone());
    }

    private static void Model(AuditJsonWriter json, string alias, string? revision, string? dataClass, long? input, long? output)
    {
        json.WriteStartObject("model");
        Label(json, "alias", alias);
        Label(json, "model_revision", revision);
        Label(json, "data_class", dataClass);
        Number(json, "input_tokens", input);
        Number(json, "output_tokens", output);
        json.WriteEndObject();
    }

    private static void Label(AuditJsonWriter json, string name, string? value)
    {
        if (AiAuditContext.IsLabel(value)) json.WriteString(name, value);
    }

    private static string? Value(string? value) => AiAuditContext.IsLabel(value) ? value : null;

    private static string? Identifier(string? value) => value is { Length: > 0 and <= 256 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/') ? value : null;

    private static void Number(AuditJsonWriter json, string name, long? value)
    {
        if (value is >= 0) json.WriteNumber(name, value.Value);
    }

    private static Origin ForRun(AgentRunRecord run, string? user) => new(run.Tenant, user, run.Scope, run.RunId, run.RunId,
        PersistedOrigin(run)?.ObjectId, AiAuditContext.For(run.Tenant, user, run.Scope));

    private static AiAuditRunOrigin? PersistedOrigin(AgentRunRecord run) => run.Anonymized ? null : run.AuditOrigin;

    internal sealed record Origin(string? Tenant, string? User, string? Scope, string? Correlation, string? RunId,
        string? ObjectId, AiAuditContext? Context);
    private sealed record RunIdentity(string Tenant, string? User, string? Scope, string RunId, int Version, string? ObjectId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Writing AI event {Type} ({Id}) failed. Error kind: {Kind}.")]
    private static partial void LogDeliveryFailed(ILogger target, string type, Guid id, string kind);
}

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Ziarno.Budgets;

namespace Ziarno.Audit;

/// <summary>A measure computed from the metadata of AI activity in one case (the audit scope).</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public enum AiAnomalyMetric
{
    AgentRuns,
    ToolCalls,
    FilterTriggers,
    InvalidSchemaRate,
    MissingSourceRate,
    InterruptedRate,
}

/// <summary>Threshold and minimum sample count for one time window. Rates are expressed as fractions from 0 to 1.</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiAnomalyRule(string Id, AiAnomalyMetric Metric, TimeSpan Window,
    double Threshold, int MinimumSamples = 1, string? Agent = null, string? Tool = null);

/// <summary>A computed anomaly and an event whose identifier is constant within the rule window.</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiAnomalySignal(AiAnomalyRule Rule, long Count, long Samples, DateTimeOffset WindowStart,
    DateTimeOffset WindowEnd, Guid EventId, bool Inserted);

public sealed partial class AiAuditEvent
{
    /// <summary>Records a missing source or a schema mismatch without storing the model output.</summary>
    public static AiAuditEvent OutputRejected(AiAuditContext origin, AiAnomalyMetric reason)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var code = reason switch
        {
            AiAnomalyMetric.InvalidSchemaRate => "invalid_schema",
            AiAnomalyMetric.MissingSourceRate => "missing_source",
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
        using var bind = origin.Use();
        var context = AiAuditContext.Current!;
        if (context.Scope is null || LlmBudget.Subject is not { } payer
            || (payer.Tenant,payer.User,payer.Scope)!=(context.Tenant,context.User,context.Scope)
            || AiOperationScope.CurrentTenant != context.Tenant || AiOperationScope.Current is not { } operation)
            throw new InvalidOperationException("Output evaluation requires a verified operation in the same case (scope).");
        return AiAuditEmitter.CreateEvent("guardrail.triggered", DateTimeOffset.UtcNow,
            new(context.Tenant, context.User, context.Scope, operation.Id, null, context.ObjectId, context), w =>
            {
                w.WriteConstant("outcome", "rejected");
                w.WriteString("code", code);
                w.WriteString("rule", code);
                w.WriteString("filter", "output_validation");
                w.WriteString("phase", "post_call");
            });
    }

    /// <summary>An event with the computed count, sample size and threshold. It is published by the journal observer.</summary>
    public static AiAuditEvent Anomaly(AiAuditContext origin, AiAnomalySignal signal, DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(signal);
        var rule = signal.Rule;
        ArgumentNullException.ThrowIfNull(rule);
        var rate = rule.Metric is AiAnomalyMetric.InvalidSchemaRate or AiAnomalyMetric.MissingSourceRate or AiAnomalyMetric.InterruptedRate;
        if (!IsLabel(rule.Id,64) || !Enum.IsDefined(rule.Metric) || signal.EventId==Guid.Empty
            || rule.MinimumSamples<1 || signal.Samples<rule.MinimumSamples || signal.Count<1 || signal.Count>signal.Samples
            || signal.WindowStart>=signal.WindowEnd || signal.WindowEnd-signal.WindowStart!=rule.Window
            || observedAt<signal.WindowStart || observedAt>signal.WindowEnd || !double.IsFinite(rule.Threshold) || rule.Threshold<0
            || (rate ? (double)signal.Count/signal.Samples : signal.Count)<=rule.Threshold
            || rule.Agent is not null && !AiAuditContext.IsLabel(rule.Agent)
            || rule.Tool is not null && (!AiAuditContext.IsLabel(rule.Tool) || rule.Metric!=AiAnomalyMetric.ToolCalls))
            throw new ArgumentException("Invalid anomaly counts, identifier or window.",nameof(signal));
        using var bind = origin.Use();
        var context = AiAuditContext.Current!;
        if (context.Scope is null) throw new ArgumentException("An anomaly requires a case (scope).",nameof(origin));
        return AiAuditEmitter.CreateEvent("ai.anomaly", observedAt,
            new(context.Tenant,context.User,context.Scope,signal.EventId.ToString("N"),null,context.ObjectId,context), w =>
            {
                w.WriteConstant("outcome", "threshold_exceeded");
                w.WriteString("rule",rule.Id);
                w.WriteString("code",JsonNamingPolicy.SnakeCaseLower.ConvertName(rule.Metric.ToString()));
                if (rule.Agent is not null) w.WriteString("agent",rule.Agent);
                if (rule.Tool is not null) w.WriteString("tool",rule.Tool);
                w.WriteNumber("threshold",rule.Threshold);
                w.WriteNumber("count",signal.Count);
                w.WriteNumber("samples",signal.Samples);
                w.WriteString("window_start",signal.WindowStart.ToUniversalTime());
                w.WriteString("window_end",signal.WindowEnd.ToUniversalTime());
            }, signal.EventId);
    }
}

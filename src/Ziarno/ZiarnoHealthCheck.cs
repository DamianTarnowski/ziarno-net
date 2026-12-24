using System.Globalization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Ziarno;

/// <summary>Source of model states from outside the chat catalog (for example decision models), for the health check and dashboards.</summary>
public interface IModelStatusSource
{
    /// <summary>Model group in the report (for example "decisions"): the prefix of names in the health check data.</summary>
    string StatusGroup { get; }

    /// <summary>Model states according to the circuit breaker.</summary>
    IReadOnlyList<ModelStatus> Statuses();
}

/// <summary>
/// Health check based on model states from the circuit breaker: Healthy when all models work; Degraded when some model is failing,
/// skipped or not configured (missing provider credentials) but every task still has a working model; the status from the registration
/// (also Degraded by default) when a task has no working model. An outage of an LLM provider is not a failure of the application
/// instance: Unhealthy (503) can make the hosting platform replace healthy instances, so set it deliberately at registration. Report
/// data: models with a problem (state, kind of the last error, skipped until when) and tasks without a model, without error texts.
/// </summary>
public sealed class ZiarnoHealthCheck(IZiarno ai, IOptions<ZiarnoOptions> options, IEnumerable<IModelStatusSource> sources) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var chat = ai.ModelStatuses();
        var states = chat.ToDictionary(s => s.Model, s => s.State, StringComparer.OrdinalIgnoreCase);
        var data = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var status in chat.Concat(sources.SelectMany(s => s.Statuses().Select(x => x with { Model = $"{s.StatusGroup}:{x.Model}" }))))
        {
            if (status.State != ModelState.Healthy)
            {
                data[status.Model] = Describe(status);
            }
        }

        // Relaxed mode with violations does not change the state (it is a decision of the environment), but it must not go unnoticed.
        var compliance = ai.Compliance;
        var complianceNote = compliance.Violations.Count > 0 ? " " + compliance.Summary + "." : "";
        if (complianceNote.Length > 0)
        {
            data["compliance"] = compliance.Summary + ": " + string.Join("; ", compliance.Violations.Select(v => $"{v.Path} → {v.Model}"));
        }

        // A task without a working model: all models of the route are skipped or have no credentials (without a fallback, a skipped model
        // is still called, but since the circuit breaker opened, the task in practice does not answer).
        var dead = options.Value.Tasks.Keys
            .Where(task => ai.Route(task).Candidates.All(c => states.TryGetValue(c.ModelAlias, out var state)
                && state is ModelState.Skipped or ModelState.NotConfigured))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (dead.Count > 0)
        {
            data["tasks without a model"] = string.Join(", ", dead);
            return Task.FromResult(new HealthCheckResult(context.Registration.FailureStatus,
                $"Tasks without a working model: {string.Join(", ", dead)}.{complianceNote}", data: data));
        }

        var problems = data.Count - (complianceNote.Length > 0 ? 1 : 0);
        return Task.FromResult(problems == 0
            ? HealthCheckResult.Healthy("Models are working." + complianceNote, data: data)
            : HealthCheckResult.Degraded($"Models with a problem: {problems} (every task has a working model).{complianceNote}", data: data));
    }

    private static string Describe(ModelStatus status) => status switch
    {
        { State: ModelState.NotConfigured } => "not configured (missing provider credentials)",
        { State: ModelState.Skipped, SkippedUntil: { } until } =>
            string.Create(CultureInfo.InvariantCulture, $"skipped until {until:HH:mm:ss} UTC ({status.LastErrorKind}, consecutive failures: {status.ConsecutiveFailures})"),
        _ => string.Create(CultureInfo.InvariantCulture, $"failing ({status.LastErrorKind}, consecutive failures: {status.ConsecutiveFailures})"),
    };
}

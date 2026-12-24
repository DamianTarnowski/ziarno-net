using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Agents;

/// <summary>
/// Thread-safe in-process store of agent runs: the reference implementation of <see cref="IAgentRunStore"/>
/// with full control of leases, fencing tokens, human-in-the-loop approvals and personal data anonymization.
/// </summary>
[Experimental(ZiarnoDiagnostics.DurableRuns)]
public sealed class InMemoryAgentRunStore : IAgentRunStore
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<(string Tenant, string RunId), AgentRunRecord> _runs = new();
    private readonly Dictionary<(string Tenant, string IdempotencyKey), string> _idempotency = new();

    public InMemoryAgentRunStore(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<AgentRunCreateResult> CreateOrGetAsync(AgentRunCreateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        AgentRunValidation.ValidateId(request.RunId, nameof(request.RunId));
        AgentRunValidation.ValidateId(request.Tenant, nameof(request.Tenant));
        AgentRunValidation.ValidateOptionalId(request.User, nameof(request.User));
        AgentRunValidation.ValidateOptionalId(request.Scope, nameof(request.Scope));
        AgentRunValidation.ValidateOptionalId(request.IdempotencyKey, nameof(request.IdempotencyKey));
        AgentRunValidation.ValidateId(request.RequestFingerprint, nameof(request.RequestFingerprint));
        AgentRunValidation.ValidateId(request.TaskName, nameof(request.TaskName));

        lock (_gate)
        {
            if (request.IdempotencyKey is not null
                && _idempotency.TryGetValue((request.Tenant, request.IdempotencyKey), out var existingId)
                && _runs.TryGetValue((request.Tenant, existingId), out var existing))
            {
                var conflict = !string.Equals(existing.RequestFingerprint, request.RequestFingerprint, StringComparison.Ordinal);
                return Task.FromResult(new AgentRunCreateResult(Clone(existing), CreatedNew: false, FingerprintConflict: conflict));
            }

            if (_runs.TryGetValue((request.Tenant, request.RunId), out var byId))
            {
                var conflict = !string.Equals(byId.RequestFingerprint, request.RequestFingerprint, StringComparison.Ordinal);
                return Task.FromResult(new AgentRunCreateResult(Clone(byId), CreatedNew: false, FingerprintConflict: conflict));
            }

            var now = _time.GetUtcNow().ToUniversalTime();
            var limits = request.Limits ?? new AgentRunLimits();
            var created = new AgentRunRecord
            {
                RunId = request.RunId,
                Tenant = request.Tenant,
                User = request.User,
                Scope = request.Scope,
                IdempotencyKey = request.IdempotencyKey,
                RequestFingerprint = request.RequestFingerprint,
                TaskName = request.TaskName,
                WriteMode = request.WriteMode,
                Limits = limits,
                ActivityOwner = request.ActivityOwner,
                WritePolicyVersion = request.WritePolicyVersion,
                RequiresWritePolicyVerifier = request.RequiresWritePolicyVerifier,
                UntrustedInputExemptTools = request.UntrustedInputExemptTools is { } exempt ? [.. exempt] : null,
                ToolProtection = request.ToolProtection,
                AuditOrigin = request.AuditOrigin,
                FailOnToolException = request.FailOnToolException,
                Status = AgentRunStatus.Running,
                LimitReason = AgentRunLimitReason.None,
                Version = 1,
                StepsCompleted = 0,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
                DeadlineUtc = request.DeadlineUtc.ToUniversalTime(),
                InitialUntrustedInput = request.InitialUntrustedInput,
                HasUntrustedToolData = false,
                ActiveToolCall = null,
                Messages = [.. request.InitialMessages.Select(Freeze)],
                Steps = [],
                PendingToolCalls = [],
            };

            _runs[(request.Tenant, request.RunId)] = created;
            if (request.IdempotencyKey is not null)
            {
                _idempotency[(request.Tenant, request.IdempotencyKey)] = request.RunId;
            }

            return Task.FromResult(new AgentRunCreateResult(Clone(created), CreatedNew: true, FingerprintConflict: false));
        }
    }

    public Task<AgentRunRecord?> GetAsync(string tenant, string runId, CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        AgentRunValidation.ValidateId(runId, nameof(runId));
        lock (_gate)
        {
            return Task.FromResult(_runs.TryGetValue((tenant, runId), out var run) ? Clone(run) : null);
        }
    }

    public Task<AgentRunLease?> TryAcquireLeaseAsync(
        string tenant, string runId, string leaseOwner, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        AgentRunValidation.ValidateId(runId, nameof(runId));
        AgentRunValidation.ValidateId(leaseOwner, nameof(leaseOwner));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        lock (_gate)
        {
            if (!_runs.TryGetValue((tenant, runId), out var run) || run.IsTerminal)
            {
                return Task.FromResult<AgentRunLease?>(null);
            }

            var now = _time.GetUtcNow().ToUniversalTime();
            if (run.Status == AgentRunStatus.WaitingForApproval
                && (run.PendingApproval is null || now <= run.PendingApproval.ExpiresAtUtc)
                && now <= run.DeadlineUtc)
            {
                return Task.FromResult<AgentRunLease?>(null);
            }

            if (run.LeaseUntilUtc is { } activeUntil && activeUntil > now)
            {
                return Task.FromResult<AgentRunLease?>(null);
            }

            var fence = Guid.NewGuid();
            var expires = now + leaseDuration;
            var updated = run with
            {
                Version = run.Version + 1,
                LeaseOwner = leaseOwner,
                LeaseUntilUtc = expires,
                LeaseFence = fence,
                UpdatedAtUtc = now,
            };
            _runs[(tenant, runId)] = updated;
            return Task.FromResult<AgentRunLease?>(new AgentRunLease(runId, leaseOwner, fence, updated.Version, expires, Clone(updated)));
        }
    }

    public Task<DateTimeOffset?> TryRenewLeaseAsync(
        string tenant, string runId, Guid leaseFence, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        AgentRunValidation.ValidateId(runId, nameof(runId));
        if (leaseFence == Guid.Empty)
        {
            throw new ArgumentException("LeaseFence must not be empty.", nameof(leaseFence));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        lock (_gate)
        {
            if (!_runs.TryGetValue((tenant, runId), out var run)
                || run.Status != AgentRunStatus.Running
                || run.LeaseFence != leaseFence)
            {
                return Task.FromResult<DateTimeOffset?>(null);
            }

            var now = _time.GetUtcNow().ToUniversalTime();
            var expires = now + leaseDuration;
            _runs[(tenant, runId)] = run with
            {
                LeaseUntilUtc = expires,
                UpdatedAtUtc = now,
            };
            return Task.FromResult<DateTimeOffset?>(expires);
        }
    }

    public Task<AgentRunRecord?> MarkToolCallStartedAsync(
        string tenant,
        string runId,
        int expectedVersion,
        Guid leaseFence,
        AgentRunActiveToolCall activeToolCall,
        DateTimeOffset? extendLeaseUntilUtc = null,
        CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        AgentRunValidation.ValidateId(runId, nameof(runId));
        ArgumentNullException.ThrowIfNull(activeToolCall);
        if (leaseFence == Guid.Empty)
        {
            throw new ArgumentException("LeaseFence must not be empty.", nameof(leaseFence));
        }

        lock (_gate)
        {
            if (!_runs.TryGetValue((tenant, runId), out var run)
                || run.Status != AgentRunStatus.Running
                || run.Version != expectedVersion
                || run.LeaseFence != leaseFence)
            {
                return Task.FromResult<AgentRunRecord?>(null);
            }

            var now = _time.GetUtcNow().ToUniversalTime();
            var updated = run with
            {
                Version = run.Version + 1,
                UpdatedAtUtc = now,
                LeaseUntilUtc = Later(run.LeaseUntilUtc, extendLeaseUntilUtc),
                ActiveToolCall = activeToolCall,
            };
            _runs[(tenant, runId)] = updated;
            return Task.FromResult<AgentRunRecord?>(Clone(updated));
        }
    }

    public Task<AgentRunRecord?> AppendCheckpointAsync(
        string tenant, string runId, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        AgentRunValidation.ValidateId(runId, nameof(runId));
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.LeaseFence == Guid.Empty)
        {
            throw new ArgumentException("LeaseFence must not be empty.", nameof(checkpoint));
        }

        lock (_gate)
        {
            if (!_runs.TryGetValue((tenant, runId), out var run))
            {
                return Task.FromResult<AgentRunRecord?>(null);
            }

            if (run.Version != checkpoint.ExpectedVersion || run.LeaseFence != checkpoint.LeaseFence)
            {
                return Task.FromResult<AgentRunRecord?>(null);
            }

            if (run.LiteLlmRevision is not null && checkpoint.LiteLlmRevision is { } pin && pin != run.LiteLlmRevision)
                throw new InvalidOperationException("A checkpoint cannot change the LiteLLM revision of a run in progress.");

            var now = _time.GetUtcNow().ToUniversalTime();
            var messages = new List<AgentRunMessageSnapshot>(run.Messages.Count + checkpoint.AppendMessages.Count);
            messages.AddRange(run.Messages);
            messages.AddRange(checkpoint.AppendMessages.Select(Freeze));

            var steps = new List<AgentRunStepRecord>(run.Steps.Count + 1);
            steps.AddRange(run.Steps);
            steps.Add(checkpoint.Step with { Sequence = run.Steps.Count + 1, TimestampUtc = checkpoint.Step.TimestampUtc.ToUniversalTime() });

            var clearLease = checkpoint.NewStatus is not AgentRunStatus.Running;
            var updated = run with
            {
                Status = checkpoint.NewStatus,
                LimitReason = checkpoint.LimitReason,
                Version = run.Version + 1,
                StepsCompleted = checkpoint.StepsCompleted,
                TotalCost = checkpoint.TotalCost,
                Currency = checkpoint.Currency,
                TotalInputTokens = checkpoint.TotalInputTokens,
                TotalOutputTokens = checkpoint.TotalOutputTokens,
                UpdatedAtUtc = now,
                LeaseOwner = clearLease ? null : run.LeaseOwner,
                LeaseUntilUtc = clearLease ? null : Later(run.LeaseUntilUtc, checkpoint.ExtendLeaseUntilUtc),
                LeaseFence = clearLease ? Guid.Empty : run.LeaseFence,
                HasUntrustedToolData = run.HasUntrustedToolData || checkpoint.HasUntrustedToolData,
                GuardState = AgentRunGuardState.Merge(run.GuardState, checkpoint.GuardState),
                LiteLlmRevision = run.LiteLlmRevision ?? checkpoint.LiteLlmRevision,
                ActiveToolCall = null,
                FinalText = checkpoint.FinalText ?? run.FinalText,
                ErrorCode = checkpoint.ErrorCode ?? run.ErrorCode,
                ErrorMessage = checkpoint.ErrorMessage ?? run.ErrorMessage,
                PendingApproval = checkpoint.PendingApproval,
                PendingToolCalls = [.. checkpoint.PendingToolCalls],
                Messages = messages,
                Steps = steps,
            };

            _runs[(tenant, runId)] = updated;
            return Task.FromResult<AgentRunRecord?>(Clone(updated));
        }
    }

    /// <summary>The time was computed before the saving, and a renewal may have extended the lease in the meantime.</summary>
    private static DateTimeOffset? Later(DateTimeOffset? current, DateTimeOffset? requested) =>
        requested is { } until && !(current > until) ? until.ToUniversalTime() : current;

    public Task ReleaseLeaseAsync(string tenant, string runId, Guid leaseFence, CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        AgentRunValidation.ValidateId(runId, nameof(runId));
        if (leaseFence == Guid.Empty)
        {
            return Task.CompletedTask;
        }

        lock (_gate)
        {
            if (_runs.TryGetValue((tenant, runId), out var run) && run.LeaseFence == leaseFence)
            {
                _runs[(tenant, runId)] = run with
                {
                    LeaseOwner = null,
                    LeaseUntilUtc = null,
                    LeaseFence = Guid.Empty,
                    UpdatedAtUtc = _time.GetUtcNow().ToUniversalTime(),
                };
            }
        }

        return Task.CompletedTask;
    }

    public Task<AgentRunApprovalResult> RecordApprovalDecisionAsync(
        string tenant, string? user, string runId, AgentRunApprovalDecision decision, CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        AgentRunValidation.ValidateOptionalId(user, nameof(user));
        AgentRunValidation.ValidateId(runId, nameof(runId));
        ArgumentNullException.ThrowIfNull(decision);
        AgentRunValidation.ValidateId(decision.ApprovalId, nameof(decision.ApprovalId));

        lock (_gate)
        {
            if (!_runs.TryGetValue((tenant, runId), out var run))
            {
                return Task.FromResult(new AgentRunApprovalResult(AgentRunApprovalOutcome.NotFound));
            }

            // Exact owner match (null equals only null, consistent with ZiarnoContextVerifier).
            if (!string.Equals(run.User, user, StringComparison.Ordinal))
            {
                return Task.FromResult(new AgentRunApprovalResult(AgentRunApprovalOutcome.UnauthorizedOwner));
            }

            if (run.PendingApproval is not { } pending)
            {
                return Task.FromResult(new AgentRunApprovalResult(AgentRunApprovalOutcome.NotWaitingForApproval, Clone(run)));
            }

            if (!string.Equals(pending.ApprovalId, decision.ApprovalId, StringComparison.Ordinal))
            {
                // Do not return the full record for a wrong ApprovalId, so that the correct identifier is not disclosed.
                return Task.FromResult(new AgentRunApprovalResult(AgentRunApprovalOutcome.ApprovalMismatch));
            }

            if (pending.Approved is not null)
            {
                return Task.FromResult(new AgentRunApprovalResult(AgentRunApprovalOutcome.AlreadyResolved, Clone(run)));
            }

            if (run.Status != AgentRunStatus.WaitingForApproval)
            {
                return Task.FromResult(new AgentRunApprovalResult(AgentRunApprovalOutcome.NotWaitingForApproval, Clone(run)));
            }

            var now = _time.GetUtcNow().ToUniversalTime();
            if (now > pending.ExpiresAtUtc || now > run.DeadlineUtc)
            {
                var limitReason = now > pending.ExpiresAtUtc ? AgentRunLimitReason.ApprovalExpired : AgentRunLimitReason.MaxDuration;
                var expiredStep = new AgentRunStepRecord(
                    run.Steps.Count + 1,
                    AgentRunStepKind.LimitExceeded,
                    now,
                    Summary: limitReason == AgentRunLimitReason.ApprovalExpired
                        ? "The tool approval request has expired."
                        : "The maximum run duration has elapsed.",
                    ToolName: pending.ToolName,
                    CallId: pending.CallId,
                    LimitReason: limitReason);
                var expired = run with
                {
                    Status = AgentRunStatus.LimitExceeded,
                    LimitReason = limitReason,
                    Version = run.Version + 1,
                    UpdatedAtUtc = now,
                    LeaseOwner = null,
                    LeaseUntilUtc = null,
                    LeaseFence = Guid.Empty,
                    PendingApproval = null,
                    PendingToolCalls = [],
                    Steps = [.. run.Steps, expiredStep],
                };
                _runs[(tenant, runId)] = expired;
                return Task.FromResult(new AgentRunApprovalResult(AgentRunApprovalOutcome.Expired, Clone(expired)));
            }

            var resolvedApproval = pending with
            {
                Approved = decision.Approved,
                DecisionReason = AgentRunValidation.Truncate(decision.Reason, 512),
                ResolvedAtUtc = now,
                ResolvedByUser = user,
            };
            var step = new AgentRunStepRecord(
                run.Steps.Count + 1,
                AgentRunStepKind.ApprovalResolved,
                now,
                Summary: decision.Approved ? "The user approved the tool call." : "The user rejected the tool call.",
                ToolName: pending.ToolName,
                CallId: pending.CallId);
            var updated = run with
            {
                Status = AgentRunStatus.Running,
                Version = run.Version + 1,
                UpdatedAtUtc = now,
                LeaseOwner = null,
                LeaseUntilUtc = null,
                LeaseFence = Guid.Empty,
                PendingApproval = resolvedApproval,
                Steps = [.. run.Steps, step],
            };
            _runs[(tenant, runId)] = updated;
            return Task.FromResult(new AgentRunApprovalResult(AgentRunApprovalOutcome.Resolved, Clone(updated)));
        }
    }

    public Task<int> AnonymizeUserAsync(string tenant, string user, CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        AgentRunValidation.ValidateId(user, nameof(user));

        lock (_gate)
        {
            var count = 0;
            var now = _time.GetUtcNow().ToUniversalTime();
            foreach (var key in _runs.Keys.ToList())
            {
                if (!string.Equals(key.Tenant, tenant, StringComparison.Ordinal))
                {
                    continue;
                }

                var run = _runs[key];
                if (!string.Equals(run.User, user, StringComparison.Ordinal))
                {
                    continue;
                }

                if (run.IdempotencyKey is not null)
                {
                    _idempotency.Remove((tenant, run.IdempotencyKey));
                }

                var scrubbedSteps = run.Steps
                    .Select(s => s with { Summary = null })
                    .ToArray();
                _runs[key] = run with
                {
                    User = null,
                    Scope = null,
                    IdempotencyKey = null,
                    RequestFingerprint = "anonymized",
                    Anonymized = true,
                    AuditOrigin = null,
                    Status = run.IsTerminal ? run.Status : AgentRunStatus.Cancelled,
                    LimitReason = run.IsTerminal ? run.LimitReason : AgentRunLimitReason.ActivityRefused,
                    LeaseOwner = null,
                    LeaseUntilUtc = null,
                    LeaseFence = Guid.Empty,
                    ActivityOwner = null,
                    GuardState = null,
                    ActiveToolCall = null,
                    FinalText = null,
                    ErrorMessage = null,
                    PendingApproval = null,
                    PendingToolCalls = [],
                    Messages = [],
                    Steps = scrubbedSteps,
                    Version = run.Version + 1,
                    UpdatedAtUtc = now,
                };
                count++;
            }

            return Task.FromResult(count);
        }
    }

    public Task<int> DeleteTenantAsync(string tenant, CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        lock (_gate)
        {
            var keys = _runs.Keys.Where(k => string.Equals(k.Tenant, tenant, StringComparison.Ordinal)).ToList();
            foreach (var key in keys)
            {
                _runs.Remove(key);
            }

            var idemKeys = _idempotency.Keys.Where(k => string.Equals(k.Tenant, tenant, StringComparison.Ordinal)).ToList();
            foreach (var k in idemKeys)
            {
                _idempotency.Remove(k);
            }

            return Task.FromResult(keys.Count);
        }
    }

    public Task<IReadOnlyList<AgentRunRecord>> ListRunsAsync(
        string tenant, AgentRunStatus? status = null, int limit = 50, CancellationToken cancellationToken = default)
    {
        AgentRunValidation.ValidateId(tenant, nameof(tenant));
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var capped = Math.Min(limit, 500);
        lock (_gate)
        {
            var items = _runs.Values
                .Where(r => string.Equals(r.Tenant, tenant, StringComparison.Ordinal) && (status is null || r.Status == status.Value))
                .OrderByDescending(r => r.CreatedAtUtc)
                .ThenBy(r => r.RunId, StringComparer.Ordinal)
                .Take(capped)
                .Select(Clone)
                .ToArray();
            return Task.FromResult<IReadOnlyList<AgentRunRecord>>(items);
        }
    }

    /// <summary>A copy of the lists that nobody else can change; a collection expression of a read-only list type creates such a list.</summary>
    private static AgentRunMessageSnapshot Freeze(AgentRunMessageSnapshot message) => message with
    {
        ToolCalls = message.ToolCalls is { } calls ? [.. calls] : null,
        ToolResults = message.ToolResults is { } results ? [.. results] : null,
    };

    private static AgentRunRecord Clone(AgentRunRecord run) => run with
    {
        PendingToolCalls = [.. run.PendingToolCalls],
        Messages = [.. run.Messages],
        Steps = [.. run.Steps],
    };
}

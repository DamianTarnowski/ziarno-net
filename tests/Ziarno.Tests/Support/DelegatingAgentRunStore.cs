#pragma warning disable ZIARNO033
using Ziarno.Agents;

namespace Ziarno.Testing;

/// <summary>Passes every call to the wrapped store; a test overrides only the operation it wants to disturb.</summary>
internal abstract class DelegatingAgentRunStore(IAgentRunStore inner) : IAgentRunStore
{
    public Task EnsureCreatedAsync(CancellationToken cancellationToken = default) => inner.EnsureCreatedAsync(cancellationToken);

    public virtual Task<AgentRunCreateResult> CreateOrGetAsync(AgentRunCreateRequest request, CancellationToken cancellationToken = default) =>
        inner.CreateOrGetAsync(request, cancellationToken);

    public virtual Task<AgentRunRecord?> GetAsync(string tenant, string runId, CancellationToken cancellationToken = default) =>
        inner.GetAsync(tenant, runId, cancellationToken);

    public Task<AgentRunLease?> TryAcquireLeaseAsync(string tenant, string runId, string leaseOwner, TimeSpan leaseDuration, CancellationToken cancellationToken = default) =>
        inner.TryAcquireLeaseAsync(tenant, runId, leaseOwner, leaseDuration, cancellationToken);

    public Task<DateTimeOffset?> TryRenewLeaseAsync(string tenant, string runId, Guid leaseFence, TimeSpan leaseDuration, CancellationToken cancellationToken = default) =>
        inner.TryRenewLeaseAsync(tenant, runId, leaseFence, leaseDuration, cancellationToken);

    public virtual Task<AgentRunRecord?> MarkToolCallStartedAsync(string tenant, string runId, int expectedVersion, Guid leaseFence,
        AgentRunActiveToolCall activeToolCall, DateTimeOffset? extendLeaseUntilUtc = null, CancellationToken cancellationToken = default) =>
        inner.MarkToolCallStartedAsync(tenant, runId, expectedVersion, leaseFence, activeToolCall, extendLeaseUntilUtc, cancellationToken);

    public virtual Task<AgentRunRecord?> AppendCheckpointAsync(string tenant, string runId, AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default) =>
        inner.AppendCheckpointAsync(tenant, runId, checkpoint, cancellationToken);

    public virtual Task ReleaseLeaseAsync(string tenant, string runId, Guid leaseFence, CancellationToken cancellationToken = default) =>
        inner.ReleaseLeaseAsync(tenant, runId, leaseFence, cancellationToken);

    public Task<AgentRunApprovalResult> RecordApprovalDecisionAsync(string tenant, string? user, string runId, AgentRunApprovalDecision decision, CancellationToken cancellationToken = default) =>
        inner.RecordApprovalDecisionAsync(tenant, user, runId, decision, cancellationToken);

    public Task<int> AnonymizeUserAsync(string tenant, string user, CancellationToken cancellationToken = default) =>
        inner.AnonymizeUserAsync(tenant, user, cancellationToken);

    public Task<int> DeleteTenantAsync(string tenant, CancellationToken cancellationToken = default) => inner.DeleteTenantAsync(tenant, cancellationToken);

    public Task<IReadOnlyList<AgentRunRecord>> ListRunsAsync(string tenant, AgentRunStatus? status = null, int limit = 50, CancellationToken cancellationToken = default) =>
        inner.ListRunsAsync(tenant, status, limit, cancellationToken);
}

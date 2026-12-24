namespace Ziarno.Evidence;

/// <summary>Result of an awaited evidence save: a new entry, or identical evidence saved earlier.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public enum AiEvidenceSaveResult
{
    Created = 0,
    AlreadyExists = 1,
}

/// <summary>
/// Store of evidence for application operations. A save is awaited; there is no queue that could drop entries.
/// The tenant always comes from trusted application server context and is compared exactly, case-sensitively.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public interface IAiOperationEvidenceStore
{
    /// <summary>
    /// Saves evidence. The same ID in the same tenant with the same evidence returns <see cref="AiEvidenceSaveResult.AlreadyExists"/>;
    /// different content throws <see cref="AiEvidenceConflictException"/> and does not replace the earlier entry. The order of sources
    /// and checks does not change the identity of the evidence. The store's write time is not part of the compared evidence.
    /// </summary>
    Task<AiEvidenceSaveResult> SaveAsync(string tenant, AiOperationEvidence evidence, CancellationToken cancellationToken = default);

    /// <summary>Evidence with the exact identifier in the exact tenant; null when there is no entry.</summary>
    Task<AiOperationEvidence?> GetAsync(string tenant, string evidenceId, CancellationToken cancellationToken = default);

    /// <summary>Evidence of the exact operation and tenant; child operations are not included automatically.</summary>
    Task<IReadOnlyList<AiOperationEvidence>> GetOperationAsync(string tenant, string operationId, CancellationToken cancellationToken = default);

    /// <summary>Deletes the evidence of the exact operation and tenant, without child operations; returns the number of deleted entries.</summary>
    Task<int> DeleteOperationAsync(string tenant, string operationId, CancellationToken cancellationToken = default);

    /// <summary>Deletes all evidence of the exact tenant, for example after the tenant leaves; returns the number of deleted entries.</summary>
    Task<int> DeleteTenantAsync(string tenant, CancellationToken cancellationToken = default);
}

/// <summary>Attempt to replace existing evidence with different evidence under the same identifier in the same tenant.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed class AiEvidenceConflictException : Exception
{
    public AiEvidenceConflictException(string tenant, string evidenceId)
        : base("AI operation evidence with this identifier has already been saved with different content.")
    {
        Tenant = AiEvidenceValues.Check(tenant, nameof(tenant), 200);
        EvidenceId = AiEvidenceValues.Check(evidenceId, nameof(evidenceId), 128);
    }

    public string Tenant { get; }

    public string EvidenceId { get; }
}

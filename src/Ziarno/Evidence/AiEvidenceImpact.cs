using System.Text.Json.Serialization;

namespace Ziarno.Evidence;

/// <summary>
/// Reads dependencies explicitly recorded in evidence. The tenant comes from trusted server context and is compared exactly.
/// Reporting a dependency does not prove that a result is wrong, does not update memory and does not run tools or compensation.
/// Sources.Id+Version and Result.Id+Version share one artifact namespace within a tenant; Evidence.Id and Operation.Id alone
/// do not create edges. The application assigns artifact identifiers and versions.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public interface IAiEvidenceImpactReader
{
    /// <summary>
    /// Returns the evidence that depends on an exact earlier source version, including through versioned results of other evidence.
    /// The whole result refers to one snapshot of recorded metadata. New writes and unregistered dependencies are not covered;
    /// before performing any effect the application must recheck permissions and the expected versions of the source and the target.
    /// Exceeding a limit throws <see cref="AiEvidenceImpactLimitException"/> instead of returning a partial report.
    /// </summary>
    Task<AiEvidenceImpactReport> GetImpactAsync(string tenant, AiSourceVersion previousSource,
        AiEvidenceImpactOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>Bounds of a complete read; a limit never turns the result into a partial success.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiEvidenceImpactOptions
{
    public const int MaximumDepth = 64;
    public const int MaximumEvidence = 10_000;

    public AiEvidenceImpactOptions(int maxDepth = 16, int maxEvidence = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxDepth, MaximumDepth);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEvidence, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEvidence, MaximumEvidence);
        MaxDepth = maxDepth;
        MaxEvidence = maxEvidence;
    }

    public int MaxDepth { get; }
    public int MaxEvidence { get; }
}

[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public enum AiEvidenceImpactLimitKind
{
    Depth = 1,
    EvidenceCount = 2,
}

/// <summary>The complete scope could not be returned. The exception does not contain the source, the tenant or evidence content.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed class AiEvidenceImpactLimitException : Exception
{
    public AiEvidenceImpactLimitException(AiEvidenceImpactLimitKind kind, int limit)
        : base("Reading AI evidence dependencies exceeded the given limit and did not return a complete report.")
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, kind == AiEvidenceImpactLimitKind.Depth
            ? AiEvidenceImpactOptions.MaximumDepth : AiEvidenceImpactOptions.MaximumEvidence);
        Kind = kind;
        Limit = limit;
    }

    public AiEvidenceImpactLimitKind Kind { get; }
    public int Limit { get; }
}

/// <summary>
/// Evidence that needs review and one witness of the shortest dependency path. ViaSource is an input of this evidence.
/// Depth is the number of steps from the given source version; it is not an undo order and not a complete set of causes.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiEvidenceImpactItem
{
    public AiEvidenceImpactItem(AiOperationEvidence evidence, int depth, AiSourceVersion viaSource)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(viaSource);
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, AiEvidenceImpactOptions.MaximumDepth);
        if (!evidence.Sources.Contains(viaSource))
            throw new ArgumentException("The dependency witness must be a source of the given evidence.", nameof(viaSource));
        Evidence = evidence;
        Depth = depth;
        ViaSource = viaSource;
    }

    public AiOperationEvidence Evidence { get; }
    public int Depth { get; }
    public AiSourceVersion ViaSource { get; }
}

/// <summary>
/// Result of reading one snapshot of recorded dependencies. The constructor checks that the supplied witnesses are consistent, not that
/// an unknown database is complete or that the source is currently true. The snapshot time neither locks new writes nor authorizes an undo.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiEvidenceImpactReport
{
    public AiEvidenceImpactReport(AiSourceVersion previousSource, IReadOnlyList<AiEvidenceImpactItem> items,
        DateTimeOffset snapshotAt)
    {
        ArgumentNullException.ThrowIfNull(previousSource);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(items.Count, AiEvidenceImpactOptions.MaximumEvidence);
        if (snapshotAt == default)
            throw new ArgumentException("A dependency report requires an explicit snapshot time.", nameof(snapshotAt));
        var copy = new AiEvidenceImpactItem[items.Count];
        for (var i = 0; i < copy.Length; i++)
            copy[i] = items[i] ?? throw new ArgumentException("A dependency report item must not be null.", nameof(items));
        Array.Sort(copy, static (left, right) =>
        {
            var depth = left.Depth.CompareTo(right.Depth);
            return depth != 0 ? depth : string.Compare(left.Evidence.Id, right.Evidence.Id, StringComparison.Ordinal);
        });

        // Distances increase. After processing a layer we know all shorter paths in the supplied subgraph; a cycle does not
        // reduce an artifact's recorded distance. Several evidence results may point to the same artifact version.
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var depths = new Dictionary<AiSourceVersion, int> { [previousSource] = 0 };
        foreach (var item in copy)
        {
            if (!visited.Add(item.Evidence.Id))
                throw new ArgumentException("Evidence must not appear in a dependency report more than once.", nameof(items));
            var bestDepth = int.MaxValue;
            AiSourceVersion? canonical = null;
            foreach (var source in item.Evidence.Sources)
            {
                if (depths.TryGetValue(source, out var sourceDepth) && sourceDepth < bestDepth)
                {
                    bestDepth = sourceDepth;
                    canonical = source; // Sources are in ordinal order: a tie keeps the first witness.
                }
            }
            if (canonical is null || bestDepth + 1 != item.Depth || canonical != item.ViaSource)
                throw new ArgumentException("The report contains unreachable evidence, an inconsistent distance or a non-canonical witness.", nameof(items));
            if (item.Evidence.Result is { } result)
            {
                var key = new AiSourceVersion(result.Id, result.Version);
                if (!depths.TryGetValue(key, out var previousDepth) || item.Depth < previousDepth)
                    depths[key] = item.Depth;
            }
        }

        PreviousSource = previousSource;
        Items = Array.AsReadOnly(copy);
        SnapshotAt = snapshotAt;
    }

    public AiSourceVersion PreviousSource { get; }
    public IReadOnlyList<AiEvidenceImpactItem> Items { get; }
    public DateTimeOffset SnapshotAt { get; }

    public bool Equals(AiEvidenceImpactReport? other) =>
        other is not null && PreviousSource == other.PreviousSource && SnapshotAt == other.SnapshotAt
        && Items.SequenceEqual(other.Items);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(PreviousSource);
        hash.Add(SnapshotAt);
        foreach (var item in Items) hash.Add(item);
        return hash.ToHashCode();
    }
}

/// <summary>Explicit report codec that revalidates metadata and witnesses after reading; compatible with Native AOT.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(AiEvidenceImpactReport))]
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.Evidence)]
public sealed partial class AiEvidenceImpactJson : JsonSerializerContext;

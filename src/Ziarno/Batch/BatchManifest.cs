using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Batch;

/// <summary>
/// Identifiers of the requests sent in a batch. The application saves them before sending; after a restart it recreates the manifest
/// from the saved identifiers and fetches the results by the stored <see cref="BatchJob.Id"/>.
/// </summary>
[Experimental(ZiarnoDiagnostics.BatchManifest)]
public sealed class BatchManifest
{
    private readonly HashSet<string> _expected;

    /// <summary>The saved list of identifiers, in the order set by the application.</summary>
    public IReadOnlyList<string> CustomIds { get; }

    public BatchManifest(IEnumerable<string> customIds)
    {
        ArgumentNullException.ThrowIfNull(customIds);
        var ids = customIds.ToArray();
        if (ids.Length == 0)
        {
            throw new ArgumentException("The manifest contains no request identifiers.", nameof(customIds));
        }

        _expected = new HashSet<string>(ids.Length, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (!ZiarnoBatch.IsValidCustomId(id))
            {
                throw new ArgumentException("A manifest identifier must have 1–64 characters: ASCII letters, digits, '-' or '_'.", nameof(customIds));
            }

            if (!_expected.Add(id))
            {
                throw new ArgumentException("A request identifier is repeated in the manifest.", nameof(customIds));
            }
        }

        CustomIds = Array.AsReadOnly(ids);
    }

    /// <summary>
    /// Fetches a finished batch and compares its identifiers with the manifest. The read records no usage and settles no budget, so it can be
    /// repeated. The provider charges for running the batch regardless of this read.
    /// </summary>
    public async Task<BatchManifestCheck> ReadAsync(IZiarnoBatch batch, string batchId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        var results = await batch.GetResultsAsync(batchId, recordUsage: false, cancellationToken).ConfigureAwait(false);
        return Check(results);
    }

    /// <summary>Compares identifiers regardless of the order and of whether individual requests succeeded.</summary>
    public BatchManifestCheck Check(BatchResults results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var seen = new HashSet<string>(results.Items.Count, StringComparer.Ordinal);
        var unexpected = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        var invalidCount = 0;
        foreach (var item in results.Items)
        {
            var id = item.CustomId;
            if (!ZiarnoBatch.IsValidCustomId(id))
            {
                invalidCount++;
                continue;
            }

            if (!seen.Add(id))
            {
                duplicates.Add(id);
            }

            if (!_expected.Contains(id))
            {
                unexpected.Add(id);
            }
        }

        return new BatchManifestCheck(
            results,
            Array.AsReadOnly(CustomIds.Where(id => !seen.Contains(id)).ToArray()),
            Array.AsReadOnly(unexpected.Order(StringComparer.Ordinal).ToArray()),
            Array.AsReadOnly(duplicates.Order(StringComparer.Ordinal).ToArray()),
            invalidCount,
            results.Job.Counts.Total == _expected.Count);
    }
}

/// <summary>Completeness of the results against the saved manifest. Request errors can be part of a complete batch.</summary>
[Experimental(ZiarnoDiagnostics.BatchManifest)]
public sealed class BatchManifestCheck
{
    internal BatchManifestCheck(
        BatchResults results,
        IReadOnlyList<string> missingCustomIds,
        IReadOnlyList<string> unexpectedCustomIds,
        IReadOnlyList<string> duplicateCustomIds,
        int invalidIdCount,
        bool matchesProviderCount)
    {
        Results = results;
        MissingCustomIds = missingCustomIds;
        UnexpectedCustomIds = unexpectedCustomIds;
        DuplicateCustomIds = duplicateCustomIds;
        InvalidIdCount = invalidIdCount;
        MatchesProviderCount = matchesProviderCount;
    }

    /// <summary>The provider's data, with the results of individual items and any errors preserved.</summary>
    public BatchResults Results { get; }
    public IReadOnlyList<string> MissingCustomIds { get; }
    public IReadOnlyList<string> UnexpectedCustomIds { get; }
    public IReadOnlyList<string> DuplicateCustomIds { get; }
    public int InvalidIdCount { get; }

    /// <summary>Whether the provider reports in the batch state the same number of requests as the manifest.</summary>
    public bool MatchesProviderCount { get; }

    /// <summary>Every manifest identifier occurred exactly once and the number of requests matches the batch state.</summary>
    public bool IsComplete => MatchesProviderCount && InvalidIdCount == 0
        && MissingCustomIds.Count == 0 && UnexpectedCustomIds.Count == 0 && DuplicateCustomIds.Count == 0;

    /// <summary>Known cost of complete results. Also null when the manifest does not match.</summary>
    public decimal? Cost => IsComplete ? Results.Cost : null;
}

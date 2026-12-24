using System.Diagnostics.CodeAnalysis;

namespace Ziarno.Batch;

/// <summary>Application data and accounting data, ready to be stored durably later.</summary>
[Experimental(ZiarnoDiagnostics.BatchManifest)]
public sealed class BatchCollection(BatchManifestCheck results, BatchSettlementPreview settlement)
{
    /// <summary>Verified results with the content intended for the application's store.</summary>
    public BatchManifestCheck Results { get; } = results ?? throw new ArgumentNullException(nameof(results));

    /// <summary>Metadata and counters intended for settlement.</summary>
    public BatchSettlementPreview Settlement { get; } = settlement ?? throw new ArgumentNullException(nameof(settlement));
}

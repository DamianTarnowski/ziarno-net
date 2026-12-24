using System.Diagnostics.CodeAnalysis;
using Ziarno.Budgets;

namespace Ziarno.Batch;

/// <summary>Usage record of an item, linked to its identifier from the saved manifest.</summary>
[Experimental(ZiarnoDiagnostics.BatchManifest)]
public sealed record BatchSettlementEntry
{
    public required string CustomId { get; init; }
    public required LlmUsageRecord Usage { get; init; }
}

/// <summary>
/// Records prepared for settlement in the application's store. They use the pricing and provider data from the time of the read.
/// The preview contains metadata and counters, without response content. Creating the preview does not itself record cost or usage.
/// </summary>
[Experimental(ZiarnoDiagnostics.BatchManifest)]
public sealed class BatchSettlementPreview
{
    private BatchSettlementPreview(BatchManifestCheck verification, BudgetSubject? payer, IReadOnlyList<BatchSettlementEntry> entries)
    {
        BatchId = verification.Results.Job.Id;
        IsComplete = verification.IsComplete;
        MissingCustomIds = verification.MissingCustomIds;
        UnexpectedCustomIds = verification.UnexpectedCustomIds;
        DuplicateCustomIds = verification.DuplicateCustomIds;
        InvalidIdCount = verification.InvalidIdCount;
        MatchesProviderCount = verification.MatchesProviderCount;
        Cost = verification.Cost;
        Currency = verification.Results.Currency;
        Payer = payer;
        Entries = entries;
    }

    /// <summary>
    /// Builds a preview from a batch read. A custom client passes the payer that was saved at sending time.
    /// The records must correspond to the items of a complete manifest. If the manifest does not match, pass an empty list.
    /// </summary>
    public static BatchSettlementPreview Create(
        BatchManifestCheck verification, BudgetSubject? payer, IEnumerable<BatchSettlementEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(verification);
        ArgumentNullException.ThrowIfNull(entries);
        var snapshot = entries.ToArray();
        if (!verification.IsComplete)
        {
            if (snapshot.Length != 0)
            {
                throw new ArgumentException("A preview of an incomplete batch requires an empty list of records.", nameof(entries));
            }

            return new BatchSettlementPreview(verification, payer, []);
        }

        var results = verification.Results;
        var job = results.Job;
        if (snapshot.Length != results.Items.Count)
        {
            throw new ArgumentException("The number of records must match the number of items in the manifest.", nameof(entries));
        }

        var seen = new HashSet<string>(snapshot.Length, StringComparer.Ordinal);
        for (var i = 0; i < snapshot.Length; i++)
        {
            var entry = snapshot[i];
            if (entry is null || entry.Usage is not { } usage || entry.CustomId is null
                || !seen.Add(entry.CustomId) || results[entry.CustomId] is not { } item
                || usage.Cost != item.Cost || (usage.Cost.HasValue && usage.Currency != results.Currency)
                || usage.Task != job.Task || usage.Model != job.Model || usage.Provider != job.Provider)
            {
                throw new ArgumentException("A record does not match its item in the batch that was read.", nameof(entries));
            }

            snapshot[i] = entry with { Usage = usage with { Tenant = payer?.Tenant, User = payer?.User } };
        }

        return new BatchSettlementPreview(verification, payer, Array.AsReadOnly(snapshot));
    }

    public string BatchId { get; }
    public bool IsComplete { get; }
    public IReadOnlyList<string> MissingCustomIds { get; }
    public IReadOnlyList<string> UnexpectedCustomIds { get; }
    public IReadOnlyList<string> DuplicateCustomIds { get; }
    public int InvalidIdCount { get; }
    public bool MatchesProviderCount { get; }

    /// <summary>The payer at the time the batch was sent. Null for a handle without a saved payer.</summary>
    public BudgetSubject? Payer { get; }

    /// <summary>Records of all items of a complete manifest. The list is empty when the manifest does not match.</summary>
    public IReadOnlyList<BatchSettlementEntry> Entries { get; }

    /// <summary>Amount for a complete batch when the cost of all potentially billable items is known.</summary>
    public decimal? Cost { get; }
    public string? Currency { get; }
}

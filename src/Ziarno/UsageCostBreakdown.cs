using System.Collections.ObjectModel;
using System.Globalization;

namespace Ziarno;

/// <summary>
/// Breakdown of the known costs from <see cref="UsageCostBreakdown"/> attributed to one currency: the main answer,
/// the reliability overhead (<c>abandoned</c>) and auxiliary calls.
/// </summary>
public sealed record UsageCurrencyBreakdown(
    decimal KnownAnswerCost,
    decimal KnownAbandonedCost,
    decimal KnownAuxiliaryCost,
    decimal KnownTotalCost);

/// <summary>
/// Multi-currency breakdown of costs and telemetry origin for a <see cref="UsageScope"/> or a list of records
/// (for example read from a database ledger). It separates the cost of the main answer from the reliability overhead (<c>abandoned</c>:
/// hedging, interruptions, repeated parts) and from auxiliary calls (<c>compaction</c>, <c>decision</c>, <c>rerank</c>,
/// <c>moderation</c>, <c>embeddings</c>, <c>realtime-transcription</c> and nested chat calls). It never adds different
/// currencies and never turns a missing or negative cost into zero; the affected scalar fields are then <see langword="null"/>.
/// </summary>
public sealed record UsageCostBreakdown
{
    private static readonly IReadOnlyDictionary<string, UsageCurrencyBreakdown> EmptyCurrencies =
        new ReadOnlyDictionary<string, UsageCurrencyBreakdown>(new Dictionary<string, UsageCurrencyBreakdown>(StringComparer.OrdinalIgnoreCase));

    /// <summary>All records included in the breakdown (also failed ones without a charge).</summary>
    public int TotalRecords { get; init; }

    /// <summary>Billable records: successful, interrupted (<c>abandoned</c>) and any failed ones with a non-zero cost.</summary>
    public int BillableRecords { get; init; }

    /// <summary>Number of billable main answer records (chat, speech, images, video, batches, realtime voice responses).</summary>
    public int AnswerRecords { get; init; }

    /// <summary>Number of billable records of interrupted calls / reliability overhead (<c>abandoned</c>, or an error with a non-zero cost).</summary>
    public int AbandonedRecords { get; init; }

    /// <summary>Number of billable auxiliary records (<c>compaction</c>, <c>decision</c>, <c>rerank</c>, <c>moderation</c>, <c>embeddings</c>, <c>realtime-transcription</c> and nested chat).</summary>
    public int AuxiliaryRecords { get; init; }

    /// <summary>Number of attempts that failed before a response without a cost (or with a cost of 0); they do not lower <see cref="AllCostsKnown"/> or <see cref="AllTelemetryConfirmed"/>.</summary>
    public int FailedRecords { get; init; }

    /// <summary>
    /// Exact cost of main answers in <see cref="Currency"/>; <c>0</c> when there are no records of this category, and <see langword="null"/>
    /// when any answer record has a missing/negative price or no currency, or when the breakdown has several currencies.
    /// </summary>
    public decimal? AnswerCost { get; init; }

    /// <summary>
    /// Exact cost of the reliability overhead (<c>abandoned</c>) in <see cref="Currency"/>; <c>0</c> when there are no such records, and
    /// <see langword="null"/> for a missing/negative price or no currency in this category, or several currencies in the breakdown.
    /// </summary>
    public decimal? AbandonedCost { get; init; }

    /// <summary>
    /// Exact cost of auxiliary calls in <see cref="Currency"/>; <c>0</c> when there are no such records, and
    /// <see langword="null"/> for a missing/negative price or no currency in this category, or several currencies in the breakdown.
    /// </summary>
    public decimal? AuxiliaryCost { get; init; }

    /// <summary>
    /// Exact total cost of all billable records in <see cref="Currency"/>; <c>0</c> when <see cref="BillableRecords"/> == 0, and
    /// <see langword="null"/> when <see cref="AllCostsKnown"/> is <see langword="false"/> or <see cref="HasMultipleCurrencies"/> is <see langword="true"/>.
    /// </summary>
    public decimal? TotalCost { get; init; }

    /// <summary>The single currency shared by the priced records (for example <c>USD</c>), or <see langword="null"/> when there are no prices, no currency or several currencies.</summary>
    public string? Currency { get; init; }

    /// <summary>Whether the billable records that name a currency use more than one (use <see cref="ByCurrency"/> in that case).</summary>
    public bool HasMultipleCurrencies { get; init; }

    /// <summary>Whether every billable record has a known, non-negative amount and a non-empty currency (<see langword="true"/> with 0 billable records).</summary>
    public bool AllCostsKnown { get; init; }

    /// <summary>
    /// Whether there is at least one billable record and every billable record has a confirmed telemetry source
    /// (<see cref="UsageTokenSource.Provider"/> or <see cref="UsageTokenSource.UnitBilled"/>), without estimates (<c>Estimate</c>/<c>Mixed</c>)
    /// and without <c>Unknown</c>. Returns <see langword="false"/> when there are no billable records (<see cref="BillableRecords"/> == 0; fail closed).
    /// </summary>
    public bool AllTelemetryConfirmed { get; init; }

    /// <summary>Billable records with a missing (<see langword="null"/>) or invalid (negative) cost.</summary>
    public int UnknownCostRecords { get; init; }

    /// <summary>Billable records with a non-negative cost but a missing or empty currency.</summary>
    public int UnattributedCurrencyRecords { get; init; }

    /// <summary>Billable records with <see cref="UsageTokenSource.Provider"/>.</summary>
    public int ProviderSourceRecords { get; init; }

    /// <summary>Billable records with <see cref="UsageTokenSource.UnitBilled"/> (for example ranking queries, TTS characters, audio/video duration, images per item, moderation).</summary>
    public int UnitBilledSourceRecords { get; init; }

    /// <summary>Billable records with <see cref="UsageTokenSource.Estimate"/>.</summary>
    public int EstimateSourceRecords { get; init; }

    /// <summary>Billable records with <see cref="UsageTokenSource.Mixed"/>.</summary>
    public int MixedSourceRecords { get; init; }

    /// <summary>Billable records with <see cref="UsageTokenSource.Unknown"/> or an unrecognized <see cref="UsageTokenSource"/> value.</summary>
    public int UnknownSourceRecords { get; init; }

    /// <summary>Total number of input tokens (including cache reads and writes) over all billable records.</summary>
    public long TotalInputTokens { get; init; }

    /// <summary>Total number of input tokens served from the prefix cache over all billable records.</summary>
    public long CachedInputTokens { get; init; }

    /// <summary>Total number of input tokens written to the prompt cache over all billable records.</summary>
    public long CacheWriteInputTokens { get; init; }

    /// <summary>Total number of output tokens (including reasoning) over all billable records.</summary>
    public long TotalOutputTokens { get; init; }

    /// <summary>Total number of reasoning tokens over all billable records.</summary>
    public long ReasoningTokens { get; init; }

    /// <summary>
    /// Prompt cache hit rate in the range <c>[0, 1]</c> (<see cref="CachedInputTokens"/> / <see cref="TotalInputTokens"/>).
    /// Returns <see langword="null"/> (fail closed) when there are no billable input tokens (<see cref="TotalInputTokens"/> == 0).
    /// </summary>
    public double? CacheHitRate => TotalInputTokens > 0
        ? Math.Clamp((double)CachedInputTokens / TotalInputTokens, 0.0, 1.0)
        : null;

    /// <summary>Known, attributed costs grouped separately for each currency (upper-case keys, currencies are never mixed).</summary>
    public IReadOnlyDictionary<string, UsageCurrencyBreakdown> ByCurrency { get; init; } = EmptyCurrencies;

    /// <summary>
    /// Builds the breakdown of costs and telemetry from any sequence of records (for example from <see cref="UsageScope.Records"/> or a database).
    /// For in-memory records it detects nested chat by call depth. Records read back from a database do not carry the
    /// call depth, so every stored <c>chat</c> record is counted as a main answer.
    /// </summary>
    public static UsageCostBreakdown FromRecords(IEnumerable<LlmUsageRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var list = records as IReadOnlyList<LlmUsageRecord> ?? [.. records];
        int? minPositiveDepth = null;
        for (var i = 0; i < list.Count; i++)
        {
            var r = list[i];
            if (r is not null && r.CallDepth > 0 && (minPositiveDepth is null || r.CallDepth < minPositiveDepth.Value))
            {
                minPositiveDepth = r.CallDepth;
            }
        }

        return Build(list, baseCallDepth: minPositiveDepth is { } min ? min - 1 : null);
    }

    internal static UsageCostBreakdown Build(IReadOnlyList<LlmUsageRecord> records, int? baseCallDepth)
    {
        var totalRecords = 0;
        var billableRecords = 0;
        var answerRecords = 0;
        var abandonedRecords = 0;
        var auxiliaryRecords = 0;
        var failedRecords = 0;
        var unknownCost = 0;
        var unattributedCurrency = 0;
        var providerSources = 0;
        var unitBilledSources = 0;
        var estimateSources = 0;
        var mixedSources = 0;
        var unknownSources = 0;
        long totalInputTokens = 0;
        long cachedInputTokens = 0;
        long cacheWriteInputTokens = 0;
        long totalOutputTokens = 0;
        long reasoningTokens = 0;

        var answerUnknown = false;
        var abandonedUnknown = false;
        var auxiliaryUnknown = false;

        var byCurrency = new Dictionary<string, CurrencyAccumulator>(StringComparer.OrdinalIgnoreCase);
        var seenCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i] ?? throw new ArgumentException("The list of usage records contains a null element.", nameof(records));
            totalRecords++;

            var op = record.Operation ?? "";
            var isAbandoned = string.Equals(op, "abandoned", StringComparison.OrdinalIgnoreCase);
            var isBillable = record.Success || isAbandoned || (record.Cost is { } failedCost && failedCost != 0m);
            if (!isBillable)
            {
                failedRecords++;
                continue;
            }

            billableRecords++;

            var recIn = Math.Max(record.InputTokens, 0);
            var recCached = Math.Clamp(record.CachedInputTokens, 0, recIn);
            var recWrite = Math.Clamp(record.CacheWriteInputTokens, 0, recIn - recCached);
            var recOut = Math.Max(record.OutputTokens, 0);
            var recReason = Math.Clamp(record.ReasoningTokens, 0, recOut);
            totalInputTokens = SaturatingAdd(totalInputTokens, recIn);
            cachedInputTokens = SaturatingAdd(cachedInputTokens, recCached);
            cacheWriteInputTokens = SaturatingAdd(cacheWriteInputTokens, recWrite);
            totalOutputTokens = SaturatingAdd(totalOutputTokens, recOut);
            reasoningTokens = SaturatingAdd(reasoningTokens, recReason);

            switch (record.TokenSource)
            {
                case UsageTokenSource.Provider:
                    providerSources++;
                    break;
                case UsageTokenSource.UnitBilled:
                    unitBilledSources++;
                    break;
                case UsageTokenSource.Estimate:
                    estimateSources++;
                    break;
                case UsageTokenSource.Mixed:
                    mixedSources++;
                    break;
                default:
                    unknownSources++;
                    break;
            }

            Bucket bucket;
            if (isAbandoned || !record.Success)
            {
                bucket = Bucket.Abandoned;
                abandonedRecords++;
            }
            else if (IsAuxiliary(op, record.CallDepth, baseCallDepth))
            {
                bucket = Bucket.Auxiliary;
                auxiliaryRecords++;
            }
            else
            {
                bucket = Bucket.Answer;
                answerRecords++;
            }

            string? normalizedCurrency = string.IsNullOrWhiteSpace(record.Currency)
                ? null
                : record.Currency.Trim().ToUpperInvariant();
            if (normalizedCurrency is not null)
            {
                seenCurrencies.Add(normalizedCurrency);
            }

            if (record.Cost is not { } cost || cost < 0m)
            {
                unknownCost++;
                MarkUnknown(bucket, ref answerUnknown, ref abandonedUnknown, ref auxiliaryUnknown);
                continue;
            }

            if (normalizedCurrency is null)
            {
                unattributedCurrency++;
                MarkUnknown(bucket, ref answerUnknown, ref abandonedUnknown, ref auxiliaryUnknown);
                continue;
            }

            if (!byCurrency.TryGetValue(normalizedCurrency, out var acc))
            {
                acc = new CurrencyAccumulator();
                byCurrency[normalizedCurrency] = acc;
            }

            switch (bucket)
            {
                case Bucket.Answer:
                    acc.Answer += cost;
                    break;
                case Bucket.Abandoned:
                    acc.Abandoned += cost;
                    break;
                case Bucket.Auxiliary:
                    acc.Auxiliary += cost;
                    break;
            }
        }

        IReadOnlyDictionary<string, UsageCurrencyBreakdown> currencyMap;
        if (byCurrency.Count == 0)
        {
            currencyMap = EmptyCurrencies;
        }
        else
        {
            var ordered = new Dictionary<string, UsageCurrencyBreakdown>(byCurrency.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in byCurrency.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                var a = pair.Value;
                ordered[pair.Key] = new UsageCurrencyBreakdown(a.Answer, a.Abandoned, a.Auxiliary, a.Answer + a.Abandoned + a.Auxiliary);
            }

            currencyMap = new ReadOnlyDictionary<string, UsageCurrencyBreakdown>(ordered);
        }

        var hasMultipleCurrencies = seenCurrencies.Count > 1;
        var allCostsKnown = unknownCost == 0 && unattributedCurrency == 0;
        var allTelemetryConfirmed = billableRecords > 0 && estimateSources == 0 && mixedSources == 0 && unknownSources == 0;
        var singleCurrency = !hasMultipleCurrencies && unattributedCurrency == 0 && byCurrency.Count == 1
            ? byCurrency.Keys.First()
            : null;
        var singleTotals = singleCurrency is not null ? currencyMap[singleCurrency] : null;
        var canExposeScalars = !hasMultipleCurrencies && unattributedCurrency == 0;

        decimal? answerCost = !canExposeScalars || answerUnknown
            ? null
            : answerRecords == 0 ? 0m : singleTotals?.KnownAnswerCost ?? 0m;
        decimal? abandonedCost = !canExposeScalars || abandonedUnknown
            ? null
            : abandonedRecords == 0 ? 0m : singleTotals?.KnownAbandonedCost ?? 0m;
        decimal? auxiliaryCost = !canExposeScalars || auxiliaryUnknown
            ? null
            : auxiliaryRecords == 0 ? 0m : singleTotals?.KnownAuxiliaryCost ?? 0m;
        decimal? totalCost = !canExposeScalars || !allCostsKnown
            ? null
            : billableRecords == 0 ? 0m : singleTotals?.KnownTotalCost ?? 0m;

        return new UsageCostBreakdown
        {
            TotalRecords = totalRecords,
            BillableRecords = billableRecords,
            AnswerRecords = answerRecords,
            AbandonedRecords = abandonedRecords,
            AuxiliaryRecords = auxiliaryRecords,
            FailedRecords = failedRecords,
            AnswerCost = answerCost,
            AbandonedCost = abandonedCost,
            AuxiliaryCost = auxiliaryCost,
            TotalCost = totalCost,
            Currency = singleCurrency,
            HasMultipleCurrencies = hasMultipleCurrencies,
            AllCostsKnown = allCostsKnown,
            AllTelemetryConfirmed = allTelemetryConfirmed,
            UnknownCostRecords = unknownCost,
            UnattributedCurrencyRecords = unattributedCurrency,
            ProviderSourceRecords = providerSources,
            UnitBilledSourceRecords = unitBilledSources,
            EstimateSourceRecords = estimateSources,
            MixedSourceRecords = mixedSources,
            UnknownSourceRecords = unknownSources,
            TotalInputTokens = totalInputTokens,
            CachedInputTokens = cachedInputTokens,
            CacheWriteInputTokens = cacheWriteInputTokens,
            TotalOutputTokens = totalOutputTokens,
            ReasoningTokens = reasoningTokens,
            ByCurrency = currencyMap,
        };
    }

    /// <summary>Concise, unambiguous diagnostic description of the cost and telemetry breakdown (without PII or secrets).</summary>
    public string Describe()
    {
        var ic = CultureInfo.InvariantCulture;
        string money;
        if (TotalCost is { } total)
        {
            money = string.Create(ic,
                $"total={total:0.##########}{(Currency is null ? "" : " " + Currency)} (answer={AnswerCost:0.##########}, abandoned={AbandonedCost:0.##########}, auxiliary={AuxiliaryCost:0.##########})");
        }
        else if (HasMultipleCurrencies)
        {
            var currencies = string.Join(", ", ByCurrency.Select(p => string.Create(ic, $"{p.Key}:{p.Value.KnownTotalCost:0.##########}")));
            money = AllCostsKnown
                ? $"total=multi-currency [{currencies}]"
                : string.Create(ic, $"total=multi-currency [{currencies}] (unknownCost={UnknownCostRecords}, unattributedCurrency={UnattributedCurrencyRecords})");
        }
        else
        {
            money = string.Create(ic, $"total=unknown (unknownCost={UnknownCostRecords}, unattributedCurrency={UnattributedCurrencyRecords})");
        }

        var summary = string.Create(ic,
            $"records={TotalRecords} (billable={BillableRecords}: answer={AnswerRecords}, abandoned={AbandonedRecords}, auxiliary={AuxiliaryRecords}; failed={FailedRecords}); {money}; telemetryConfirmed={AllTelemetryConfirmed} (provider={ProviderSourceRecords}, unitBilled={UnitBilledSourceRecords}, estimate={EstimateSourceRecords}, mixed={MixedSourceRecords}, unknown={UnknownSourceRecords})");
        if (TotalInputTokens > 0 || TotalOutputTokens > 0)
        {
            var hitText = CacheHitRate is { } rate ? string.Create(ic, $"{rate * 100.0:0.0}%") : "n/a";
            summary += string.Create(ic,
                $"; tokens=in:{TotalInputTokens} (cached:{CachedInputTokens}, cacheWrite:{CacheWriteInputTokens}, hitRate:{hitText}), out:{TotalOutputTokens}");
        }

        return summary;
    }

    public bool Equals(UsageCostBreakdown? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null
            || TotalRecords != other.TotalRecords
            || BillableRecords != other.BillableRecords
            || AnswerRecords != other.AnswerRecords
            || AbandonedRecords != other.AbandonedRecords
            || AuxiliaryRecords != other.AuxiliaryRecords
            || FailedRecords != other.FailedRecords
            || AnswerCost != other.AnswerCost
            || AbandonedCost != other.AbandonedCost
            || AuxiliaryCost != other.AuxiliaryCost
            || TotalCost != other.TotalCost
            || !string.Equals(Currency, other.Currency, StringComparison.OrdinalIgnoreCase)
            || HasMultipleCurrencies != other.HasMultipleCurrencies
            || AllCostsKnown != other.AllCostsKnown
            || AllTelemetryConfirmed != other.AllTelemetryConfirmed
            || UnknownCostRecords != other.UnknownCostRecords
            || UnattributedCurrencyRecords != other.UnattributedCurrencyRecords
            || ProviderSourceRecords != other.ProviderSourceRecords
            || UnitBilledSourceRecords != other.UnitBilledSourceRecords
            || EstimateSourceRecords != other.EstimateSourceRecords
            || MixedSourceRecords != other.MixedSourceRecords
            || UnknownSourceRecords != other.UnknownSourceRecords
            || TotalInputTokens != other.TotalInputTokens
            || CachedInputTokens != other.CachedInputTokens
            || CacheWriteInputTokens != other.CacheWriteInputTokens
            || TotalOutputTokens != other.TotalOutputTokens
            || ReasoningTokens != other.ReasoningTokens
            || ByCurrency.Count != other.ByCurrency.Count)
        {
            return false;
        }

        foreach (var (key, value) in ByCurrency)
        {
            if (!other.ByCurrency.TryGetValue(key, out var otherValue) || !value.Equals(otherValue))
            {
                return false;
            }
        }

        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(TotalRecords);
        hash.Add(BillableRecords);
        hash.Add(AnswerRecords);
        hash.Add(AbandonedRecords);
        hash.Add(AuxiliaryRecords);
        hash.Add(FailedRecords);
        hash.Add(AnswerCost);
        hash.Add(AbandonedCost);
        hash.Add(AuxiliaryCost);
        hash.Add(TotalCost);
        hash.Add(Currency, StringComparer.OrdinalIgnoreCase);
        hash.Add(HasMultipleCurrencies);
        hash.Add(AllCostsKnown);
        hash.Add(AllTelemetryConfirmed);
        hash.Add(UnknownCostRecords);
        hash.Add(UnattributedCurrencyRecords);
        hash.Add(ProviderSourceRecords);
        hash.Add(UnitBilledSourceRecords);
        hash.Add(EstimateSourceRecords);
        hash.Add(MixedSourceRecords);
        hash.Add(UnknownSourceRecords);
        hash.Add(TotalInputTokens);
        hash.Add(CachedInputTokens);
        hash.Add(CacheWriteInputTokens);
        hash.Add(TotalOutputTokens);
        hash.Add(ReasoningTokens);
        foreach (var (key, value) in ByCurrency.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            hash.Add(key, StringComparer.OrdinalIgnoreCase);
            hash.Add(value);
        }

        return hash.ToHashCode();
    }

    private static long SaturatingAdd(long a, long b) => b > long.MaxValue - a ? long.MaxValue : a + b;

    private static bool IsAuxiliary(string operation, int callDepth, int? baseCallDepth) =>
        string.Equals(operation, "compaction", StringComparison.OrdinalIgnoreCase)
        || string.Equals(operation, "decision", StringComparison.OrdinalIgnoreCase)
        || string.Equals(operation, "rerank", StringComparison.OrdinalIgnoreCase)
        || string.Equals(operation, "moderation", StringComparison.OrdinalIgnoreCase)
        || string.Equals(operation, "embeddings", StringComparison.OrdinalIgnoreCase)
        || string.Equals(operation, "realtime-transcription", StringComparison.OrdinalIgnoreCase)
        || (baseCallDepth is { } depth && callDepth > depth + 1 && string.Equals(operation, "chat", StringComparison.OrdinalIgnoreCase));

    private static void MarkUnknown(Bucket bucket, ref bool answerUnknown, ref bool abandonedUnknown, ref bool auxiliaryUnknown)
    {
        switch (bucket)
        {
            case Bucket.Answer:
                answerUnknown = true;
                break;
            case Bucket.Abandoned:
                abandonedUnknown = true;
                break;
            case Bucket.Auxiliary:
                auxiliaryUnknown = true;
                break;
        }
    }

    private enum Bucket { Answer, Abandoned, Auxiliary }

    private sealed class CurrencyAccumulator
    {
        public decimal Answer;
        public decimal Abandoned;
        public decimal Auxiliary;
    }
}

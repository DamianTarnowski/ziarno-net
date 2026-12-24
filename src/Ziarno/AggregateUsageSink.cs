using System.Collections.ObjectModel;

namespace Ziarno;

/// <summary>
/// Optional aggregate of the records received since this instance was created. It is not a ledger, not a counter of HTTP requests
/// or operations, and not a health state. Register a single singleton as ILlmUsageSink; a record delivered again is counted again.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.UsageAggregate)]
public sealed class AggregateUsageSink : ILlmUsageSink
{
    public const int MaximumModelAliasLength = 256;
    public const int MaximumCurrencyLength = 16;

    private readonly Lock _lock = new();
    private readonly int _maxModels;
    private readonly int _maxCurrencies;
    private readonly TimeProvider _time;
    private readonly DateTimeOffset _startedAt;
    private readonly AggregateState _total = new();
    private readonly Dictionary<string, AggregateState> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _currencies = new(StringComparer.OrdinalIgnoreCase);
    private long _outsideModels;
    private long _outsideCurrencies;
    private long _withoutCurrency;
    private bool _overflowed;

    /// <summary>
    /// The limits apply to the number of aliases and currencies, not to the number of stored records (records are not stored).
    /// Zero disables the given breakdown. Total also covers models beyond the limit; a missing currency total is reported explicitly.
    /// </summary>
    public AggregateUsageSink(int maxModels = 128, int maxCurrencies = 8, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxModels);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCurrencies);
        _maxModels = maxModels;
        _maxCurrencies = maxCurrencies;
        _time = timeProvider ?? TimeProvider.System;
        _startedAt = _time.GetUtcNow();
    }

    /// <summary>
    /// Adds a record atomically. Sums the received numbers without repricing them or changing their origin.
    /// On overflow it keeps the last complete prefix, sets ArithmeticOverflowed and refuses further writes.
    /// </summary>
    public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (_overflowed) throw new OverflowException("The usage aggregate was stopped after an overflow.");
            try
            {
                var model = Key(record.Model, MaximumModelAliasLength, upper: false);
                AggregateState? modelState = null;
                var newModel = false;
                if (model is not null && !_models.TryGetValue(model, out modelState) && _models.Count < _maxModels)
                {
                    modelState = new AggregateState();
                    newModel = true;
                }

                string? currency = null;
                var newCurrency = false;
                var outsideCurrencies = _outsideCurrencies;
                var withoutCurrency = _withoutCurrency;
                if (record.Cost.HasValue)
                {
                    currency = Key(record.Currency, MaximumCurrencyLength, upper: true);
                    if (currency is null) withoutCurrency = checked(withoutCurrency + 1);
                    else if (!_currencies.Contains(currency))
                    {
                        if (_currencies.Count < _maxCurrencies) newCurrency = true;
                        else
                        {
                            outsideCurrencies = checked(outsideCurrencies + 1);
                            currency = null;
                        }
                    }
                }

                var outsideModels = modelState is null ? checked(_outsideModels + 1) : _outsideModels;
                // All checked operations finish before the first change to the aggregate or to the key catalog.
                var totalUpdate = _total.Prepare(record, currency);
                var modelUpdate = modelState?.Prepare(record, currency);

                if (newCurrency) _currencies.Add(currency!);
                if (newModel) _models.Add(model!, modelState!);
                _total.Commit(totalUpdate);
                if (modelState is not null) modelState.Commit(modelUpdate!.Value);
                _outsideModels = outsideModels;
                _outsideCurrencies = outsideCurrencies;
                _withoutCurrency = withoutCurrency;
            }
            catch (OverflowException)
            {
                _overflowed = true;
                throw;
            }
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>A consistent, immutable copy. AsOf is the read time, not a guarantee of a complete day or invoice.</summary>
    public UsageAggregateSnapshot Snapshot()
    {
        lock (_lock)
        {
            var models = new Dictionary<string, UsageAggregate>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in _models.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                models.Add(pair.Key, pair.Value.Snapshot());
            return new UsageAggregateSnapshot
            {
                StartedAt = _startedAt,
                AsOf = _time.GetUtcNow(),
                Total = _total.Snapshot(),
                ByModel = new ReadOnlyDictionary<string, UsageAggregate>(models),
                RecordsOutsideModelLimit = _outsideModels,
                CostsOutsideCurrencyLimit = _outsideCurrencies,
                CostsWithoutCurrency = _withoutCurrency,
                ArithmeticOverflowed = _overflowed,
            };
        }
    }

    private static string? Key(string? value, int maximumLength, bool upper)
    {
        // Checked before Trim/ToUpper: a long key is neither copied nor kept.
        if (value is null || value.Length > maximumLength || string.IsNullOrWhiteSpace(value)) return null;
        var key = value.Trim();
        return upper ? key.ToUpperInvariant() : key;
    }

    private readonly record struct Counts(
        long Records, long Successes, long Failures, long Abandoned,
        long Input, long Cached, long Written, long Output, long Reasoning,
        long InputAudio, long OutputAudio, long Characters, long AudioMs, long Images,
        long Provider, long Estimate, long Mixed, long UnitBilled, long UnknownSource, long UnknownCost, long UnattributedCost)
    {
        public Counts Add(LlmUsageRecord record, bool attributed)
        {
            checked
            {
                return new(Records + 1, Successes + (record.Success ? 1 : 0), Failures + (record.Success ? 0 : 1),
                    Abandoned + (record.Operation == "abandoned" ? 1 : 0),
                    Input + record.InputTokens, Cached + record.CachedInputTokens, Written + record.CacheWriteInputTokens,
                    Output + record.OutputTokens, Reasoning + record.ReasoningTokens,
                    InputAudio + record.InputAudioTokens, OutputAudio + record.OutputAudioTokens,
                    Characters + record.Characters, AudioMs + record.AudioDurationMs, Images + record.Images,
                    Provider + (record.TokenSource == UsageTokenSource.Provider ? 1 : 0),
                    Estimate + (record.TokenSource == UsageTokenSource.Estimate ? 1 : 0),
                    Mixed + (record.TokenSource == UsageTokenSource.Mixed ? 1 : 0),
                    UnitBilled + (record.TokenSource == UsageTokenSource.UnitBilled ? 1 : 0),
                    UnknownSource + (record.TokenSource is UsageTokenSource.Provider or UsageTokenSource.Estimate or UsageTokenSource.Mixed or UsageTokenSource.UnitBilled ? 0 : 1),
                    UnknownCost + (record.Cost.HasValue ? 0 : 1),
                    UnattributedCost + (record.Cost.HasValue && !attributed ? 1 : 0));
            }
        }
    }

    private readonly record struct Update(Counts Counts, string? Currency, decimal Cost);

    private sealed class AggregateState
    {
        private Counts _counts;
        private readonly Dictionary<string, decimal> _costs = new(StringComparer.OrdinalIgnoreCase);

        public Update Prepare(LlmUsageRecord record, string? currency)
        {
            var counts = _counts.Add(record, currency is not null);
            var cost = currency is null ? 0m : checked(_costs.GetValueOrDefault(currency) + record.Cost!.Value);
            return new(counts, currency, cost);
        }
        public void Commit(Update update)
        {
            _counts = update.Counts;
            if (update.Currency is not null) _costs[update.Currency] = update.Cost;
        }
        public UsageAggregate Snapshot()
        {
            var costs = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in _costs.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)) costs.Add(pair.Key, pair.Value);
            return new UsageAggregate
            {
                RecordsReceived = _counts.Records, Successes = _counts.Successes, Failures = _counts.Failures,
                Abandoned = _counts.Abandoned, InputTokens = _counts.Input, CachedInputTokens = _counts.Cached,
                CacheWriteInputTokens = _counts.Written, OutputTokens = _counts.Output, ReasoningTokens = _counts.Reasoning,
                InputAudioTokens = _counts.InputAudio, OutputAudioTokens = _counts.OutputAudio,
                Characters = _counts.Characters, AudioDurationMs = _counts.AudioMs, Images = _counts.Images,
                ProviderSourceRecords = _counts.Provider, EstimateSourceRecords = _counts.Estimate,
                MixedSourceRecords = _counts.Mixed, UnitBilledSourceRecords = _counts.UnitBilled, UnknownSourceRecords = _counts.UnknownSource,
                UnknownCostRecords = _counts.UnknownCost, UnattributedCostRecords = _counts.UnattributedCost,
                KnownNumericCostByCurrency = new ReadOnlyDictionary<string, decimal>(costs),
            };
        }
    }
}

/// <summary>Aggregate since the sink instance was created. The overflow flag means an incomplete, stopped prefix.</summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.UsageAggregate)]
public sealed class UsageAggregateSnapshot
{
    internal UsageAggregateSnapshot() { }
    public DateTimeOffset StartedAt { get; internal init; }
    public DateTimeOffset AsOf { get; internal init; }
    public UsageAggregate Total { get; internal init; } = new();
    public IReadOnlyDictionary<string, UsageAggregate> ByModel { get; internal init; } =
        new ReadOnlyDictionary<string, UsageAggregate>(new Dictionary<string, UsageAggregate>());
    /// <summary>Records without a model breakdown: the alias limit was reached, or the alias was empty or too long. Total still covers them.</summary>
    public long RecordsOutsideModelLimit { get; internal init; }
    /// <summary>The amount had a valid key, but its currency did not fit in the catalog. It was not added as zero or to another currency.</summary>
    public long CostsOutsideCurrencyLimit { get; internal init; }
    /// <summary>The amount had a missing, empty or too long currency key. USD is not assumed.</summary>
    public long CostsWithoutCurrency { get; internal init; }
    public bool ArithmeticOverflowed { get; internal init; }
}

/// <summary>
/// Totals of the received records, without repricing. RecordsReceived is not the number of HTTP requests, rounds or unique operations.
/// KnownNumericCost does not mean an invoice or Reported; origin and incompleteness have separate counters.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.UsageAggregate)]
public sealed class UsageAggregate
{
    internal UsageAggregate() { }
    public long RecordsReceived { get; internal init; }
    /// <summary>Number of records with record.Success=true; it does not mean successful application tasks or successful HTTP requests.</summary>
    public long Successes { get; internal init; }
    /// <summary>Number of records with record.Success=false; it does not mean failed HTTP attempts or failed application tasks.</summary>
    public long Failures { get; internal init; }
    /// <summary>The subset of records with Operation=abandoned, regardless of Success.</summary>
    public long Abandoned { get; internal init; }
    public long InputTokens { get; internal init; }
    public long CachedInputTokens { get; internal init; }
    public long CacheWriteInputTokens { get; internal init; }
    public long OutputTokens { get; internal init; }
    public long ReasoningTokens { get; internal init; }
    public long InputAudioTokens { get; internal init; }
    public long OutputAudioTokens { get; internal init; }
    public long Characters { get; internal init; }
    public long AudioDurationMs { get; internal init; }
    public long Images { get; internal init; }
    public long ProviderSourceRecords { get; internal init; }
    public long EstimateSourceRecords { get; internal init; }
    public long MixedSourceRecords { get; internal init; }
    /// <summary>Records billed in units other than tokens (<see cref="UsageTokenSource.UnitBilled"/>).</summary>
    public long UnitBilledSourceRecords { get; internal init; }
    /// <summary>Unknown and unrecognized future TokenSource values; they are not promoted to Provider.</summary>
    public long UnknownSourceRecords { get; internal init; }
    /// <summary>Records with Cost=null. A known zero does not increase this counter.</summary>
    public long UnknownCostRecords { get; internal init; }
    /// <summary>The amount is present, but it could not be added to a total because a valid, tracked currency is missing.</summary>
    public long UnattributedCostRecords { get; internal init; }
    public IReadOnlyDictionary<string, decimal> KnownNumericCostByCurrency { get; internal init; } =
        new ReadOnlyDictionary<string, decimal>(new Dictionary<string, decimal>());
}

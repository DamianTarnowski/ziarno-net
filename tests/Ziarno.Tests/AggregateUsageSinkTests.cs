namespace Ziarno.Tests;

// Metric data, not model responses. No test creates an LLM client or a network connection.
public sealed class AggregateUsageSinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Instance_has_its_own_StartedAt_and_an_AsOf_snapshot_without_pretending_to_be_a_day()
    {
        var clock = new Clock();
        var sink = new AggregateUsageSink(timeProvider: clock);
        var first = sink.Snapshot();
        Assert.Equal(clock.Now, first.StartedAt);
        Assert.Equal(clock.Now, first.AsOf);
        Assert.Equal(0, first.Total.RecordsReceived);
        Assert.Empty(first.ByModel);
        clock.Now = clock.Now.AddDays(1);
        var second = sink.Snapshot();
        Assert.Equal(first.StartedAt, second.StartedAt);
        Assert.Equal(clock.Now, second.AsOf);
    }

    [Fact]
    public async Task Sums_full_metrics_and_provenance_without_repricing_or_clamping()
    {
        var sink = new AggregateUsageSink();
        await sink.RecordAsync(Record("a", 2m) with
        {
            InputTokens = 100, CachedInputTokens = 20, CacheWriteInputTokens = 30, OutputTokens = 40, ReasoningTokens = 10,
            InputAudioTokens = 4, OutputAudioTokens = 5, Characters = 6, AudioDurationMs = 7, Images = 8,
            TokenSource = UsageTokenSource.Provider,
        }, Ct);
        await sink.RecordAsync(Record("A", .5m) with { TokenSource = UsageTokenSource.Estimate, Success = false, Operation = "abandoned" }, Ct);
        await sink.RecordAsync(Record(" a ", null) with { TokenSource = UsageTokenSource.Mixed }, Ct);
        await sink.RecordAsync(Record("a", 0m) with { TokenSource = (UsageTokenSource)99 }, Ct);
        var result = sink.Snapshot();
        var total = result.Total;
        Assert.Equal(4, total.RecordsReceived);
        Assert.Equal(3, total.Successes);
        Assert.Equal(1, total.Failures);
        Assert.Equal(1, total.Abandoned);
        Assert.Equal((100L, 20L, 30L, 40L, 10L),
            (total.InputTokens, total.CachedInputTokens, total.CacheWriteInputTokens, total.OutputTokens, total.ReasoningTokens));
        Assert.Equal((4L, 5L, 6L, 7L, 8L), (total.InputAudioTokens, total.OutputAudioTokens, total.Characters, total.AudioDurationMs, total.Images));
        Assert.Equal((1L, 1L, 1L, 1L), (total.ProviderSourceRecords, total.EstimateSourceRecords, total.MixedSourceRecords, total.UnknownSourceRecords));
        Assert.Equal(2.5m, total.KnownNumericCostByCurrency["USD"]);
        Assert.Equal(1, total.UnknownCostRecords);
        Assert.Equal(0, total.UnattributedCostRecords);
        Assert.Equal(4, Assert.Single(result.ByModel).Value.RecordsReceived);
    }

    [Fact]
    public async Task Known_zero_null_and_an_amount_without_currency_have_distinct_meanings()
    {
        var sink = new AggregateUsageSink();
        await sink.RecordAsync(Record("a", 0m), Ct);
        await sink.RecordAsync(Record("a", null), Ct);
        await sink.RecordAsync(Record("a", 5m, null), Ct);
        await sink.RecordAsync(Record("a", 6m, "  "), Ct);
        await sink.RecordAsync(Record("a", 7m, new string('X', 17)), Ct);
        var snapshot = sink.Snapshot();
        Assert.Equal(0m, Assert.Single(snapshot.Total.KnownNumericCostByCurrency).Value);
        Assert.Equal(1, snapshot.Total.UnknownCostRecords);
        Assert.Equal(3, snapshot.Total.UnattributedCostRecords);
        Assert.Equal(3, snapshot.CostsWithoutCurrency);
        Assert.Equal(0, snapshot.CostsOutsideCurrencyLimit);
        Assert.Equal(3, snapshot.ByModel["a"].UnattributedCostRecords);
    }

    [Fact]
    public async Task Model_limit_does_not_truncate_Total_and_a_too_long_or_null_alias_is_not_kept()
    {
        var sink = new AggregateUsageSink(maxModels: 1);
        await sink.RecordAsync(Record("a", 1m), Ct);
        await sink.RecordAsync(Record("b", 2m), Ct);
        await sink.RecordAsync(Record(new string('x', 257), 3m), Ct);
        await sink.RecordAsync(Record(null!, 4m), Ct);
        await sink.RecordAsync(Record("A", 5m), Ct);
        var snapshot = sink.Snapshot();
        Assert.Equal(5, snapshot.Total.RecordsReceived);
        Assert.Equal(15m, snapshot.Total.KnownNumericCostByCurrency["USD"]);
        Assert.Equal(3, snapshot.RecordsOutsideModelLimit);
        Assert.Equal(2, Assert.Single(snapshot.ByModel).Value.RecordsReceived);
        Assert.Equal(6m, snapshot.ByModel["a"].KnownNumericCostByCurrency["USD"]);
    }

    [Fact]
    public async Task Currencies_are_separate_and_globally_limited_without_FX_or_zero()
    {
        var sink = new AggregateUsageSink(maxCurrencies: 1);
        await sink.RecordAsync(Record("a", 1m, " usd "), Ct);
        await sink.RecordAsync(Record("b", 2m, "EUR"), Ct);
        await sink.RecordAsync(Record("c", 3m, "USD"), Ct);
        var snapshot = sink.Snapshot();
        Assert.Equal(4m, snapshot.Total.KnownNumericCostByCurrency["USD"]);
        Assert.Single(snapshot.Total.KnownNumericCostByCurrency);
        Assert.Equal(1, snapshot.CostsOutsideCurrencyLimit);
        Assert.Equal(1, snapshot.Total.UnattributedCostRecords);
        Assert.Equal(0, snapshot.Total.UnknownCostRecords);
        Assert.Empty(snapshot.ByModel["b"].KnownNumericCostByCurrency);
        Assert.Equal(1, snapshot.ByModel["b"].UnattributedCostRecords);
    }

    [Fact]
    public async Task Without_a_model_breakdown_it_still_sums_all_recognized_currencies()
    {
        var sink = new AggregateUsageSink(maxModels: 0);
        await sink.RecordAsync(Record("a", 1m, "USD"), Ct);
        await sink.RecordAsync(Record("b", 2m, "EUR"), Ct);
        var snapshot = sink.Snapshot();
        Assert.Empty(snapshot.ByModel);
        Assert.Equal(2, snapshot.RecordsOutsideModelLimit);
        Assert.Equal(1m, snapshot.Total.KnownNumericCostByCurrency["USD"]);
        Assert.Equal(2m, snapshot.Total.KnownNumericCostByCurrency["EUR"]);
    }

    [Fact]
    public async Task Zero_currency_limit_explicitly_leaves_the_amount_unassigned()
    {
        var sink = new AggregateUsageSink(maxCurrencies: 0);
        await sink.RecordAsync(Record("a", 12m), Ct);
        var snapshot = sink.Snapshot();
        Assert.Empty(snapshot.Total.KnownNumericCostByCurrency);
        Assert.Equal(1, snapshot.CostsOutsideCurrencyLimit);
        Assert.Equal(1, snapshot.Total.UnattributedCostRecords);
        Assert.Equal(0, snapshot.Total.UnknownCostRecords);
    }

    [Fact]
    public async Task Snapshot_is_a_copy_and_public_dictionaries_do_not_allow_mutating_state()
    {
        var sink = new AggregateUsageSink();
        await sink.RecordAsync(Record("a", 1m), Ct);
        var first = sink.Snapshot();
        await sink.RecordAsync(Record("a", 2m), Ct);
        Assert.Equal(1, first.Total.RecordsReceived);
        Assert.Equal(1m, first.Total.KnownNumericCostByCurrency["USD"]);
        Assert.Equal(3m, sink.Snapshot().Total.KnownNumericCostByCurrency["USD"]);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, UsageAggregate>)first.ByModel).Clear());
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, decimal>)first.Total.KnownNumericCostByCurrency)["USD"] = 99m);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, decimal>)first.ByModel["a"].KnownNumericCostByCurrency).Clear());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overflow_is_terminal_and_does_not_add_part_of_a_record_or_new_keys(bool money)
    {
        var sink = new AggregateUsageSink();
        await sink.RecordAsync(Record("a", money ? decimal.MaxValue : 1m) with { InputTokens = money ? 0 : long.MaxValue }, Ct);
        await Assert.ThrowsAsync<OverflowException>(async () => await sink.RecordAsync(
            Record("b", 1m) with { InputTokens = money ? 0 : 1 }, Ct));
        var snapshot = sink.Snapshot();
        Assert.True(snapshot.ArithmeticOverflowed);
        Assert.Equal(1, snapshot.Total.RecordsReceived);
        Assert.Single(snapshot.ByModel);
        Assert.False(snapshot.ByModel.ContainsKey("b"));
        Assert.Equal(money ? decimal.MaxValue : 1m, snapshot.Total.KnownNumericCostByCurrency["USD"]);
        await Assert.ThrowsAsync<OverflowException>(async () => await sink.RecordAsync(Record("c", 0m), Ct));
        Assert.Equal(1, sink.Snapshot().Total.RecordsReceived);
    }

    [Fact]
    public async Task Model_overflow_after_a_valid_Total_of_the_same_record_does_not_change_Total()
    {
        var sink = new AggregateUsageSink();
        await sink.RecordAsync(Record("a", decimal.MaxValue), Ct);
        await sink.RecordAsync(Record("b", -decimal.MaxValue), Ct);
        Assert.Equal(0m, sink.Snapshot().Total.KnownNumericCostByCurrency["USD"]);
        await Assert.ThrowsAsync<OverflowException>(async () => await sink.RecordAsync(Record("a", 1m), Ct));
        var snapshot = sink.Snapshot();
        Assert.True(snapshot.ArithmeticOverflowed);
        Assert.Equal(2, snapshot.Total.RecordsReceived);
        Assert.Equal(0m, snapshot.Total.KnownNumericCostByCurrency["USD"]);
        Assert.Equal(decimal.MaxValue, snapshot.ByModel["a"].KnownNumericCostByCurrency["USD"]);
    }

    [Fact]
    public async Task Timestamp_round_and_operation_do_not_change_the_instance_scope_or_deduplicate()
    {
        var sink = new AggregateUsageSink();
        var record = Record("a", 1m) with { Timestamp = DateTimeOffset.MinValue, Round = 1, AiOperation = new("same-id", "test") };
        await sink.RecordAsync(record, Ct);
        await sink.RecordAsync(record with { Timestamp = DateTimeOffset.MaxValue }, Ct);
        Assert.Equal(2, sink.Snapshot().Total.RecordsReceived);
        Assert.Equal(2m, sink.Snapshot().Total.KnownNumericCostByCurrency["USD"]);
    }

    [Fact]
    public async Task Concurrent_writes_and_snapshots_keep_consistent_counters_and_exact_amounts()
    {
        var sink = new AggregateUsageSink(maxModels: 4);
        var writes = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            for (var n = 0; n < 100; n++)
            {
                await sink.RecordAsync(Record("model-" + worker, .01m) with { InputTokens = 2, CacheWriteInputTokens = 1, TokenSource = UsageTokenSource.Mixed }, Ct);
                if (n % 10 == 0) await Task.Yield();
                var snapshot = sink.Snapshot();
                Assert.Equal(snapshot.Total.RecordsReceived, snapshot.ByModel.Values.Sum(model => model.RecordsReceived));
                Assert.Equal(snapshot.Total.RecordsReceived * .01m, snapshot.Total.KnownNumericCostByCurrency["USD"]);
            }
        }, Ct));
        await Task.WhenAll(writes);
        var total = sink.Snapshot().Total;
        Assert.Equal(400, total.RecordsReceived);
        Assert.Equal(800, total.InputTokens);
        Assert.Equal(400, total.CacheWriteInputTokens);
        Assert.Equal(400, total.MixedSourceRecords);
        Assert.Equal(4m, total.KnownNumericCostByCurrency["USD"]);
    }

    [Fact]
    public async Task Null_cancellation_and_negative_limits_are_refused_without_mutation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AggregateUsageSink(maxModels: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AggregateUsageSink(maxCurrencies: -1));
        var sink = new AggregateUsageSink();
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await sink.RecordAsync(null!, Ct));
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sink.RecordAsync(Record("a", 1m), stopped.Token));
        Assert.Equal(0, sink.Snapshot().Total.RecordsReceived);
        Assert.False(sink.Snapshot().ArithmeticOverflowed);
    }

    private static LlmUsageRecord Record(string model, decimal? cost, string? currency = "USD") =>
        new() { Task = "synthetic-metrics", Model = model, Provider = "metadata-only", Cost = cost, Currency = currency };

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

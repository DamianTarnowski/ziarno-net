using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Batch;
using Ziarno.Budgets;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>The transport replays authentic JSONL; faults are only mutations of metrics and the envelope, with no new model responses.</summary>
public sealed class BatchUsageTests
{
    [Theory]
    // The expected cost is text: (decimal)double in .NET 11 carries the full binary expansion (0.000135 → 0.000135000…0172),
    // while .NET 10 rounded to 15 digits. The multipliers 0.5 and 0.75 are exact in double.
    [InlineData("anthropic", .5, "0.0000905")]
    [InlineData("openai", .5, "0.000135")]
    [InlineData("anthropic", .75, "0.00013575")]
    [InlineData("openai", .75, "0.0002025")]
    public async Task Full_recordings_apply_the_multiplier_once_and_a_rejection_does_not_poison_the_sum(string provider, double multiplier, string expected)
    {
        var run = await Run(provider, multiplier: (decimal)multiplier);
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), run.Results.Cost);
        Assert.Equal(4, run.Records.Count);
        var succeeded = run.Records.Where(record => record.Success).ToArray();
        Assert.Equal(3, succeeded.Length);
        Assert.All(succeeded, record => Assert.Equal(UsageTokenSource.Provider, record.TokenSource));
        var failed = Assert.Single(run.Results.Items, item => !item.Succeeded);
        Assert.Equal(BatchChargeability.NotChargeable, failed.Chargeability);
        Assert.Null(failed.Cost);
        var failure = Assert.Single(run.Records, record => !record.Success);
        Assert.Equal("batch", failure.Operation); Assert.Null(failure.Cost);
        if (provider == "openai") Assert.Equal(19, run.Records.Sum(record => record.ReasoningTokens));
        KnownSum(run);
    }

    [Theory]
    [InlineData("input_tokens")]
    [InlineData("output_tokens")]
    public async Task One_field_and_Total_allow_deriving_exact_counters_without_changing_raw(string missing)
    {
        var rows = BatchUsageReplay.Rows("openai");
        BatchUsageReplay.Usage("openai", rows).Remove(missing);
        var run = await Run("openai", rows);
        var item = Capital(run);
        Assert.Equal(26m / 1_000_000m, item.Cost);
        Assert.Equal(135m / 1_000_000m, run.Results.Cost);
        Assert.Equal(UsageTokenSource.Provider, Assert.Single(run.Records, record => record.InputTokens == 17).TokenSource);
        if (missing == "input_tokens") Assert.Null(item.Response!.Usage!.InputTokenCount);
        else Assert.Null(item.Response!.Usage!.OutputTokenCount);
        KnownSum(run);
    }

    [Theory]
    [InlineData("anthropic", "input_tokens")]
    [InlineData("anthropic", "output_tokens")]
    [InlineData("openai", "input_tokens")]
    [InlineData("openai", "output_tokens")]
    public async Task Missing_field_without_Total_leaves_the_cost_unknown_and_the_rest_known(string provider, string missing)
    {
        var rows = BatchUsageReplay.Rows(provider);
        var usage = BatchUsageReplay.Usage(provider, rows);
        usage.Remove(missing); usage.Remove("total_tokens");
        var run = await Run(provider, rows);
        UnknownCapital(run);
        Assert.Equal(provider == "anthropic" ? 61m / 1_000_000m : 109m / 1_000_000m, run.Spent);
        KnownSum(run);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(24)]
    public async Task Total_only_zero_is_unambiguous_but_a_positive_sum_does_not_determine_the_split(int total)
    {
        var rows = BatchUsageReplay.Rows("openai");
        var usage = BatchUsageReplay.Usage("openai", rows);
        usage.Remove("input_tokens"); usage.Remove("output_tokens"); usage["total_tokens"] = total;
        var run = await Run("openai", rows);
        Assert.Null(Capital(run).Response!.Usage!.InputTokenCount);
        Assert.Null(Capital(run).Response!.Usage!.OutputTokenCount);
        if (total == 0)
        {
            Assert.Equal(0m, Capital(run).Cost);
            Assert.Equal(109m / 1_000_000m, run.Results.Cost);
            Assert.Equal(UsageTokenSource.Provider, Assert.Single(run.Records, record => record.Success && record.InputTokens == 0).TokenSource);
        }
        else UnknownCapital(run);
        KnownSum(run);
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public async Task Explicit_zero_is_Provider_and_a_missing_optional_cache_still_means_zero(string provider)
    {
        var rows = BatchUsageReplay.Rows(provider);
        var usage = BatchUsageReplay.Usage(provider, rows);
        usage["input_tokens"] = 0; usage["output_tokens"] = 0; usage["total_tokens"] = 0;
        usage.Remove("input_tokens_details"); usage.Remove("cache_read_input_tokens");
        usage.Remove("cache_creation_input_tokens"); usage.Remove("cache_creation");
        var run = await Run(provider, rows);
        Assert.Equal(0m, Capital(run).Cost);
        var zero = Assert.Single(run.Records, record => record.Success && record.InputTokens == 0);
        Assert.Equal(UsageTokenSource.Provider, zero.TokenSource); Assert.Equal(0, zero.OutputTokens);
        KnownSum(run);
    }

    [Theory]
    [InlineData("required-string")]
    [InlineData("required-fraction")]
    [InlineData("required-overflow")]
    [InlineData("required-negative")]
    [InlineData("cached-string")]
    [InlineData("written-negative")]
    [InlineData("audio-fraction")]
    [InlineData("details-array")]
    public async Task Explicitly_invalid_number_does_not_vanish_as_a_confirmed_free_zero(string fault)
    {
        var rows = BatchUsageReplay.Rows("openai");
        var usage = BatchUsageReplay.Usage("openai", rows);
        usage["input_tokens"] = 0; usage["output_tokens"] = 0; usage["total_tokens"] = 0;
        switch (fault)
        {
            case "required-string": usage["input_tokens"] = "0"; break;
            case "required-fraction": usage["input_tokens"] = .5m; break;
            case "required-overflow": usage["input_tokens"] = JsonNode.Parse("9223372036854775808"); break;
            case "required-negative": usage["input_tokens"] = -1; break;
            case "cached-string": usage["input_tokens_details"]!["cached_tokens"] = "0"; break;
            case "written-negative": usage["input_tokens_details"]!["cache_write_tokens"] = -1; break;
            case "audio-fraction": usage["input_tokens_details"]!["audio_tokens"] = .5m; break;
            case "details-array": usage["output_tokens_details"] = new JsonArray(); break;
        }
        var run = await Run("openai", rows);
        UnknownCapital(run); KnownSum(run);
    }

    [Theory]
    [InlineData("cache-plus-write")]
    [InlineData("reasoning")]
    [InlineData("input-audio")]
    [InlineData("output-audio")]
    [InlineData("direct-audio")]
    [InlineData("direct-reasoning")]
    [InlineData("total-mismatch")]
    public async Task Contradictory_breakdown_or_Total_does_not_confirm_the_amount(string fault)
    {
        var rows = BatchUsageReplay.Rows("openai");
        var usage = BatchUsageReplay.Usage("openai", rows);
        switch (fault)
        {
            case "cache-plus-write": usage["input_tokens_details"]!["cached_tokens"] = 10; usage["input_tokens_details"]!["cache_write_tokens"] = 10; break;
            case "reasoning": usage["output_tokens_details"]!["reasoning_tokens"] = 8; break;
            case "input-audio": usage["input_tokens_details"]!["audio_tokens"] = 18; break;
            case "output-audio": usage["output_tokens_details"]!["audio_tokens"] = 8; break;
            case "direct-audio": usage["input_audio_tokens"] = 18; break;
            case "direct-reasoning": usage["reasoning_tokens"] = 8; break;
            case "total-mismatch": usage["total_tokens"] = 25; break;
        }
        var run = await Run("openai", rows);
        UnknownCapital(run); KnownSum(run);
    }

    [Fact]
    public async Task Positive_nested_cache_write_cannot_hide_under_a_zero_parent()
    {
        var rows = BatchUsageReplay.Rows("anthropic");
        var usage = BatchUsageReplay.Usage("anthropic", rows);
        usage["input_tokens"] = 0; usage["output_tokens"] = 0;
        usage["cache_creation"]!["ephemeral_5m_input_tokens"] = 1;
        var run = await Run("anthropic", rows);
        UnknownCapital(run); KnownSum(run);
    }

    [Fact]
    public async Task Image_metric_mutation_keeps_the_rate_and_raw_from_the_text_recording()
    {
        // Authentic text JSONL plus a counter mutation only. This checks the bill, not real image inference.
        var rows = BatchUsageReplay.Rows("openai");
        BatchUsageReplay.Usage("openai", rows)["input_tokens_details"]!["image_tokens"] = 10;
        var pricing = new ModelPricing { InputPerMillion = 1m, CachedInputPerMillion = .1m, CacheWriteInputPerMillion = 1.25m,
            OutputPerMillion = 5m, ImageInputPerMillion = 9m, BatchMultiplier = .5m };
        var run = await Run("openai", rows, pricing: pricing);
        Assert.Equal(66m / 1_000_000m, Capital(run).Cost); // (7×1 +10×9 +7×5)×.5.
        Assert.Equal(175m / 1_000_000m, run.Results.Cost);
        Assert.False(Capital(run).Response!.Usage!.AdditionalCounts?.ContainsKey(ZiarnoKeys.ImageInputTokens) == true);
        Assert.Equal(UsageTokenSource.Provider, Assert.Single(run.Records, record => record.InputTokens == 17).TokenSource);
        KnownSum(run);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("string")]
    [InlineData("negative")]
    [InlineData("overflow")]
    public void Unrecognized_envelope_status_is_not_a_confirmed_rejection(string fault)
    {
        var rows = BatchUsageReplay.Rows("openai");
        var envelope = Assert.Single(rows, row => row["custom_id"]!.GetValue<string>() == "stolica")["response"]!.AsObject();
        switch (fault)
        {
            case "missing": envelope.Remove("status_code"); break;
            case "null": envelope["status_code"] = null; break;
            case "string": envelope["status_code"] = "400"; break;
            case "negative": envelope["status_code"] = -1; break;
            case "overflow": envelope["status_code"] = 4294967696L; break; // A cast to int would give 400.
        }
        var parsed = Ziarno.OpenAI.OpenAIBatchProvider.ParseResults(BatchUsageReplay.Jsonl(rows), "capture", "recorded").ToArray();
        var item = Assert.Single(parsed, value => value.CustomId == "stolica");
        Assert.Equal(BatchChargeability.Unknown, item.Chargeability);
        Assert.True(BatchUsageAccounting.Prepare(item, Model()).HasUnknownCost);
    }

    [Fact]
    public void Empty_error_object_is_not_proof_of_no_charge()
    {
        var rows = BatchUsageReplay.Rows("anthropic");
        Assert.Single(rows, row => row["custom_id"]!.GetValue<string>() == "bledne")["result"]!["error"] = new JsonObject();
        var anthropic = Assert.Single(Ziarno.Anthropic.AnthropicBatchProvider.ParseResults(BatchUsageReplay.Jsonl(rows), "capture", "recorded"), value => value.CustomId == "bledne");
        Assert.Equal(BatchChargeability.Unknown, anthropic.Chargeability);
        var error = JsonNode.Parse(BatchUsageReplay.Read("batch-openai-errors.jsonl").Trim())!.AsObject();
        error.Remove("response"); error["error"] = new JsonObject();
        var openai = Assert.Single(Ziarno.OpenAI.OpenAIBatchProvider.ParseResults(error.ToJsonString(), "capture", "recorded"));
        Assert.Equal(BatchChargeability.Unknown, openai.Chargeability);
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public async Task Missing_pricing_does_not_turn_Provider_into_a_confirmed_zero(string provider)
    {
        var run = await Run(provider, priced: false);
        Assert.Null(run.Results.Cost);
        Assert.All(run.Records.Where(record => record.Success), record =>
        {
            Assert.Equal(UsageTokenSource.Provider, record.TokenSource); Assert.Null(record.Cost);
        });
        Assert.Empty(run.Budget.Requests); Assert.Empty(run.Budget.Settled); Assert.Equal(0m, run.Spent);
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public async Task Only_unknown_successes_do_not_cause_a_symbolic_zero_settlement(string provider)
    {
        var rows = BatchUsageReplay.Rows(provider);
        foreach (var row in rows.Where(row => row["custom_id"]!.GetValue<string>() != "bledne"))
            BatchUsageReplay.Body(provider, row).AsObject().Remove("usage");
        var run = await Run(provider, rows);
        Assert.Null(run.Results.Cost);
        Assert.All(run.Records.Where(record => record.Success), record =>
        {
            Assert.Null(record.Cost); Assert.Equal(UsageTokenSource.Unknown, record.TokenSource);
        });
        Assert.Empty(run.Budget.Requests); Assert.Empty(run.Budget.Settled); Assert.Equal(0m, run.Spent);
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public async Task RecordUsage_false_has_no_effects_and_returns_the_same_raw_aliases_and_amounts(string provider)
    {
        var rows = BatchUsageReplay.Rows(provider);
        BatchUsageReplay.Body(provider, Assert.Single(rows, row => row["custom_id"]!.GetValue<string>() == "stolica")).AsObject().Remove("usage");
        var script = BatchUsageReplay.Script(provider, rows);
        await using var server = new FaultyProvider([.. script, .. script, .. script]);
        var budget = new ChatUsageBudget();
        var sink = new BatchUsageCollector();
        await using var host = BatchUsageReplay.Host(server, provider, budget, usageSink: sink);
        using var scope = UsageScope.Begin();
        var batch = host.GetRequiredService<IZiarno>().Batch("partia");
        var first = await batch.GetResultsAsync(BatchUsageReplay.Handle(provider), recordUsage: false, TestContext.Current.CancellationToken);
        Assert.Empty(scope.Records); Assert.Empty(sink.Records); Assert.Empty(budget.Requests); Assert.Empty(budget.Settled);
        var recorded = await batch.GetResultsAsync(BatchUsageReplay.Handle(provider), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(4, scope.Records.Count); Assert.Equal(4, sink.Records.Count); Assert.Single(budget.Requests); Assert.Single(budget.Settled);
        var again = await batch.GetResultsAsync(BatchUsageReplay.Handle(provider), recordUsage: false, TestContext.Current.CancellationToken);
        Assert.Equal(4, scope.Records.Count); Assert.Equal(4, sink.Records.Count); Assert.Single(budget.Requests); Assert.Single(budget.Settled);
        Assert.Null(first.Cost); Assert.Null(recorded.Cost); Assert.Null(again.Cost);
        Assert.Equal(first.Items.Select(item => (item.CustomId, item.Outcome, item.Chargeability, item.Cost)),
            recorded.Items.Select(item => (item.CustomId, item.Outcome, item.Chargeability, item.Cost)));
        Assert.Equal(first.Items.Select(item => (item.CustomId, item.Cost)), again.Items.Select(item => (item.CustomId, item.Cost)));
        Assert.Null(first["stolica"]!.Response!.Usage?.InputTokenCount);
        Assert.Null(again["stolica"]!.Response!.Usage?.InputTokenCount);
        Assert.All(again.Items.Where(item => item.Response is not null), item =>
        {
            Assert.Equal("model", item.Response!.AdditionalProperties![ZiarnoKeys.Model]);
            Assert.Equal("capture", item.Response.AdditionalProperties[ZiarnoKeys.Provider]);
        });
        Assert.Equal(provider == "anthropic" ? 6 : 9, server.Requests.Count);
        Assert.All(server.Requests, request => Assert.Equal("GET", request.Method));
    }

    [Theory]
    [InlineData("anthropic", "missing")]
    [InlineData("openai", "missing")]
    [InlineData("anthropic", "duplicate")]
    [InlineData("openai", "duplicate")]
    [InlineData("anthropic", "empty")]
    [InlineData("openai", "empty")]
    [InlineData("anthropic", "extra")]
    [InlineData("openai", "extra")]
    public async Task Mismatched_count_or_ambiguous_ID_does_not_confirm_the_full_cost(string provider, string fault)
    {
        var rows = BatchUsageReplay.Rows(provider);
        var capital = Assert.Single(rows, row => row["custom_id"]!.GetValue<string>() == "stolica");
        if (fault == "missing") rows.Remove(capital);
        else if (fault == "empty") capital["custom_id"] = "";
        else if (fault == "duplicate") Assert.Single(rows, row => row["custom_id"]!.GetValue<string>() == "kolor")["custom_id"] = "stolica";
        else { var extra = capital.DeepClone().AsObject(); extra["custom_id"] = "extra"; rows.Add(extra); }
        var run = await Run(provider, rows);
        Assert.Null(run.Results.Cost);
        Assert.Equal(fault == "missing" ? 3 : fault == "extra" ? 5 : 4, run.Results.Items.Count);
        if (fault == "duplicate")
        {
            var duplicates = run.Results.Items.Where(item => item.CustomId == "stolica").ToArray();
            Assert.Equal(2, duplicates.Length);
            Assert.All(duplicates, item => { Assert.Null(item.Cost); Assert.Equal(BatchChargeability.Unknown, item.Chargeability); });
            Assert.Null(run.Results["stolica"]); Assert.False(run.Results.TryGet("stolica", out _)); Assert.Null(run.Results.Text("stolica"));
            Assert.Equal(provider == "anthropic" ? 23m / 1_000_000m : 77.5m / 1_000_000m, run.Spent);
        }
        if (fault is "missing" or "extra")
        {
            var marker = Assert.Single(run.Records, record => record.Operation == "abandoned");
            Assert.False(marker.Success); Assert.Null(marker.Cost); Assert.Equal(UsageTokenSource.Unknown, marker.TokenSource);
        }
        KnownSum(run);
    }

    [Fact]
    public async Task Authentic_unprocessed_canceled_items_are_free_of_charge()
    {
        var rows = BatchUsageReplay.Read("batch-anthropic-canceled-results.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        var run = await Run("anthropic", rows, state: BatchUsageReplay.Read("batch-anthropic-cancelled.json"));
        Assert.Equal(0m, run.Results.Cost);
        Assert.All(run.Results.Items, item => Assert.Equal(BatchChargeability.NotChargeable, item.Chargeability));
        Assert.All(run.Records, record => { Assert.False(record.Success); Assert.Equal("batch", record.Operation); Assert.Null(record.Cost); });
        Assert.Empty(run.Budget.Requests); Assert.Empty(run.Budget.Settled);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(99)]
    public void Error_contract_without_Response_does_not_infer_no_charge_from_Kind(int value)
    {
        // Contract metadata only. This is neither JSONL nor a claim about a parser exception after HTTP 200.
        var raw = new ProviderBatchResult("domain", BatchItemOutcome.Failed, null, new LlmException(LlmErrorKind.InvalidRequest, "Domain error of the contract."))
        { Chargeability = (BatchChargeability)value };
        var result = BatchUsageAccounting.Prepare(raw, Model());
        Assert.Null(result.Item.Cost); Assert.False(result.Item.Succeeded);
        Assert.Equal(value is 1 or 2 ? (BatchChargeability)value : BatchChargeability.Unknown, result.Item.Chargeability);
        Assert.Equal(value != 1, result.HasUnknownCost);
        var (id, outcome, response, error) = raw; // The positional constructor and deconstruction are preserved.
        Assert.Equal("domain", id); Assert.Equal(BatchItemOutcome.Failed, outcome); Assert.Null(response); Assert.Same(raw.Error, error);
    }

    [Fact]
    public void Batch_item_with_a_call_cut_off_by_the_limit_fails_and_keeps_its_cost()
    {
        // A recorded response with a call, as the body of a batch line; only the way it ended is changed.
        var body = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "responses-reasoning-function-call.json")))!;
        body["status"] = "incomplete";
        body["incomplete_details"] = new JsonObject { ["reason"] = "max_output_tokens" };
        var line = new JsonObject { ["custom_id"] = "call", ["response"] = new JsonObject { ["status_code"] = 200, ["body"] = body.DeepClone() } };

        var raw = Assert.Single(Ziarno.OpenAI.OpenAIBatchProvider.ParseResults(line.ToJsonString(), "capture", "recorded"));
        var billing = BatchUsageAccounting.Prepare(raw, Model());

        Assert.Equal(BatchItemOutcome.Failed, billing.Item.Outcome);
        Assert.Equal(LlmErrorKind.OutputTruncated, billing.Item.Error!.Kind);
        Assert.True(billing.Item.Cost > 0m);
        Assert.False(billing.HasUnknownCost);
    }

    [Fact]
    public void Older_custom_provider_with_the_default_Unknown_can_return_full_known_usage()
    {
        var captured = Assert.Single(Ziarno.OpenAI.OpenAIBatchProvider.ParseResults(BatchUsageReplay.Read("batch-openai-output.jsonl"), "capture", "recorded"), item => item.CustomId == "stolica");
        var own = new ProviderBatchResult(captured.CustomId, captured.Outcome, captured.Response, captured.Error);
        var billing = BatchUsageAccounting.Prepare(own, Model());
        Assert.Equal(BatchChargeability.Unknown, billing.Item.Chargeability);
        Assert.Equal(UsageTokenSource.Provider, billing.Billing.TokenSource);
        Assert.Equal(26m / 1_000_000m, billing.Item.Cost);
        Assert.False(billing.HasUnknownCost);
    }

    [Fact]
    public void Modality_cache_reasoning_and_multiplier_breakdown_is_not_lost_in_shared_billing()
    {
        // Metric arithmetic without a model response; every number is a component of an independent calculation.
        var usage = new UsageDetails
        {
            InputTokenCount = 100, OutputTokenCount = 40, TotalTokenCount = 140, CachedInputTokenCount = 30, ReasoningTokenCount = 5,
            InputAudioTokenCount = 20, InputTextTokenCount = 70, OutputAudioTokenCount = 10, OutputTextTokenCount = 25,
            AdditionalCounts = new() { [ZiarnoKeys.CacheWriteTokens] = 10, [ZiarnoKeys.ImageInputTokens] = 10,
                [ZiarnoKeys.ImageOutputTokens] = 5, [ZiarnoKeys.CachedAudioInputTokens] = 5, [ZiarnoKeys.CachedImageInputTokens] = 2 },
        };
        var pricing = new ModelPricing { InputPerMillion = 1m, CachedInputPerMillion = .1m, CacheWriteInputPerMillion = 1.25m,
            OutputPerMillion = 5m, AudioInputPerMillion = 2m, CachedAudioInputPerMillion = .2m, AudioOutputPerMillion = 6m,
            ImageInputPerMillion = 3m, CachedImageInputPerMillion = .3m, ImageOutputPerMillion = 7m, BatchMultiplier = .5m };
        var billing = BatchUsageAccounting.Resolve(pricing, usage);
        Assert.Equal(UsageTokenSource.Provider, billing.TokenSource);
        Assert.Equal(163.7m / 1_000_000m, billing.Cost); // (37+2.3+12.5+30+1+24+.6+60+35+125)×.5.
        Assert.Equal(20, billing.Usage.InputAudioTokenCount); Assert.Equal(10, billing.Usage.OutputAudioTokenCount);
        Assert.Equal(5, billing.Usage.ReasoningTokenCount); Assert.Equal(10, ModelPricing.CacheWriteTokens(billing.Usage));
        Assert.NotSame(usage, billing.Usage);
    }

    [Fact]
    public void Lower_bound_and_overflow_do_not_yield_a_confirmed_cost()
    {
        var usage = new UsageDetails { InputTokenCount = 17, OutputTokenCount = 7, TotalTokenCount = 24,
            AdditionalCounts = new() { ["ziarno.internal.chat_known_input_tokens"] = 18 } };
        Assert.Null(BatchUsageAccounting.Resolve(Model().Pricing, usage).Cost);
        usage.AdditionalCounts.Clear(); usage.CachedInputTokenCount = long.MaxValue; usage.AdditionalCounts[ZiarnoKeys.CacheWriteTokens] = 1;
        Assert.Null(BatchUsageAccounting.Resolve(Model().Pricing, usage).Cost);
        usage.CachedInputTokenCount = 0; usage.AdditionalCounts.Clear(); usage.InputTokenCount = long.MaxValue; usage.OutputTokenCount = 1; usage.TotalTokenCount = null;
        Assert.Null(BatchUsageAccounting.Resolve(Model().Pricing, usage).Cost);
    }

    private static BatchItemResult Capital(RunResult run) => Assert.Single(run.Results.Items, item => item.CustomId == "stolica");
    private static void UnknownCapital(RunResult run)
    {
        var item = Capital(run);
        Assert.True(item.Succeeded); Assert.Null(item.Cost); Assert.Null(run.Results.Cost);
        Assert.Equal(BatchChargeability.PotentiallyBillable, item.Chargeability);
        Assert.Null(item.Response!.GetCost());
        Assert.Single(run.Records, record => record.Success && record.TokenSource == UsageTokenSource.Unknown && record.Cost is null);
    }
    private static void KnownSum(RunResult run)
    {
        var known = run.Records.Sum(record => record.Cost ?? 0m);
        Assert.Equal(known, run.Spent);
        Assert.Equal(known, run.Results.Items.Sum(item => item.Cost ?? 0m));
        Assert.All(run.Records, record => { Assert.Equal(BatchUsageReplay.Tenant, record.Tenant); Assert.Equal(BatchUsageReplay.Actor, record.User); });
        if (known > 0) { Assert.Single(run.Budget.Requests); Assert.Equal(known, Assert.Single(run.Budget.Settled)); }
        else { Assert.Empty(run.Budget.Requests); Assert.Empty(run.Budget.Settled); }
    }
    private static async Task<RunResult> Run(string provider, List<JsonObject>? rows = null, bool priced = true, decimal multiplier = .5m, string? state = null, ModelPricing? pricing = null)
    {
        await using var server = new FaultyProvider(BatchUsageReplay.Script(provider, rows ?? BatchUsageReplay.Rows(provider), state));
        var budget = new ChatUsageBudget();
        await using var host = BatchUsageReplay.Host(server, provider, budget, priced, multiplier, pricing);
        using var wrongAmbientPayer = LlmBudget.For(new("ambient-other-tenant", BatchUsageReplay.Actor));
        using var usage = UsageScope.Begin();
        var results = await host.GetRequiredService<IZiarno>().Batch("partia").GetResultsAsync(BatchUsageReplay.Handle(provider), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(provider == "anthropic" ? 2 : 3, server.Requests.Count);
        Assert.All(server.Requests, request => Assert.Equal("GET", request.Method));
        return new(results, usage.Records.ToArray(), budget, budget.Inner.Spent(BatchUsageReplay.Tenant).Today);
    }
    private static ModelRoute Model() => new("model", "capture", "OpenAI", "recorded", null, null, null, null, null, false,
        new() { Currency = "USD", InputPerMillion = 1m, CachedInputPerMillion = .1m, CacheWriteInputPerMillion = 1.25m, OutputPerMillion = 5m });
    private sealed record RunResult(BatchResults Results, IReadOnlyList<LlmUsageRecord> Records, ChatUsageBudget Budget, decimal Spent);
}

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;

namespace Ziarno.Pipeline;

/// <summary>Usage record and cost of every model call (including every tool round and every stream).</summary>
internal sealed class UsageTrackingChatClient(IChatClient innerClient, TaskRoute route, UsageReporter reporter)
    : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var transport = ModelTransportObservation.NewRound(cancellationToken);
        using var transportScope = transport.Enter();

        // This layer runs once per round (below the tool loop, above failover): the layers below inherit the round number, so the record of a
        // hedging loser or of a model abandoned before failover goes to the same round.
        var round = UsageScope.NextRound();
        UsageRounds.Set(round);
        ChatResponse response;
        try
        {
            response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex)
        {
            await reporter.ReportAsync(
                UsageRounds.Stamp(transport.Attribute(reporter.Failure(route, ex, Stopwatch.GetElapsedTime(started), false), 0), round), CancellationToken.None, Budgets.LlmBudget.Resolve(options))
                .ConfigureAwait(false);
            throw;
        }

        CountDroppedBlocksOncePerCall(response.Usage);

        // No cancellation token: the call has already been paid for, and a cancellation right after the response must lose neither it nor the record.
        var record = reporter.Success(
            route, response.AdditionalProperties, response.ModelId, response.Usage, Stopwatch.GetElapsedTime(started), false);
        record = transport.Attribute(record with
        {
            LiteLlmCalls = ModelTransportObservation.ReadLiteLlm(response.AdditionalProperties),
            AuditContentFiltered = response.FinishReason == ChatFinishReason.ContentFilter,
        },
            ModelTransportObservation.Read(response.AdditionalProperties));
        await reporter.ReportAsync(UsageRounds.Stamp(record, round), CancellationToken.None, Budgets.LlmBudget.Resolve(options)).ConfigureAwait(false);

        // Notes of the lower layers for this record; the application does not see them.
        response.AdditionalProperties?.Remove(ChatUsageAccounting.MetadataKey);
        response.AdditionalProperties?.Remove(ModelTransportObservation.MetadataKey);
        response.AdditionalProperties?.Remove(ModelTransportObservation.LiteLlmKey);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        UsageDetails? usage = null;
        string? modelId = null;
        var contentFiltered = false;
        var properties = new AdditionalPropertiesDictionary();
        var transport = ModelTransportObservation.NewRound(cancellationToken);

        // Round number as in the non-streaming variant; after each yield the iterator returns to the caller's context (the AsyncLocal disappears),
        // so it is set before every step and before closing the stream (the "Stop" record is created on closing).
        var round = UsageScope.NextRound();
        UsageRounds.Set(round);
        var updates = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                bool hasNext;
                try
                {
                    UsageRounds.Set(round);
                    using var transportScope = transport.Enter();
                    hasNext = await updates.MoveNextAsync().ConfigureAwait(false);
                }
                catch (LlmException ex)
                {
                    await reporter.ReportAsync(
                        UsageRounds.Stamp(transport.Attribute(reporter.Failure(route, ex, Stopwatch.GetElapsedTime(started), true), 0), round), CancellationToken.None, Budgets.LlmBudget.Resolve(options))
                        .ConfigureAwait(false);
                    throw;
                }

                if (!hasNext)
                {
                    break;
                }

                var update = updates.Current;
                modelId = update.ModelId ?? modelId;
                contentFiltered |= update.FinishReason == ChatFinishReason.ContentFilter;
                if (update.AdditionalProperties is { } extra)
                {
                    if (extra.TryGetValue(ZiarnoKeys.Model, out var model))
                    {
                        properties[ZiarnoKeys.Model] = model;
                    }

                    if (extra.TryGetValue(ZiarnoKeys.Provider, out var provider))
                    {
                        properties[ZiarnoKeys.Provider] = provider;
                    }
                    if (extra.TryGetValue(ChatUsageAccounting.MetadataKey, out var billing))
                    {
                        // The accounting tail of the model cost layer has no content and is meant only for this record.
                        properties[ChatUsageAccounting.MetadataKey] = billing;
                        continue;
                    }
                }

                foreach (var content in update.Contents)
                {
                    if (content is UsageContent usageContent)
                    {
                        CountDroppedBlocksOncePerCall(usageContent.Details);
                        (usage ??= new UsageDetails()).Add(usageContent.Details);
                    }
                }

                yield return update;
            }
        }
        finally
        {
            UsageRounds.Set(round);
            using var transportScope = transport.Enter();
            await updates.DisposeAsync().ConfigureAwait(false);
        }

        var record = reporter.Success(route, properties, modelId, usage, Stopwatch.GetElapsedTime(started), true);
        record = transport.Attribute(record with { AuditContentFiltered = contentFiltered }, 0);
        await reporter.ReportAsync(UsageRounds.Stamp(record, round), CancellationToken.None, Budgets.LlmBudget.Resolve(options)).ConfigureAwait(false);
    }

    /// <summary>
    /// Counts dropped reasoning blocks once per chat call. The provider reports a fingerprint of every block dropped in a request
    /// (<see cref="ZiarnoKeys.ThinkingDroppedBlockPrefix"/>), and every tool round of the same turn sends the same old blocks again, so without
    /// this layer the sum over rounds would count the same block in each round. Here, once per round and after failover and hedging (that is,
    /// only for the winning response), <see cref="ZiarnoKeys.ThinkingDroppedBlocks"/> receives the number of blocks not seen earlier in this
    /// call, and the fingerprint counters are removed from the usage (the application does not see them).
    /// </summary>
    internal static void CountDroppedBlocksOncePerCall(UsageDetails? usage)
    {
        if (usage?.AdditionalCounts is not { } counts)
        {
            return;
        }

        List<string>? keys = null;
        foreach (var key in counts.Keys)
        {
            if (key.StartsWith(ZiarnoKeys.ThinkingDroppedBlockPrefix, StringComparison.Ordinal))
            {
                (keys ??= []).Add(key);
            }
        }

        if (keys is null)
        {
            return;
        }

        foreach (var key in keys)
        {
            counts.Remove(key);
        }

        counts[ZiarnoKeys.ThinkingDroppedBlocks] = UsageScope.CountNewInCall(keys);
    }
}

/// <summary>The reservation and the record use the same embedding valuation, also when missing tokens are estimated.</summary>
internal sealed class UsageTrackingEmbeddingGenerator(
    IEmbeddingGenerator<string, Embedding<float>> innerGenerator,
    EmbeddingRoute route,
    UsageReporter reporter,
    ILogger logger) : DelegatingEmbeddingGenerator<string, Embedding<float>>(innerGenerator)
{
    internal ILlmBudget? Budget { get; init; }
    internal BudgetSubject? DefaultPayer { get; init; }
    internal bool RequirePayer { get; init; }
    internal bool RequirePricing { get; init; }
    internal bool GatewayCostExpected { get; init; }
    private int _warnedMissingPricing;

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        // The caller's list may change during the HTTP call. The record and the budget refer to the same frozen texts.
        var inputs = values.ToArray();
        // The named entry owns its model, like a chat task: the price, the record and the vector space all belong to the configured one. The copy
        // is made before the budget is asked, because the caller's options may change during that wait too.
        options = options?.Clone() ?? new();
        options.ModelId = route.ModelId;

        var estimate = EmbeddingUsageAccounting.Estimate(route, inputs);
        var started = Stopwatch.GetTimestamp();
        var round = ModelTransportObservation.NewRound(cancellationToken);
        using var transportRound = round.Enter();
        using var transport = ModelTransportObservation.Start(base.GetService(typeof(Providers.ModelTransportSupport)) is Providers.ModelTransportSupport);
        BudgetReservation? reservation = null;
        decimal? actual = 0;
        GeneratedEmbeddings<Embedding<float>> result;
        LlmUsageRecord record;
        try
        {
            if (Budget is not null)
                reservation = await BudgetGuard.ReserveModelAsync(
                    Budget, LlmBudget.Subject ?? DefaultPayer, RequirePayer, RequirePricing, GatewayCostExpected, $"Embeddings {route.Name}",
                    "embeddings", route.ModelId, route.Pricing, () => (estimate, 0), 1m, logger, ref _warnedMissingPricing, cancellationToken)
                    .ConfigureAwait(false);

            using (transport.Enter())
                result = await base.GenerateAsync(inputs, options, cancellationToken).ConfigureAwait(false);
            await transport.CompleteSwitchPermitsAsync(logger).ConfigureAwait(false);

            record = reporter.Embeddings(route, result.Usage, Stopwatch.GetElapsedTime(started), estimate, inputs.Length);
            if (transport.ResolveLiteLlmCost(result.Usage, route.Pricing, streaming: false) is { } gatewayCost)
                record = record with { Cost = gatewayCost, Currency = "USD" };
            actual = transport.HasLiteLlm || EmbeddingUsageAccounting.Applies(route)
                ? record.Cost : route.Pricing?.Calculate(result.Usage);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Embedding name, provider and model in the error, also for errors from the budget and model health below this layer.
            if (error is LlmException llm) llm.FillModel(route.Name, route.Provider, route.ModelId);
            await transport.CompleteSwitchPermitsAsync(logger).ConfigureAwait(false);
            var billed = BilledUsage.Take(error);
            var gatewayCost = transport.ResolveLiteLlmCost(null, route.Pricing, streaming: false);
            if ((billed?.InputTokenCount
                ?? (billed?.AdditionalCounts?.TryGetValue(ZiarnoKeys.EmbeddingProviderInputTokens, out var known) == true ? known : null)) is >= 0 and var confirmed)
            {
                // Only the tokens the provider confirmed are charged (zero is an answer too), at the gateway's cost when it is known.
                billed = new UsageDetails { InputTokenCount = confirmed, TotalTokenCount = confirmed };
                var failed = reporter.Embeddings(route, billed, Stopwatch.GetElapsedTime(started), estimate, inputs.Length);
                if (gatewayCost is not null) failed = failed with { Cost = gatewayCost, Currency = "USD" };
                actual = gatewayCost is not null || transport.HasLiteLlm || EmbeddingUsageAccounting.Applies(route)
                    ? failed.Cost : route.Pricing?.Calculate(billed);
                await reporter.ReportAsync(transport.Attribute(failed with
                {
                    Operation = "abandoned", Success = false, Error = (error as LlmException)?.Kind,
                }), CancellationToken.None).ConfigureAwait(false);
            }
            else if (transport.HasLiteLlm)
            {
                // The gateway may have charged before disconnecting. Retain the estimate, as for chat.
                var accepted = transport.HasAcceptedLiteLlm;
                var charged = accepted || transport.HasUnknownLiteLlm;
                var failed = reporter.Embeddings(route, null, Stopwatch.GetElapsedTime(started), estimate, charged ? inputs.Length : 0);
                actual = charged ? gatewayCost ?? failed.Cost : 0m;
                await reporter.ReportAsync(transport.Attribute(failed with
                {
                    // A request the gateway refused cost nothing, so it does not count as an abandoned paid call with an unknown cost.
                    Operation = charged ? "abandoned" : failed.Operation, Success = false, Error = (error as LlmException)?.Kind,
                    Cost = accepted ? actual : null, Currency = gatewayCost is not null ? "USD" : failed.Currency,
                }), CancellationToken.None).ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            if (reservation is not null)
                await BudgetGuard.SettleAsync(Budget!, reservation, actual ?? reservation.Request.EstimatedCost, logger).ConfigureAwait(false);
        }
        record = transport.Attribute(record);
        await reporter.ReportAsync(record, CancellationToken.None)
            .ConfigureAwait(false);
        return result;
    }
}

/// <summary>
/// Retries for embeddings; the same rules as for chat. A retry sends only the texts without a vector, and the usage of the result also
/// covers the batches from failed attempts. When the call ends with an error, the usage of the finished batches travels with it.
/// </summary>
internal sealed class RetryingEmbeddingGenerator(
    IEmbeddingGenerator<string, Embedding<float>> innerGenerator,
    RetryOptions retry) : DelegatingEmbeddingGenerator<string, Embedding<float>>(innerGenerator)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var inputs = values as IList<string> ?? [.. values];
        Embedding<float>?[]? done = null;      // vectors from failed attempts
        List<UsageDetails> paid = [];
        int[] missing = [];
        for (var attempt = 0; ; attempt++)
        {
            var pending = done is null ? inputs : [.. missing.Select(i => inputs[i])];
            TimeSpan delay;
            try
            {
                var result = await base.GenerateAsync(pending, options, cancellationToken).ConfigureAwait(false);
                return done is null ? result : Merge(result);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (PartialEmbeddings.Take(ex, pending.Count) is { } known)
                {
                    if (known.Usage is { } used) paid.Add(used);
                    if (Fits(known.Vectors))
                    {
                        // The retry limit concerns consecutive attempts without progress; a long document does not fail after a few errors spread along the way.
                        if (known.Vectors.Any(static v => v is not null)) attempt = 0;
                        Keep(known.Vectors);
                    }
                }

                if (ex is not LlmException error || !RetryPolicy.ShouldRetry(error, attempt, retry, out delay))
                {
                    AttachPaid(ex);
                    throw;
                }
            }

            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                AttachPaid(ex);
                throw;
            }
        }

        void AttachPaid(Exception error)
        {
            if (paid.Count > 0) BilledUsage.Attach(error, Total(paid));
        }

        // The vectors of one result are compared with each other, so those of all attempts must have one width.
        bool Fits(IEnumerable<Embedding<float>?> vectors) =>
            done?.FirstOrDefault(static v => v is not null)?.Vector.Length is not { } width || vectors.All(v => v is null || v.Vector.Length == width);

        void Keep(IReadOnlyList<Embedding<float>?> vectors)
        {
            var first = done is null;
            done ??= new Embedding<float>?[inputs.Count];
            for (var i = 0; i < vectors.Count; i++)
            {
                done[first ? i : missing[i]] = vectors[i];
            }

            missing = [.. Enumerable.Range(0, done.Length).Where(i => done[i] is null)];
        }

        GeneratedEmbeddings<Embedding<float>> Merge(GeneratedEmbeddings<Embedding<float>> last)
        {
            paid.Add(last.Usage ?? new UsageDetails());
            if (last.Count != missing.Length)
            {
                throw new LlmException(LlmErrorKind.ServerError, $"Embeddings: {last.Count} vectors for {missing.Length} texts.");
            }

            if (!Fits(last))
            {
                throw new LlmException(LlmErrorKind.ServerError, "Embeddings: a retry returned vectors with a different number of dimensions.");
            }

            Keep(last);
            return new(done!.Select(v => v!)) { Usage = Total(paid), AdditionalProperties = last.AdditionalProperties };
        }
    }

    /// <summary>The generator below belongs to the provider's client cache, which disposes it.</summary>
    protected override void Dispose(bool disposing)
    {
    }

    /// <summary>Sum of the attempts. When one of them lacks a counter, the known part stays as the lower bound of the estimate (as with batches).</summary>
    private static UsageDetails Total(IReadOnlyList<UsageDetails> parts)
    {
        var reported = parts.Any(u => u.InputTokenCount is not null || u.AdditionalCounts?.ContainsKey(ZiarnoKeys.EmbeddingProviderInputTokens) == true);
        var known = parts.Aggregate(0L, (sum, u) => Add(sum, u.InputTokenCount ?? u.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.EmbeddingProviderInputTokens) ?? 0));
        var usage = new UsageDetails
        {
            InputTokenCount = parts.All(u => u.InputTokenCount is not null) ? known : null,
            TotalTokenCount = parts.All(u => u.TotalTokenCount is not null) ? parts.Aggregate(0L, (sum, u) => Add(sum, u.TotalTokenCount!.Value)) : null,
        };
        if (usage.InputTokenCount is null && reported)
        {
            usage.AdditionalCounts = new() { [ZiarnoKeys.EmbeddingProviderInputTokens] = known };
        }

        return usage;
    }

    private static long Add(long left, long right) => right > long.MaxValue - left ? long.MaxValue : left + right;
}

/// <summary>
/// State of an embedding generator in <see cref="IZiarno.ModelStatuses"/> (as "embeddings:name"). Retrieval and memory do not work without
/// embeddings, and their outage (e.g. disabled Vertex billing) would otherwise be visible only in the logs. There is no circuit breaker,
/// because embeddings have no fallback models.
/// </summary>
internal sealed class HealthEmbeddingGenerator(
    IEmbeddingGenerator<string, Embedding<float>> innerGenerator,
    string alias,
    ModelHealth health) : DelegatingEmbeddingGenerator<string, Embedding<float>>(innerGenerator)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await base.GenerateAsync(values, options, cancellationToken).ConfigureAwait(false);
            health.Success(alias);
            return result;
        }
        catch (LlmException ex)
        {
            health.Failure(alias, ex, breaker: false);
            throw;
        }
    }
}

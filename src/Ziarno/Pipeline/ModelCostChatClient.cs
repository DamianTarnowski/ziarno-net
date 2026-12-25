using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;
using Ziarno.Tokens;

namespace Ziarno.Pipeline;

/// <summary>
/// Cost of a single model call (a per-model layer, so every tool round and every fallback model is counted separately, with its own
/// pricing): reserves the budget before the call and settles it afterwards, and for an interrupted call writes an <c>abandoned</c> usage
/// record with the same cost that the budget settled. Interrupted means: cancelled (the caller gave up, "Stop" in a chat, a hedging
/// loser), no response within the timeout, or a stream that broke or was abandoned before its end. The provider already has the request
/// then and usually charges its input (and the generated text), while the record layer above failover has nothing to build a record from;
/// without this layer the budget and the usage table would diverge. A normal completion is recorded higher up
/// (<see cref="UsageTrackingChatClient"/>); a rejection by the provider (400, 429, 5xx before the first chunk) costs zero and has no
/// record. Without a budget or a payer, only the interruption record is written. Token estimates come from the model's counter (a tokenizer
/// or the ratios of the model family with calibration), and the provider's usage after a normal completion calibrates the model's estimate.
/// </summary>
internal sealed partial class ModelCostChatClient(
    IChatClient inner, ModelRoute model, TaskRoute route, UsageReporter? reporter, ILlmBudget? budget, BudgetSubject? defaultSubject, ILogger logger,
    TokenEstimator estimator)
    : DelegatingChatClient(inner)
{
    /// <summary>Maximum number of generated characters kept to estimate the output of an interrupted stream; longer text is estimated proportionally.</summary>
    internal const int OutputSampleChars = 32_768;

    /// <summary>Output limit assumed for the estimate when neither the call nor the model sets one.</summary>
    internal const int DefaultOutputTokens = 2048;

    /// <summary>A call without a payer fails instead of proceeding without a budget (<see cref="BudgetOptions.RequireSubject"/>).</summary>
    public bool RequireSubject { get; init; }
    internal bool RequirePricing { get; init; }
    internal bool GatewayCostExpected { get; init; }
    private int _warnedMissingPricing;

    /// <summary>
    /// The progress knows every request of Anthropic, but only the rejected answers of Gemini and the retried attempts of the other providers.
    /// An interrupted current attempt that is not counted there has to be added separately, by the same rules as a call without earlier attempts.
    /// </summary>
    private bool MissesInterruptedAttempt(ProviderUsageProgress progress, Exception? failure, bool sawUpdate, ModelTransportObservation.Counter transport) =>
        !string.Equals(model.ProviderType, "Anthropic", StringComparison.OrdinalIgnoreCase)
        && !progress.CurrentAttemptCounted
        && (sawUpdate || ((failure is null or OperationCanceledException or LlmException { Kind: LlmErrorKind.Timeout } || transport.LastLiteLlmMayBeCharged)
            && !RetryingChatClient.CancelledBetweenAttempts(failure)));

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        RequireAgentPin();
        cancellationToken.ThrowIfCancellationRequested();   // nothing was sent, so there is nothing to reserve or charge
        using var transport = ModelTransportObservation.Start(base.GetService(typeof(Providers.ModelTransportSupport)) is Providers.ModelTransportSupport,
            model.LiteLlmPin);
        var history = messages as IList<ChatMessage> ?? [.. messages];
        var accounting = ChatUsageAccounting.Applies(model);
        var estimatedInput = accounting ? estimator.EstimateForBudget(history, options) : (long?)null;
        var reservedOutput = OutputReservation(options);
        long EstimatedInput() => estimatedInput ??= estimator.EstimateForBudget(history, options);
        var reservation = await ReserveAsync(history, options, cancellationToken, estimatedInput).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        decimal? actual = 0;
        var progress = new ProviderUsageProgress(model.Provider, model.ModelId, reporter);
        using var observed = progress.Enter();
        try
        {
            ChatResponse response;
            using (transport.Enter())
                response = await base.GetResponseAsync(history, options, cancellationToken).ConfigureAwait(false);
            transport.MarkAnswered();
            await transport.CompleteSwitchPermitsAsync(logger).ConfigureAwait(false);
            var prior = progress.HasAccepted
                ? progress.FailedUsage(model, EstimatedInput(), reservedOutput, 0, 0, previousOnly: true, transport.HasLiteLlm) : null;
            // A provider of the application that does not count tokens: without an estimate every call would cost 0 and a budget would never end.
            var unreported = !accounting && ChatUsageAccounting.LacksCounters(model.Pricing, response.Usage);
            if (accounting || unreported || prior is not null || progress.ReturnedSeveral)
            {
                var inputEstimate = accounting || unreported ? EstimatedInput() : 0;
                var outputEstimate = accounting ? reservedOutput
                    : unreported || progress.ReturnedSeveral ? estimator.EstimateForBudget([.. response.Messages], null) : 0;
                var billing = ChatUsageAccounting.Resolve(model, response.Usage, inputEstimate, outputEstimate, transport.HasLiteLlm);
                var inputConfirmed = billing.InputConfirmed;
                var direct = transport.ResolveLiteLlmCost(response.Usage, model.Pricing, streaming: false);
                if (((direct is null && billing.Cost is not null) || progress.HasBilledAttempts)
                    && progress.Returned(model, billing, inputEstimate, outputEstimate, transport.HasLiteLlm) is { } byRequest)
                    billing = byRequest;
                if (direct is { } gatewayCost)
                    billing = billing with { Cost = gatewayCost, Currency = "USD" };
                if (prior is { } earlier)
                    billing = ProviderUsageProgress.Combine(earlier, billing);
                actual = billing.Cost;
                ChatUsageAccounting.Stamp(response.AdditionalProperties ??= [], billing);
                if (inputConfirmed) Calibrate(history, options, response.Usage);
            }
            else
            {
                actual = Cost(response.Usage);
                Calibrate(history, options, response.Usage);
            }
            transport.Transfer(response.AdditionalProperties ??= []);
            return response;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Segments already received remain chargeable even when the last HTTP call or building the response fails.
            var billed = BilledUsage.Take(ex);
            await transport.CompleteSwitchPermitsAsync(logger).ConfigureAwait(false);
            if (progress.HasAccepted
                && progress.FailedUsage(model, EstimatedInput(), reservedOutput, 0, 0, previousOnly: false, transport.HasLiteLlm) is { } partial)
            {
                if (billed is not null)
                    partial = ProviderUsageProgress.Combine(partial, ChatUsageAccounting.Resolve(model, billed, EstimatedInput(), reservedOutput, transport.HasLiteLlm));
                else if (MissesInterruptedAttempt(progress, ex, sawUpdate: false, transport))
                    partial = ProviderUsageProgress.Combine(partial, ChatUsageAccounting.Resolve(model, null, EstimatedInput(), 0, transport.HasLiteLlm));
                if (transport.ResolveLiteLlmCost(null, model.Pricing, streaming: false) is { } gatewayCost)
                    partial = partial with { Cost = gatewayCost, Currency = "USD" };
                actual = partial.Cost;
                await ReportObservedInterruptedAsync(partial, progress.ProviderModel, (ex as LlmException)?.Kind, false, started, options, transport).ConfigureAwait(false);
            }
            else if (billed is not null)
            {
                // The whole response arrived and the provider charged for it, but Ziarno rejected it (a tool call cut off by the limit).
                var charge = ChatUsageAccounting.Resolve(model, billed, EstimatedInput(), reservedOutput, transport.HasLiteLlm);
                if (transport.ResolveLiteLlmCost(billed, model.Pricing, streaming: false) is { } gatewayCost)
                    charge = charge with { Cost = gatewayCost, Currency = "USD" };
                actual = charge.Cost;
                await ReportObservedInterruptedAsync(charge, null, (ex as LlmException)?.Kind, false, started, options, transport).ConfigureAwait(false);
            }
            else if (transport.HasAcceptedLiteLlm || transport.HasUnknownLiteLlm
                || (ex is OperationCanceledException or LlmException { Kind: LlmErrorKind.Timeout } && !RetryingChatClient.CancelledBetweenAttempts(ex)))
            {
                var usage = new UsageDetails { InputTokenCount = EstimatedInput(), OutputTokenCount = 0 };
                var gatewayCost = transport.ResolveLiteLlmCost(null, model.Pricing, streaming: false);
                actual = gatewayCost ?? model.Pricing?.Calculate(usage);
                await ReportInterruptedAsync(usage, UsageTokenSource.Estimate, (ex as LlmException)?.Kind, streaming: false,
                    actual, gatewayCost is not null ? "USD" : model.Pricing?.Currency, started, options, transport).ConfigureAwait(false);
            }
            throw;
        }
        finally
        {
            if (reservation is not null)
            {
                await SettleAsync(reservation, actual ?? reservation.Request.EstimatedCost).ConfigureAwait(false);
            }
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        RequireAgentPin();
        cancellationToken.ThrowIfCancellationRequested();   // nothing was sent, so there is nothing to reserve or charge
        using var transport = ModelTransportObservation.Start(base.GetService(typeof(Providers.ModelTransportSupport)) is Providers.ModelTransportSupport,
            model.LiteLlmPin);
        var history = messages as IList<ChatMessage> ?? [.. messages];
        var accounting = ChatUsageAccounting.Applies(model);
        var estimatedInput = accounting ? estimator.EstimateForBudget(history, options) : (long?)null;
        var reservedOutput = OutputReservation(options);
        long EstimatedInput() => estimatedInput ??= estimator.EstimateForBudget(history, options);
        var reservation = await ReserveAsync(history, options, cancellationToken, estimatedInput).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        var usage = new UsageDetails();
        var sawUsage = false;
        var sawUpdate = false;
        var sawFinish = false;
        var providerCompleted = false;
        var enumerationCompleted = false;
        var inputConfirmed = false;
        ChatAccounting? billing = null;
        Exception? failure = null;
        var output = new OutputText();   // of the current request
        var answer = new OutputText();
        var sampledRequest = 0L;
        var progress = new ProviderUsageProgress(model.Provider, model.ModelId, reporter);
        IAsyncEnumerator<ChatResponseUpdate>? updates = null;

        // The cost of a finished answer, the same when the caller reads the stream to its end and when it stops at the last update. Null when the
        // price list alone tells it.
        ChatAccounting? Finished()
        {
            var prior = progress.HasAccepted
                ? progress.FailedUsage(model, EstimatedInput(), reservedOutput, 0, 0, previousOnly: true, transport.HasLiteLlm) : null;
            var unreported = !accounting && ChatUsageAccounting.LacksCounters(model.Pricing, sawUsage ? usage : null);
            if (!accounting && !unreported && prior is null && !progress.ReturnedSeveral)
            {
                return null;
            }

            var inputEstimate = accounting || unreported ? EstimatedInput() : 0;
            var outputEstimate = accounting ? reservedOutput : unreported || progress.ReturnedSeveral ? answer.Estimate(estimator) : 0;
            var charge = ChatUsageAccounting.Resolve(model, sawUsage ? usage : null, inputEstimate, outputEstimate, transport.HasLiteLlm);
            inputConfirmed = charge.InputConfirmed;
            var direct = transport.ResolveLiteLlmCost(sawUsage ? usage : null, model.Pricing, streaming: true);
            if (((direct is null && charge.Cost is not null) || progress.HasBilledAttempts)
                && progress.Returned(model, charge, inputEstimate, outputEstimate, transport.HasLiteLlm) is { } byRequest)
                charge = byRequest;
            if (direct is { } gatewayCost)
                charge = charge with { Cost = gatewayCost, Currency = "USD" };
            return prior is { } earlier ? ProviderUsageProgress.Combine(earlier, charge) : charge;
        }

        void Sample(string? text)
        {
            output.Append(text);
            answer.Append(text);
        }

        try
        {
            try
            {
                try
                {
                    using var observed = progress.Enter();
                    using var transportScope = transport.Enter();
                    updates = base.GetStreamingResponseAsync(history, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
                }
                catch (Exception ex) { failure = ex; throw; }
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        using var observed = progress.Enter();
                        using var transportScope = transport.Enter();
                        hasNext = await updates.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                        throw;
                    }

                    if (!hasNext)
                    {
                        break;
                    }

                    sawUpdate = true;
                    var update = updates.Current;
                    if (progress.CurrentRequest != sampledRequest)
                    {
                        sampledRequest = progress.CurrentRequest;
                        output = new OutputText();
                    }
                    sawFinish |= update.FinishReason is not null;
                    foreach (var content in update.Contents)
                    {
                        if (content is UsageContent { Details: { } details })
                        {
                            usage.Add(details);
                            sawUsage = true;
                        }
                        else if (content is TextContent text)
                        {
                            Sample(text.Text);
                        }
                        else if (content is TextReasoningContent reasoning)
                        {
                            Sample(reasoning.Text);
                        }
                        else if (content is FunctionCallContent call)
                        {
                            // A tool call is generated output too (arguments can be long).
                            Sample(call.Name);
                            Sample(Providers.ZiarnoJson.SerializeArguments(call.Arguments));
                        }
                    }

                    yield return update;
                }

                if (sawFinish)
                {
                    transport.MarkAnswered();
                    await transport.CompleteSwitchPermitsAsync(logger).ConfigureAwait(false);
                }

                billing = Finished();
                providerCompleted = true;
                if (billing is { } settled)
                {
                    var properties = new AdditionalPropertiesDictionary();
                    ChatUsageAccounting.Stamp(properties, settled);
                    // Not UsageContent: ToChatResponseAsync must preserve the absence of provider counters.
                    yield return new ChatResponseUpdate { AdditionalProperties = properties };
                }
            }
            finally
            {
                using var observed = progress.Enter();
                try
                {
                    using var transportScope = transport.Enter();
                    if (updates is not null) await updates.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (failure is not null && ex is not OutOfMemoryException)
                {
                    LogDisposeFailed(logger, model.ModelAlias, ex.GetType().Name);
                }
                catch (Exception ex) { failure = ex; throw; }
            }
            enumerationCompleted = true;
        }
        finally
        {
            // An enumerator abandoned without DisposeAsync never gets here; await foreach (and every Ziarno layer) disposes it.
            decimal? actual;
            var (billed, received, answered) = failure is null ? default : BilledUsage.TakeAll(failure);
            received ??= failure is null or OperationCanceledException && !sawUsage ? progress.Unread : null;
            if (received is not null)
            {
                usage.Add(received);
                sawUsage = true;
            }

            // An application's own provider returned the whole answer, and the caller stopped at its last update.
            var stoppedAtEnd = !providerCompleted && !accounting && failure is null && sawFinish && progress.HasReturned;
            if (stoppedAtEnd && !sawUsage && progress.ReturnedUsage is { } told)
            {
                usage.Add(told);
                sawUsage = true;
            }

            if (sawFinish || answered) transport.MarkAnswered();
            await transport.CompleteSwitchPermitsAsync(logger).ConfigureAwait(false);
            if (providerCompleted)
            {
                // Normal end: the layer above failover writes the record from the same usage, so the budget counts the same.
                actual = billing is { } completedBilling ? completedBilling.Cost : model.Pricing?.Calculate(usage);
                if (!enumerationCompleted && billing is { } abandonedBilling)
                {
                    // The consumer stopped after the settlement tail, before the round layer managed to record the success.
                    await ReportCompletedAbandonedAsync(abandonedBilling, started, options, transport).ConfigureAwait(false);
                }
                if (sawUsage && (!accounting || inputConfirmed))
                {
                    Calibrate(history, options, usage);
                }
            }
            else if (stoppedAtEnd && Finished() is { } complete)
            {
                actual = complete.Cost;
                await ReportObservedInterruptedAsync(complete, progress.ProviderModel, null, true, started, options, transport).ConfigureAwait(false);
            }
            else if (progress.HasAccepted && progress.FailedUsage(model, EstimatedInput(), reservedOutput, output.Estimate(estimator), sampledRequest,
                         previousOnly: false, transport.HasLiteLlm) is { } partial)
            {
                if (billed is not null)
                    partial = ProviderUsageProgress.Combine(partial, ChatUsageAccounting.Resolve(model, billed, EstimatedInput(), reservedOutput, transport.HasLiteLlm));
                else if (MissesInterruptedAttempt(progress, failure, sawUpdate || sawUsage, transport))
                    partial = ProviderUsageProgress.Combine(partial, ChatUsageAccounting.Resolve(
                        model, sawUsage ? usage : null, EstimatedInput(), output.Estimate(estimator), transport.HasLiteLlm));
                actual = partial.Cost;
                await ReportObservedInterruptedAsync(partial, progress.ProviderModel, (failure as LlmException)?.Kind, true, started, options, transport).ConfigureAwait(false);
            }
            else if (billed is not null)
            {
                var charge = ChatUsageAccounting.Resolve(model, billed, EstimatedInput(), reservedOutput, transport.HasLiteLlm);
                if (transport.ResolveLiteLlmCost(billed, model.Pricing, streaming: true) is { } gatewayCost)
                    charge = charge with { Cost = gatewayCost, Currency = "USD" };
                actual = charge.Cost;
                await ReportObservedInterruptedAsync(charge, null, (failure as LlmException)?.Kind, true, started, options, transport).ConfigureAwait(false);
            }
            else if (!sawUpdate && !sawUsage && !transport.HasAcceptedLiteLlm && !transport.HasUnknownLiteLlm
                && (failure is not (null or OperationCanceledException or LlmException { Kind: LlmErrorKind.Timeout })
                    || RetryingChatClient.CancelledBetweenAttempts(failure)))
            {
                // An error before the first chunk (400, 429, 5xx after retries, another exception): the provider generated nothing and a rejected request
                // is not charged; the same rule as without streaming (an estimate only on cancellation and timeout).
                actual = 0;
            }
            else if (sawFinish && sawUsage && (accounting || ChatUsageAccounting.LacksCounters(model.Pricing, usage)))
            {
                // The caller stopped just before the end of the stream: the provider's usage is final, so it is settled as after a normal end.
                var charge = ChatUsageAccounting.Resolve(
                    model, usage, EstimatedInput(), accounting ? reservedOutput : output.Estimate(estimator), transport.HasLiteLlm);
                if (transport.ResolveLiteLlmCost(usage, model.Pricing, streaming: true) is { } gatewayCost)
                    charge = charge with { Cost = gatewayCost, Currency = "USD" };
                actual = charge.Cost;
                await ReportObservedInterruptedAsync(charge, null, (failure as LlmException)?.Kind, true, started, options, transport).ConfigureAwait(false);
            }
            else
            {
                // Interrupted: "Stop", a hedging loser, broken after the first chunk, timeout. The usage is whatever the provider managed to report, with
                // the missing parts estimated: input from the request length, output from the generated text. After a chunk with a finish reason the
                // provider's usage is already final.
                var final = sawFinish && sawUsage;
                var interrupted = final
                    ? usage
                    : Interrupted(usage, sawUsage, EstimatedInput(), output.Estimate(estimator));
                var gatewayCost = transport.ResolveLiteLlmCost(final ? usage : null, model.Pricing, streaming: true);
                var charge = ChatUsageAccounting.UsingTariff(interrupted, transport.HasLiteLlm);
                actual = gatewayCost ?? model.Pricing?.Calculate(charge);
                // Token source, decided by the numbers that went into the record: input from the provider when it was reported; output from the provider
                // when its number did not yield to the estimate from the generated text (stream flags do not tell whether the usage fields were filled in).
                var inputReported = sawUsage && usage.InputTokenCount is > 0;
                var outputReported = sawUsage && usage.OutputTokenCount is { } reportedOutput && reportedOutput >= (interrupted.OutputTokenCount ?? 0);
                var source = final || (inputReported && outputReported) ? UsageTokenSource.Provider
                    : inputReported || outputReported ? UsageTokenSource.Mixed
                    : UsageTokenSource.Estimate;
                await ReportInterruptedAsync(interrupted, source, (failure as LlmException)?.Kind, streaming: true,
                    actual, gatewayCost is not null ? "USD" : model.Pricing?.Currency, started, options, transport).ConfigureAwait(false);
            }

            if (reservation is not null)
            {
                await SettleAsync(reservation, actual ?? reservation.Request.EstimatedCost).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Usage of an interrupted stream: what the provider managed to report (e.g. Anthropic reports the input at the start of the stream),
    /// completed with an estimate: what a reported total does not tell (<see cref="ChatUsageAccounting.SplitTotal"/>), input from the request length
    /// when it was missing, output not lower than the generated text.
    /// </summary>
    internal static UsageDetails Interrupted(UsageDetails seen, bool sawUsage, long estimatedInput, long estimatedOutput)
    {
        var usage = new UsageDetails();
        if (sawUsage)
        {
            usage.Add(seen);
        }

        ChatUsageAccounting.SplitTotal(usage, estimatedInput);
        usage.InputTokenCount = usage.InputTokenCount is > 0 || usage.TotalTokenCount is > 0 ? usage.InputTokenCount : estimatedInput;
        usage.OutputTokenCount = Math.Max(usage.OutputTokenCount ?? 0, estimatedOutput);
        return usage;
    }

    private long OutputReservation(ChatOptions? options) => options?.MaxOutputTokens ?? model.MaxOutputTokens ?? DefaultOutputTokens;

    private void RequireAgentPin()
    {
        if (model.LiteLlmPin is null && Providers.LiteLlmPinnedRequest.AgentStepPin.Required(route.Task))
            throw Providers.LiteLlmCatalogEntry.Refused("The durable run has a recorded LiteLLM revision and requires a pinned model.");
    }

    private async ValueTask<BudgetReservation?> ReserveAsync(IList<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken,
        long? estimatedInput = null)
    {
        if (budget is null)
        {
            return null;
        }
        // Reserve at the fast-mode rate for every Anthropic request that asks for fast: only the provider's table (AnthropicModels) knows whether
        // the model has it. An excessive reservation for a model without fast mode is returned at settlement by actual usage.
        var fastRequested = string.Equals(model.ProviderType, "Anthropic", StringComparison.OrdinalIgnoreCase)
            ? Setting(ZiarnoKeys.Speed) is "fast"
            : Setting("service_tier") is "fast" or "priority";
        var multiplier = fastRequested && model.Pricing is { } pricing ? pricing.FastRate : 1m;
        return await BudgetGuard.ReserveModelAsync(
            budget, LlmBudget.Resolve(options) ?? defaultSubject, RequireSubject, RequirePricing, GatewayCostExpected,
            $"Call to model {model.ModelAlias} (task {route.Task})", route.Task,
            model.ModelAlias, model.Pricing,
            () => (estimatedInput ?? estimator.EstimateForBudget(messages, options), OutputReservation(options)),
            multiplier, logger, ref _warnedMissingPricing, cancellationToken)
            .ConfigureAwait(false);

        string? Setting(string key) =>
            options?.AdditionalProperties?.TryGetValue(key, out var value) == true ? value?.ToString()?.Trim().ToLowerInvariant() : null;
    }

    private ValueTask SettleAsync(BudgetReservation reservation, decimal actual) => BudgetGuard.SettleAsync(budget!, reservation, actual, logger);

    private decimal Cost(UsageDetails? usage) => model.Pricing?.Calculate(usage) ?? 0;

    private async ValueTask ReportObservedInterruptedAsync(ChatAccounting billing, string? providerModel, LlmErrorKind? error,
        bool streaming, long started, ChatOptions? options, ModelTransportObservation.Counter transport)
    {
        if (reporter is null) return;
        try
        {
            var record = reporter.Interrupted(route, model, billing.ToUsage(), streaming, error, Stopwatch.GetElapsedTime(started)) with
            {
                TokenSource = billing.Source, Cost = billing.Cost, Currency = billing.Currency,
                ProviderModelId = providerModel ?? model.ModelId,
            };
            await reporter.ReportAsync(transport.Attribute(record), CancellationToken.None, LlmBudget.Resolve(options)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { LogReportFailed(logger, model.ModelAlias, LoggedException.From(ex)); }
    }

    private async ValueTask ReportCompletedAbandonedAsync(ChatAccounting billing, long started, ChatOptions? options, ModelTransportObservation.Counter transport)
    {
        if (reporter is null) return;
        try
        {
            var record = reporter.Interrupted(route, model, billing.ToUsage(), true, null, Stopwatch.GetElapsedTime(started)) with
            {
                TokenSource = billing.Source, Cost = billing.Cost, Currency = billing.Currency,
            };
            await reporter.ReportAsync(transport.Attribute(record), CancellationToken.None, LlmBudget.Resolve(options)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogReportFailed(logger, model.ModelAlias, LoggedException.From(ex));
        }
    }

    /// <summary>
    /// Record of an interrupted call (<c>Operation = "abandoned"</c>, <c>Success = false</c>) with the cost of the same usage that the budget
    /// settles. No cancellation token is used (the call has already cost money); a sink error does not change the call's exception.
    /// </summary>
    private async ValueTask ReportInterruptedAsync(
        UsageDetails usage, UsageTokenSource source, LlmErrorKind? error, bool streaming, decimal? cost, string? currency, long started,
        ChatOptions? options, ModelTransportObservation.Counter transport)
    {
        if (reporter is null)
        {
            return;
        }

        try
        {
            await reporter.ReportAsync(
                transport.Attribute(reporter.Interrupted(route, model, usage, streaming, error, Stopwatch.GetElapsedTime(started)) with
                { TokenSource = source, Cost = cost, Currency = currency }),
                CancellationToken.None, LlmBudget.Resolve(options))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogReportFailed(logger, model.ModelAlias, LoggedException.From(ex));
        }
    }

    /// <summary>The provider's input usage calibrates the model's estimate (only a ratio-based estimate; a tokenizer does not need it).</summary>
    private void Calibrate(IList<ChatMessage> history, ChatOptions? options, UsageDetails? usage)
    {
        if (usage?.InputTokenCount is > 0 and var reported)
        {
            estimator.Observe(history, options, reported);
        }
    }

    /// <summary>
    /// Generated text of an interrupted stream, used to estimate the output: the first <see cref="OutputSampleChars"/> characters go through
    /// the model's counter, the rest is proportional to the length (very long answers are not kept in memory).
    /// </summary>
    private sealed class OutputText
    {
        private readonly System.Text.StringBuilder _sample = new();
        private long _chars;

        public void Append(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            _chars += text.Length;
            if (_sample.Length < OutputSampleChars)
            {
                var take = Math.Min(text.Length, OutputSampleChars - _sample.Length);
                if (take < text.Length && take > 0 && char.IsHighSurrogate(text[take - 1]))
                {
                    take--;   // do not split a surrogate pair (emoji): the tokenizer would get a lone half
                }

                _sample.Append(text, 0, take);
            }
        }

        public long Estimate(TokenEstimator estimator)
        {
            if (_chars == 0)
            {
                return 0;
            }

            var tokens = estimator.EstimateText(_sample.ToString());
            return _chars == _sample.Length ? tokens : (long)Math.Ceiling(tokens * (_chars / (double)_sample.Length));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "the record of the interrupted call to {Model} did not reach the usage sinks")]
    private static partial void LogReportFailed(ILogger logger, string model, LoggedException exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "closing the stream of {Model} reported {FailureType}; the original error was kept")]
    private static partial void LogDisposeFailed(ILogger logger, string model, string failureType);
}

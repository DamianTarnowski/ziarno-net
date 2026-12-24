using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Providers;

namespace Ziarno.Pipeline;

/// <summary>
/// The primary model and its fallbacks: on an outage, overload or exhausted limit it moves to the next one. Models that fail repeatedly are
/// skipped for a while (circuit breaker). A stream switches only before the first chunk, so the user never gets an answer stitched
/// together from two models. Every candidate call is told whether there is still another one to try after it
/// (<see cref="FailoverAlternatives"/>); in that case the retry layer does not retry a timeout on the same model.
/// </summary>
internal sealed partial class FallbackChatClient(
    IReadOnlyList<ModelDefaultsChatClient> candidates,
    ModelHealth health,
    FailoverOptions failover,
    TaskRoute route,
    UsageReporter? reporter,
    ILogger logger,
    Tokens.TokenEstimator estimator,
    LiteLlmDataClassPolicy? dataClasses = null) : IChatClient
{
    // Missing credentials are permanent until a restart, and so is the number of models that can answer at all.
    private readonly int _configured = candidates.Count(c => !health.IsNotConfigured(c.Route.ModelAlias));

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = messages as IList<ChatMessage> ?? [.. messages];
        if (route.HedgeAfterSeconds is > 0 and var hedge && _configured > 1 && Hedges(history, options, failover.HedgeMaxInputTokens, estimator))
        {
            return await HedgedResponseAsync(history, options, TimeSpan.FromSeconds(hedge), cancellationToken).ConfigureAwait(false);
        }

        LlmException? last = null;
        var order = Order();
        for (var i = 0; i < order.Count; i++)
        {
            var candidate = order[i];
            try
            {
                var response = await FailoverAlternatives.Start(Alternative(order, i), () => candidate.GetResponseAsync(history, options, cancellationToken))
                    .ConfigureAwait(false);
                health.Success(candidate.Route.ModelAlias);
                if (!failover.OnContentFilter || i == order.Count - 1 || !IsBlocked(response.FinishReason, response.Messages.SelectMany(m => m.Contents)))
                {
                    return response;
                }

                last = await BlockedAsync(candidate.Route, response.AdditionalProperties, response.ModelId, response.Usage, streaming: false, options).ConfigureAwait(false);
            }
            catch (LlmException ex) when (CanFailover(ex) || StopsOnBillingFailure(ex))
            {
                if (StopsOnBillingFailure(ex))
                {
                    health.MarkOpenCircuitForBilling(candidate.Route.ModelAlias);
                    throw;
                }

                health.Failure(candidate.Route.ModelAlias, ex);
                if (i < order.Count - 1)
                {
                    LogFailover(logger, candidate.Route.ModelAlias, ex.Kind, FailoverReason(ex));
                }
                last = ex;   // timeout: the model cost layer has already written the interruption record with an estimate
            }
            catch (NotSupportedException ex) when (last is not null)
            {
                // The fallback does not accept the request content (for example a PDF in Ollama): try the next one; the previous model's error stays the cause.
                LogUnsupported(logger, candidate.Route.ModelAlias, UnsupportedReason(candidate, ex));
            }
        }

        ExceptionDispatchInfo.Throw(last!);
        throw last!;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = messages as IList<ChatMessage> ?? [.. messages];
        if (route.HedgeAfterSeconds is > 0 and var hedge && _configured > 1 && Hedges(history, options, failover.HedgeMaxInputTokens, estimator))
        {
            await foreach (var update in HedgedStreamingAsync(history, options, TimeSpan.FromSeconds(hedge), cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }

            yield break;
        }

        LlmException? last = null;
        var order = Order();
        for (var i = 0; i < order.Count; i++)
        {
            var candidate = order[i];
            var hasAlternative = Alternative(order, i);
            var yielded = false;
            var failed = false;
            // With OnContentFilter the updates without content wait: a block comes as the end of an answer that had none.
            var held = failover.OnContentFilter && i < order.Count - 1 ? new List<ChatResponseUpdate>() : null;
            await using (var updates = candidate.GetStreamingResponseAsync(history, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken))
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        // Retries (and their question about a fallback) happen before the first chunk, i.e. in the first MoveNextAsync.
                        hasNext = await (yielded ? updates.MoveNextAsync() : FailoverAlternatives.Start(hasAlternative, updates.MoveNextAsync))
                            .ConfigureAwait(false);
                    }
                    catch (LlmException ex) when (CanFailover(ex) || StopsOnBillingFailure(ex))
                    {
                        if (StopsOnBillingFailure(ex))
                        {
                            health.MarkOpenCircuitForBilling(candidate.Route.ModelAlias);
                            throw;
                        }

                        health.Failure(candidate.Route.ModelAlias, ex);
                        if (yielded)
                        {
                            // After the first chunk the model health is updated, but answers of two models are not stitched together.
                            throw;
                        }

                        if (i < order.Count - 1)
                        {
                            LogFailover(logger, candidate.Route.ModelAlias, ex.Kind, FailoverReason(ex));
                        }
                        last = ex;
                        failed = true;
                        break;
                    }
                    catch (NotSupportedException ex) when (last is not null && !yielded)
                    {
                        LogUnsupported(logger, candidate.Route.ModelAlias, UnsupportedReason(candidate, ex));   // as without streaming
                        failed = true;
                        break;
                    }

                    if (!hasNext)
                    {
                        break;
                    }

                    if (held is not null)
                    {
                        held.Add(updates.Current);
                        if (!updates.Current.Contents.Any(HasContent))
                        {
                            continue;
                        }

                        yielded = true;
                        foreach (var update in held)
                        {
                            yield return update;
                        }

                        held = null;
                        continue;
                    }

                    yielded = true;
                    yield return updates.Current;
                }
            }

            if (!failed && held is not null)
            {
                if (IsBlocked(held.LastOrDefault(u => u.FinishReason is not null)?.FinishReason, []))
                {
                    health.Success(candidate.Route.ModelAlias);
                    var (properties, modelId, usage) = Summary(held);
                    last = await BlockedAsync(candidate.Route, properties, modelId, usage, streaming: true, options).ConfigureAwait(false);
                    continue;
                }

                var delivered = false;
                try
                {
                    foreach (var update in held)
                    {
                        yield return update;
                    }

                    delivered = true;
                }
                finally
                {
                    if (!delivered)
                    {
                        // The caller stopped inside an answer that the layer below has already settled as finished, and the layer above writes a record
                        // only at the end of the stream, so the cost would be in the budget and in no record.
                        var (properties, modelId, usage) = Summary(held);
                        await ReportUnusedAsync(candidate.Route, properties, modelId, usage, streaming: true, options).ConfigureAwait(false);
                    }
                }
            }

            if (!failed)
            {
                health.Success(candidate.Route.ModelAlias);
                yield break;
            }

            // Timeout before the first chunk: the model cost layer has already written the interruption record with an estimate.
        }

        ExceptionDispatchInfo.Throw(last!);
        throw last!;
    }

    /// <summary>A race of models: the next one starts after <paramref name="hedge"/> of silence or after the previous one fails; the first successful response wins.</summary>
    private async Task<ChatResponse> HedgedResponseAsync(IList<ChatMessage> history, ChatOptions? options, TimeSpan hedge, CancellationToken cancellationToken)
    {
        var queue = new Queue<ModelDefaultsChatClient>(Order());
        var alternatives = new RaceAlternatives(queue.Count);   // timeout while running: is anyone still waiting in the queue
        var running = new List<(ModelDefaultsChatClient Candidate, Task<ChatResponse> Task, HedgeCancellation Cancel)>();
        LlmException? last = null;
        LlmException? stop = null;   // error without failover: no new models are started, only the running ones are awaited

        void Start()
        {
            var candidate = queue.Dequeue();
            alternatives.Dequeued();
            var cancel = new HedgeCancellation(cancellationToken);
            try
            {
                var attempt = cancel.InvokeActivity(() => FailoverAlternatives.Start(alternatives.Any,
                    () => candidate.GetResponseAsync(history, options, cancel.Token)));
                running.Add((candidate, attempt, cancel));
            }
            catch
            {
                _ = AbandonAsync(Task.CompletedTask, cancel);
                throw;
            }
        }

        try
        {
            Start();
            while (running.Count > 0)
            {
                using var hedgeTimer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var waiting = running.Select(r => (Task)r.Task).ToList();
                var delay = queue.Count > 0 ? Task.Delay(hedge, hedgeTimer.Token) : null;
                if (delay is not null)
                {
                    waiting.Add(delay);
                }

                var finished = await Task.WhenAny(waiting).ConfigureAwait(false);
                await hedgeTimer.CancelAsync().ConfigureAwait(false);
                if (finished == delay)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    LogHedge(logger, running[^1].Candidate.Route.ModelAlias, queue.Peek().Route.ModelAlias, hedge.TotalSeconds);
                    Start();
                    continue;
                }

                var entry = running.First(r => r.Task == finished);
                running.Remove(entry);
                try
                {
                    var response = await entry.Task.ConfigureAwait(false);
                    health.Success(entry.Candidate.Route.ModelAlias);

                    // Losers: cancel them (they stop generating) and record their cost before returning the response, so that the call cost includes it.
                    // A cancelled loser has an interruption record from the model cost layer (an estimate, as in the budget); one that managed to answer
                    // gets a record with its actual usage here.
                    var losers = running.ToList();
                    running.Clear();
                    await SettledAsync(losers.Select(l => AbandonLoserAsync(l.Candidate.Route, l.Task, l.Cancel, Budgets.LlmBudget.Resolve(options)))).ConfigureAwait(false);
                    return response;
                }
                catch (LlmException ex) when (CanFailover(ex))
                {
                    health.Failure(entry.Candidate.Route.ModelAlias, ex);
                    LogFailover(logger, entry.Candidate.Route.ModelAlias, ex.Kind, FailoverReason(ex));
                    last = ex;

                    // It failed and nobody else is answering: the next one starts immediately, without waiting for the silence period. When another one is
                    // running (a fallback has just started), the next starts only after that one's silence; otherwise there would be two needless parallel calls.
                    if (queue.Count > 0 && running.Count == 0)
                    {
                        Start();
                    }
                }
                catch (LlmException ex) when (running.Count > 0)
                {
                    // An error without failover (the fallback rejects a parameter, content filter): the running model may still answer, just as without
                    // hedging, where the fallback would not even have started. No new ones are started (they would get the same request).
                    LogHedgeStopped(logger, entry.Candidate.Route.ModelAlias, ex.Kind, FailoverReason(ex));
                    stop ??= ex;
                    alternatives.Dequeued(queue.Count);
                    queue.Clear();
                }
                catch (NotSupportedException ex) when (running.Count > 0 || (stop ?? last) is not null)
                {
                    // The fallback does not accept the request content; it must not take the answer away from a model that is still working.
                    LogUnsupported(logger, entry.Candidate.Route.ModelAlias, UnsupportedReason(entry.Candidate, ex));
                    if (queue.Count > 0 && running.Count == 0)
                    {
                        Start();
                    }
                }
                finally
                {
                    await entry.Cancel.DisposeAsync().ConfigureAwait(false);
                }
            }

            ExceptionDispatchInfo.Throw(stop ?? last!);
            throw stop ?? last!;
        }
        finally
        {
            // An exception or an external cancellation: cancelled calls have an interruption record from the model cost layer (as in the budget);
            // one that managed to answer gets its record here, like a loser of the race. The caller gets the exception with the reservations settled.
            await SettledAsync(running.Select(r => AbandonLoserAsync(r.Candidate.Route, r.Task, r.Cancel, Budgets.LlmBudget.Resolve(options)))).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Hedging makes sense only for a small conversation: a large input (a document, a long history, files by URL) is slow by nature, and a
    /// second call doubles its cost, because the provider charges the input of a cancelled loser too. The input is estimated with the token
    /// counter of the task's primary model, with calibration.
    /// </summary>
    internal static bool Hedges(IList<ChatMessage> history, ChatOptions? options, int maxInputTokens, Tokens.TokenEstimator estimator) =>
        !history.Any(m => m.Contents.Any(c => c is UriContent or HostedFileContent))
        && (maxInputTokens <= 0 || estimator.EstimateForBudget(history, options) <= maxInputTokens);

    /// <summary>
    /// Longest wait for cancelled losers before returning the winner's response: cancelling HTTP ends a call immediately, so their records are
    /// usually included in the call cost; a provider that ignores cancellation does not hold up the response.
    /// </summary>
    private static readonly TimeSpan LoserWait = TimeSpan.FromSeconds(1);

    /// <summary>Starts the clean-up of all abandoned calls and waits for it, at most <see cref="LoserWait"/>; the rest finishes in the background, and the cost of the call is then unknown.</summary>
    private static async Task SettledAsync(IEnumerable<Task> abandoned)
    {
        var all = Task.WhenAll(abandoned);
        if (!all.IsCompleted)
        {
            using var limit = new CancellationTokenSource();
            await Task.WhenAny(all, Task.Delay(LoserWait, limit.Token)).ConfigureAwait(false);
            await limit.CancelAsync().ConfigureAwait(false);
            if (!all.IsCompleted) UsageScope.MarkCostIncomplete();
        }
    }

    /// <summary>
    /// Cancels the loser of a non-streaming race and waits for it to end. If it managed to answer (even after another one had won), an
    /// <c>abandoned</c> record with the actual usage is written (the model cost layer saw a regular response and the budget settled that
    /// cost); if it was cancelled or timed out, the model cost layer has written the interruption record; if the provider rejected it, there
    /// is no record.
    /// </summary>
    internal async Task AbandonLoserAsync(ModelRoute model, Task<ChatResponse> task, HedgeCancellation cancel, Budgets.BudgetSubject? payer)
    {
        try
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            var response = await task.ConfigureAwait(false);
            if (reporter is not null)
            {
                using var activityContext = cancel.UseActivity();
                var used = reporter.Success(route, response.AdditionalProperties, response.ModelId, response.Usage, TimeSpan.Zero, streaming: false);
                used = ModelTransportObservation.AttributeCurrent(used, ModelTransportObservation.Read(response.AdditionalProperties));
                await ReportAsync(used with { Model = model.ModelAlias, Provider = model.Provider, Operation = "abandoned", Success = false }, payer).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Cancelled, or an error of the loser: the cost (if any) already has an interruption record from the model cost layer.
        }
        finally
        {
            await cancel.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask ReportAsync(LlmUsageRecord record, Budgets.BudgetSubject? payer)
    {
        try
        {
            await reporter!.ReportAsync(record, CancellationToken.None, payer).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The cost record of an unused call is informational; it must not break the winner's response or leave a stream open.
        }
    }

    /// <summary>Cancels a loser and waits for it to end in the background; every exception is observed here and the CTS is disposed.</summary>
    internal static async Task AbandonAsync(Task task, HedgeCancellation cancel, IAsyncDisposable? enumerator = null)
    {
        _ = cancel.CancelAsync();
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The loser of the race: nobody is interested in its error or cancellation.
        }

        // The enumerator and the token source may be released only after MoveNext and the cancellation callbacks have finished.
        try
        {
            await cancel.DisposeAsync(enumerator).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Closing an abandoned stream: same as above.
        }
    }

    /// <summary>A race of streams for the first chunk; after that only the winner continues (no stitching of two models' answers).</summary>
    private async IAsyncEnumerable<ChatResponseUpdate> HedgedStreamingAsync(
        IList<ChatMessage> history, ChatOptions? options, TimeSpan hedge, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        List<Task> abandoned = [];
        var (winner, cancel, hasFirst) = await RaceForFirstUpdateAsync(history, options, hedge, abandoned, cancellationToken).ConfigureAwait(false);
        try
        {
            if (hasFirst)
            {
                yield return winner.Enumerator.Current;
                while (true)
                {
                    bool next;
                    try
                    {
                        next = await cancel.InvokeActivity(winner.Enumerator.MoveNextAsync).ConfigureAwait(false);
                    }
                    catch (LlmException ex) when (CanFailover(ex))
                    {
                        health.Failure(winner.Candidate.Route.ModelAlias, ex);   // broken after the first chunk
                        throw;
                    }

                    if (!next) break;
                    yield return winner.Enumerator.Current;
                }
            }

            health.Success(winner.Candidate.Route.ModelAlias);
        }
        finally
        {
            await cancel.DisposeAsync(winner.Enumerator).ConfigureAwait(false);
            await SettledAsync(abandoned).ConfigureAwait(false);   // the call cost is computed right after this stream ends
        }
    }

    private async Task<((ModelDefaultsChatClient Candidate, IAsyncEnumerator<ChatResponseUpdate> Enumerator) Winner, HedgeCancellation Cancel, bool HasFirst)>
        RaceForFirstUpdateAsync(IList<ChatMessage> history, ChatOptions? options, TimeSpan hedge, List<Task> abandoned, CancellationToken cancellationToken)
    {
        var queue = new Queue<ModelDefaultsChatClient>(Order());
        var alternatives = new RaceAlternatives(queue.Count);   // timeout before the first chunk: is anyone waiting in the queue
        var running = new List<(ModelDefaultsChatClient Candidate, IAsyncEnumerator<ChatResponseUpdate> Enumerator, Task<bool> First, HedgeCancellation Cancel)>();
        (ModelDefaultsChatClient Candidate, IAsyncEnumerator<ChatResponseUpdate> Enumerator, Task<bool> First, HedgeCancellation Cancel)? empty = null;
        LlmException? last = null;
        LlmException? stop = null;   // error without failover: no new models are started, only the running ones are awaited

        void Start()
        {
            var candidate = queue.Dequeue();
            alternatives.Dequeued();
            var cancel = new HedgeCancellation(cancellationToken);
            IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
            try
            {
                var attempt = cancel.InvokeActivity(() =>
                {
                    var started = candidate.GetStreamingResponseAsync(history, options, cancel.Token).GetAsyncEnumerator(cancel.Token);
                    enumerator = started;
                    return (Enumerator: started, First: FailoverAlternatives.Start(alternatives.Any, () => started.MoveNextAsync().AsTask()));
                });
                running.Add((candidate, attempt.Enumerator, attempt.First, cancel));
            }
            catch
            {
                _ = AbandonAsync(Task.CompletedTask, cancel, enumerator);
                throw;
            }
        }

        try
        {
            Start();
            while (running.Count > 0)
            {
                using var hedgeTimer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var waiting = running.Select(r => (Task)r.First).ToList();
                var delay = queue.Count > 0 ? Task.Delay(hedge, hedgeTimer.Token) : null;
                if (delay is not null)
                {
                    waiting.Add(delay);
                }

                var finished = await Task.WhenAny(waiting).ConfigureAwait(false);
                await hedgeTimer.CancelAsync().ConfigureAwait(false);
                if (finished == delay)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    LogHedge(logger, running[^1].Candidate.Route.ModelAlias, queue.Peek().Route.ModelAlias, hedge.TotalSeconds);
                    Start();
                    continue;
                }

                var entry = running.First(r => r.First == finished);
                running.Remove(entry);
                bool hasFirst;
                try
                {
                    hasFirst = await entry.First.ConfigureAwait(false);
                }
                catch (LlmException ex) when (CanFailover(ex))
                {
                    health.Failure(entry.Candidate.Route.ModelAlias, ex);
                    LogFailover(logger, entry.Candidate.Route.ModelAlias, ex.Kind, FailoverReason(ex));
                    last = ex;
                    abandoned.Add(AbandonAsync(Task.CompletedTask, entry.Cancel, entry.Enumerator));
                    if (queue.Count > 0 && running.Count == 0)
                    {
                        Start();
                    }

                    continue;
                }
                catch (LlmException ex) when (running.Count > 0)
                {
                    // An error without failover while another one is still answering: same as in the non-streaming variant.
                    abandoned.Add(AbandonAsync(Task.CompletedTask, entry.Cancel, entry.Enumerator));
                    LogHedgeStopped(logger, entry.Candidate.Route.ModelAlias, ex.Kind, FailoverReason(ex));
                    stop ??= ex;
                    alternatives.Dequeued(queue.Count);
                    queue.Clear();
                    continue;
                }
                catch (NotSupportedException ex) when (running.Count > 0 || empty is not null || (stop ?? last) is not null)
                {
                    // The fallback does not accept the request content; same as without streaming.
                    abandoned.Add(AbandonAsync(Task.CompletedTask, entry.Cancel, entry.Enumerator));
                    LogUnsupported(logger, entry.Candidate.Route.ModelAlias, UnsupportedReason(entry.Candidate, ex));
                    if (queue.Count > 0 && running.Count == 0)
                    {
                        Start();
                    }

                    continue;
                }
                catch
                {
                    abandoned.Add(AbandonAsync(Task.CompletedTask, entry.Cancel, entry.Enumerator));
                    throw;
                }

                // An empty stream does not win while another one is still answering, but it remains the answer when all the others fail (as without
                // hedging, where the empty stream of the first model is the answer), regardless of the order.
                if (!hasFirst && running.Count > 0)
                {
                    if (empty is null)
                    {
                        empty = entry;
                    }
                    else
                    {
                        abandoned.Add(AbandonAsync(Task.CompletedTask, entry.Cancel, entry.Enumerator));
                    }

                    continue;
                }

                // Losers: cancel them and close their streams. On closing, the model cost layer writes the interruption record (input from the estimate,
                // output from the text they managed to send), the same way it settles the budget. No waiting here: the call cost is computed at the end of the
                // winner's stream, and the first chunk should not wait for the losers.
                if (empty is { } spare)
                {
                    running.Add(spare);
                    empty = null;
                }

                AbandonAll(running);
                return ((entry.Candidate, entry.Enumerator), entry.Cancel, hasFirst);
            }

            if (empty is { } fallback)
            {
                return ((fallback.Candidate, fallback.Enumerator), fallback.Cancel, false);
            }

            ExceptionDispatchInfo.Throw(stop ?? last!);
            throw stop ?? last!;
        }
        catch
        {
            // An exception, an external cancellation, or all failed: nobody is left with an open stream.
            if (empty is { } open)
            {
                running.Add(open);
            }

            AbandonAll(running);
            await SettledAsync(abandoned).ConfigureAwait(false);
            throw;
        }

        void AbandonAll(List<(ModelDefaultsChatClient Candidate, IAsyncEnumerator<ChatResponseUpdate> Enumerator, Task<bool> First, HedgeCancellation Cancel)> losers)
        {
            foreach (var loser in losers)
            {
                abandoned.Add(AbandonAsync(loser.First, loser.Cancel, loser.Enumerator));
            }

            losers.Clear();
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(TaskRoute) ? route
        : serviceType == typeof(FallbackChatClient) ? this
        : candidates[0].GetService(serviceType, serviceKey);

    public void Dispose()
    {
    }

    /// <summary>
    /// Models with a closed circuit breaker first (in configuration order), temporarily skipped ones last. Models without credentials are
    /// dropped; when only such models are left, just the primary model is used and it fails immediately with the missing-credentials error
    /// (without walking through further models without credentials and without warnings about a failover that does not exist). The order is
    /// fixed once, at the start of the call: the retry layer must know in advance whether anyone is left after a given model.
    /// </summary>
    private List<ModelDefaultsChatClient> Order()
    {
        var dataRank = dataClasses?.CurrentRank();
        bool Allowed(ModelDefaultsChatClient candidate) =>
            dataClasses is null || dataClasses.TrySelect(candidate.Route.ModelId, dataRank!.Value, out _);

        if (_configured == 0)
        {
            return [candidates.FirstOrDefault(Allowed) ?? throw LiteLlmDataClassPolicy.Refused("No route for this data class.")];
        }

        var order = new List<ModelDefaultsChatClient>(candidates.Count);
        var skipped = new List<ModelDefaultsChatClient>();
        foreach (var candidate in candidates)
        {
            var alias = candidate.Route.ModelAlias;
            if (health.IsNotConfigured(alias) || !Allowed(candidate))
            {
                continue;
            }

            var (open, billingFailure) = route.StopOnBillingFailure ? health.OpenCircuit(alias) : (health.IsOpen(alias), false);
            if (open && !billingFailure)
            {
                skipped.Add(candidate);
                continue;
            }

            // The circuit breaker protects against an ordinary outage. A known billing refusal stays ahead of the later fallbacks.
            order.Add(candidate);
        }

        order.AddRange(skipped);
        if (order.Count == 0)
            throw LiteLlmDataClassPolicy.Refused("No model is available for this data class.");
        return order;
    }

    /// <summary>
    /// Whether failover has anyone left to try after the candidate at <paramref name="index"/>. A model temporarily skipped by the circuit
    /// breaker counts: failover calls it anyway (last), and it usually fails right away or already works. A model without credentials does
    /// not count: it is not in the order.
    /// </summary>
    private static Func<bool> Alternative(List<ModelDefaultsChatClient> order, int index) =>
        index < order.Count - 1 ? FailoverAlternatives.Yes : FailoverAlternatives.No;

    /// <summary>
    /// A block that the provider reports as the end of an answer (Gemini <c>SAFETY</c>, <c>content_filter</c>, a refusal of Claude) instead of an
    /// error. With any content it stays the answer, because answers of two models are not stitched together.
    /// </summary>
    private static bool IsBlocked(ChatFinishReason? finish, IEnumerable<AIContent> contents) =>
        finish == ChatFinishReason.ContentFilter && !contents.Any(HasContent);

    private static bool HasContent(AIContent content) => content switch
    {
        UsageContent => false,
        TextContent text => !string.IsNullOrEmpty(text.Text),
        TextReasoningContent reasoning => !string.IsNullOrEmpty(reasoning.Text),
        _ => true,
    };

    /// <summary>Records what the blocked answer cost and returns the reason for trying the next model.</summary>
    private async Task<LlmException> BlockedAsync(
        ModelRoute model, AdditionalPropertiesDictionary? properties, string? modelId, UsageDetails? usage, bool streaming, ChatOptions? options)
    {
        var error = new LlmException(LlmErrorKind.ContentFiltered, $"{model.Provider}: the answer was blocked by the content filter ({model.ModelId}).", model.Provider, model.ModelId);
        LogFailover(logger, model.ModelAlias, error.Kind, error.Message);
        await ReportUnusedAsync(model, properties, modelId, usage, streaming, options).ConfigureAwait(false);
        return error;
    }

    /// <summary>The <c>abandoned</c> record of a finished answer that the caller does not get, or does not read to its end.</summary>
    private async ValueTask ReportUnusedAsync(
        ModelRoute model, AdditionalPropertiesDictionary? properties, string? modelId, UsageDetails? usage, bool streaming, ChatOptions? options)
    {
        if (reporter is not null)
        {
            var used = reporter.Success(route, properties, modelId, usage, TimeSpan.Zero, streaming);
            used = ModelTransportObservation.AttributeCurrent(used, ModelTransportObservation.Read(properties));
            await ReportAsync(used with { Model = model.ModelAlias, Provider = model.Provider, Operation = "abandoned", Success = false },
                Budgets.LlmBudget.Resolve(options)).ConfigureAwait(false);
        }
    }

    /// <summary>What the updates of one answer say together; a later update replaces the properties of an earlier one, as in <c>ToChatResponse</c>.</summary>
    private static (AdditionalPropertiesDictionary Properties, string? ModelId, UsageDetails Usage) Summary(List<ChatResponseUpdate> updates)
    {
        AdditionalPropertiesDictionary properties = [];
        UsageDetails usage = new();
        string? modelId = null;
        foreach (var update in updates)
        {
            modelId = update.ModelId ?? modelId;
            foreach (var (key, value) in update.AdditionalProperties ?? [])
            {
                properties[key] = value;
            }

            foreach (var part in update.Contents.OfType<UsageContent>())
            {
                usage.Add(part.Details);
            }
        }

        return (properties, modelId, usage);
    }

    /// <summary>The message of an application's own provider can quote the request, so only its type goes to the log.</summary>
    private static string UnsupportedReason(ModelDefaultsChatClient candidate, NotSupportedException error) =>
        candidate.GetService(typeof(OwnProviderChatClient)) is null ? error.Message : error.GetType().Name;

    private bool StopsOnBillingFailure(LlmException error) => error.ChatRecovery == ChatRecoveryMode.Default && route.StopOnBillingFailure && error.IsProviderBillingFailure;

    private bool CanFailover(LlmException error) => error.ChatRecovery == ChatRecoveryMode.Default && (error.Kind switch
    {
        LlmErrorKind.BudgetExceeded when string.Equals(error.ProviderCode, LlmException.TransportAttemptLimitCode, StringComparison.Ordinal) => false,
        LlmErrorKind.BudgetExceeded when route.UseLiteLlmBudgetPolicy => false,
        LlmErrorKind.RateLimited or LlmErrorKind.QuotaExhausted or LlmErrorKind.Unavailable
            or LlmErrorKind.ServerError or LlmErrorKind.Timeout or LlmErrorKind.Unauthorized or LlmErrorKind.BudgetExceeded => true,
        LlmErrorKind.ContentFiltered => failover.OnContentFilter,
        _ => false,
    });

    internal static string FailoverReason(LlmException error) =>
        error.Kind == LlmErrorKind.BudgetExceeded
            ? string.Equals(error.ProviderCode, LlmException.TransportAttemptLimitCode, StringComparison.Ordinal)
                ? "transport attempt limit"
                : error.Budget is { } budget
                    ? $"budget {budget.CounterName ?? budget.Counter?.ToString() ?? "limit"} ({budget.Currency})"
                    : "budget exhausted"
            : error.Message;

    [LoggerMessage(Level = LogLevel.Information, Message = "hedging: {Model} has been silent for {Seconds} s; starting {Next} in parallel")]
    private static partial void LogHedge(ILogger logger, string model, string next, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "model {Model} failed ({Kind}: {Reason}); trying the next one")]
    private static partial void LogFailover(ILogger logger, string model, LlmErrorKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "model {Model} does not support the content of this request ({Reason}); skipping it")]
    private static partial void LogUnsupported(ILogger logger, string model, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "hedging: model {Model} ended with an error without failover ({Kind}: {Reason}); waiting for the active call")]
    private static partial void LogHedgeStopped(ILogger logger, string model, LlmErrorKind kind, string reason);
}

/// <summary>
/// Circuit breaker per model alias: after a series of errors (or immediately after a "hard" error: no funds, billing, key) the model is
/// skipped. The break grows: <see cref="FailoverOptions.BreakSeconds"/>, then twice as long after each failed attempt, up to
/// <see cref="FailoverOptions.MaxBreakSeconds"/>; a hard error gives the longest break at once, because disabled billing does not fix itself
/// within a minute. After the break the first call is a probe: a success resets everything, an error reopens the breaker immediately for
/// longer. Errors during the break (the model was called anyway because there was nobody else to ask) do not extend it. State for an admin
/// screen: <see cref="IZiarno.ModelStatuses"/>.
/// </summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class ModelHealth(FailoverOptions options, TimeProvider time)
{
    private const int MaxErrorLength = 300;
    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);

    public bool IsOpen(string alias) =>
        _states.TryGetValue(alias, out var state) && Volatile.Read(ref state.OpenUntilTicks) > time.GetUtcNow().UtcTicks;

    internal (bool Open, bool BillingFailure) OpenCircuit(string alias)
    {
        if (!_states.TryGetValue(alias, out var state))
        {
            return default;
        }

        lock (state)
        {
            var now = time.GetUtcNow().UtcTicks;
            return (state.OpenUntilTicks > now, state.BillingUntilTicks > now);
        }
    }

    // A refusal in a task stopped by a rule does not open the shared circuit breaker or raise its counter.
    internal void MarkOpenCircuitForBilling(string alias)
    {
        if (!_states.TryGetValue(alias, out var state))
        {
            return;
        }

        lock (state)
        {
            if (state.OpenUntilTicks > time.GetUtcNow().UtcTicks)
            {
                state.BillingUntilTicks = state.OpenUntilTicks;
            }
        }
    }

    /// <summary>A model without provider credentials; marked at startup, until a restart.</summary>
    public bool IsNotConfigured(string alias) => _states.TryGetValue(alias, out var state) && Volatile.Read(ref state.NotConfigured);

    /// <summary>
    /// Marks a model as not configured (the provider had no credentials at startup): state <see cref="ModelState.NotConfigured"/> with a
    /// description of what is missing; later successes and errors do not change it.
    /// </summary>
    public void MarkNotConfigured(string alias, LlmException error)
    {
        var state = _states.GetOrAdd(alias, _ => new State());
        lock (state)
        {
            Volatile.Write(ref state.NotConfigured, true);
            state.LastErrorKind = error.Kind;
            state.LastError = error.Message.Length <= MaxErrorLength ? error.Message : error.Message[..MaxErrorLength] + "…";
            state.LastErrorAt = time.GetUtcNow();
        }
    }

    public void Success(string alias)
    {
        var state = _states.GetOrAdd(alias, _ => new State());
        lock (state)
        {
            if (state.NotConfigured)
            {
                return;
            }

            state.Failures = 0;
            state.Opens = 0;
            state.BillingUntilTicks = 0;
            Volatile.Write(ref state.OpenUntilTicks, 0);
            state.LastSuccess = time.GetUtcNow();
        }
    }

    /// <param name="alias">Model alias (or "embeddings:name").</param>
    /// <param name="error">Error from the provider.</param>
    /// <param name="breaker">
    /// false = only the readable state (consecutive errors, last error), without skipping; used for embeddings, which have no fallbacks.
    /// </param>
    public void Failure(string alias, LlmException error, bool breaker = true)
    {
        if (string.Equals(error.ProviderCode, LlmException.SchemaEnforcementFailedCode, StringComparison.Ordinal))
        {
            // A problem of one schema, not a model failure.
            return;
        }

        if (error.Kind is LlmErrorKind.BudgetExceeded or LlmErrorKind.ContentFiltered || (error.ChatRecovery != ChatRecoveryMode.Default
            && error.Kind is LlmErrorKind.Unauthorized or LlmErrorKind.RateLimited or LlmErrorKind.InvalidRequest))
        {
            // One tenant's budget and one user's content filter are not a model failure, so the model is not switched off for everyone.
            return;
        }

        var state = _states.GetOrAdd(alias, _ => new State());
        var now = time.GetUtcNow();
        lock (state)
        {
            if (state.NotConfigured)
            {
                // The missing-credentials error on every call says nothing new; the state keeps the description from startup.
                return;
            }

            state.LastErrorKind = error.Kind;
            state.LastError = error.Message.Length <= MaxErrorLength ? error.Message : error.Message[..MaxErrorLength] + "…";
            state.LastErrorAt = now;
            var wasOpen = state.OpenUntilTicks > now.UtcTicks;
            if (wasOpen && error.IsProviderBillingFailure)
            {
                state.BillingUntilTicks = state.OpenUntilTicks;
            }

            if (breaker && error.Kind == LlmErrorKind.QuotaExhausted && error.QuotaResetAt is { } dailyReset
                && dailyReset.UtcTicks > Math.Max(now.UtcTicks, state.OpenUntilTicks))
            {
                // A daily limit extends an already open breaker too; a short break after transient errors must not shorten it.
                state.Failures++;
                state.Opens++;
                var until = Math.Min(dailyReset.UtcTicks, now.AddDays(2).UtcTicks);
                if (error.IsProviderBillingFailure)
                {
                    state.BillingUntilTicks = until;
                }
                else if (!wasOpen)
                {
                    state.BillingUntilTicks = 0;
                }

                Volatile.Write(ref state.OpenUntilTicks, until);
                return;
            }

            if (wasOpen)
            {
                return;
            }

            state.Failures++;
            if (!breaker)
            {
                return;
            }

            var hard = error.Kind is LlmErrorKind.QuotaExhausted or LlmErrorKind.Unauthorized;
            if (hard || state.Opens > 0 || state.Failures >= options.BreakAfterFailures)
            {
                var max = Math.Max(options.BreakSeconds, options.MaxBreakSeconds);
                var seconds = hard ? max : Math.Min(max, options.BreakSeconds * Math.Pow(2, Math.Min(state.Opens, 20)));
                var until = now.AddSeconds(seconds).UtcTicks;
                state.Opens++;
                state.BillingUntilTicks = error.IsProviderBillingFailure ? until : 0;
                Volatile.Write(ref state.OpenUntilTicks, until);
            }
        }
    }

    /// <summary>State of the models in the order of the given aliases; a model not called yet = healthy, without dates.</summary>
    public IReadOnlyList<ModelStatus> Snapshot(IEnumerable<string> aliases)
    {
        var now = time.GetUtcNow();
        var list = new List<ModelStatus>();
        foreach (var alias in aliases)
        {
            if (!_states.TryGetValue(alias, out var state))
            {
                list.Add(new ModelStatus(alias, ModelState.Healthy, 0, null, null, null, null, null));
                continue;
            }

            lock (state)
            {
                DateTimeOffset? openUntil = state.OpenUntilTicks > now.UtcTicks ? new DateTimeOffset(state.OpenUntilTicks, TimeSpan.Zero) : null;
                var condition = state.NotConfigured ? ModelState.NotConfigured
                    : openUntil is not null ? ModelState.Skipped : state.Failures > 0 ? ModelState.Failing : ModelState.Healthy;
                list.Add(new ModelStatus(alias, condition, state.Failures, state.LastErrorKind, state.LastError, state.LastErrorAt,
                    state.LastSuccess, openUntil));
            }
        }

        return list;
    }

    private sealed class State
    {
        public int Failures;
        public int Opens;
        public bool NotConfigured;
        public long BillingUntilTicks;
        public long OpenUntilTicks;
        public LlmErrorKind? LastErrorKind;
        public string? LastError;
        public DateTimeOffset? LastErrorAt;
        public DateTimeOffset? LastSuccess;
    }
}

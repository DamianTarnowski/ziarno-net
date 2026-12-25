using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Batch;

/// <summary>
/// Batches through the provider's Batch API at half the price, for bulk work that does not need an immediate answer: fragment context
/// for RAG indexing, evaluations, generating data sets. Usually ready within a few minutes to an hour, at most 24 h. The provider
/// applies separate request limits, so batches do not use up the chat limits.
/// <code>
/// var batch = ai.Batch("context");
/// var job = await batch.SubmitAsync(requests);             // save job.Id in the database
/// // … later, also in another process:
/// var state = await batch.GetAsync(id);                    // or WaitAsync(id, …)
/// if (state.HasResults) { var results = await batch.GetResultsAsync(id); … }
/// </code>
/// Model: the task's primary model. Fallback models do not take part, because a batch has no failover; a task on Vertex or Ollama
/// throws <see cref="NotSupportedException"/>. The results have usage records (<c>Operation = "batch"</c>) at batch rates, with the
/// task, the model alias and the payer from the time of sending.
/// </summary>
public interface IZiarnoBatch
{
    /// <summary>The task from which the batch takes its model, instructions and settings.</summary>
    string Task { get; }

    /// <summary>Alias of the model that receives new batches (the task's primary model).</summary>
    string Model { get; }

    /// <summary>
    /// Sends a batch. Checked before sending: identifiers (1–64 characters <c>[A-Za-z0-9_-]</c>, unique), the number of requests, the
    /// payer requirement and the budget (the estimate for the whole batch at batch rates must fit in the tenant's limit; this is a check,
    /// not a reservation for the processing time; the cost is settled by <see cref="GetResultsAsync"/>).
    /// </summary>
    Task<BatchJob> SubmitAsync(IEnumerable<BatchRequest> requests, CancellationToken cancellationToken = default);

    /// <summary>State of a batch (<see cref="BatchJob.Id"/> from sending; also works from another batch client and after a restart).</summary>
    Task<BatchJob> GetAsync(string batchId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the state every <paramref name="pollInterval"/> (30 s by default) until the batch ends or <paramref name="timeout"/>
    /// passes; a check in progress at that moment gets at most 5 s more. On timeout it returns the last state
    /// (<see cref="BatchJob.IsEnded"/> = false) without an exception, or throws <see cref="LlmException"/> when no check succeeded. Transient
    /// errors of the check (429, 5xx, network) do not interrupt the waiting.
    /// </summary>
    Task<BatchJob> WaitAsync(string batchId, TimeSpan? pollInterval = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Results of a finished batch as a <see cref="ChatResponse"/> per identifier (errors of single requests are in the result, not thrown).
    /// With <paramref name="recordUsage"/> (the default) it writes a usage record for every request and charges the tenant's budget. Nothing
    /// remembers that a batch was already collected: calling this twice for the same batch with <paramref name="recordUsage"/> writes every
    /// record twice and charges the budget twice, also from another process or after a retry. Pass <c>recordUsage: false</c> for every
    /// further read, or settle exactly once in your own database with <see cref="PrepareCollectionAsync"/>.
    /// </summary>
    Task<BatchResults> GetResultsAsync(string batchId, bool recordUsage = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Prepares verified records and the amount for durable settlement. The read does not write usage or budget entries.
    /// The payer comes from the handle saved when the batch was sent.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.BatchManifest)]
    Task<BatchSettlementPreview> PrepareSettlementAsync(string batchId, BatchManifest manifest, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This batch client does not provide data for durable settlement.");

    /// <summary>
    /// Fetches the data to save in the application and the settlement data without charging the cost again. The Ziarno client prepares
    /// both parts from a single read. The default implementation combines two reads of the application's client.
    /// </summary>
    [Experimental(ZiarnoDiagnostics.BatchManifest)]
    async Task<BatchCollection> PrepareCollectionAsync(string batchId, BatchManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var settlement = await PrepareSettlementAsync(batchId, manifest, cancellationToken).ConfigureAwait(false);
        var results = await manifest.ReadAsync(this, batchId, cancellationToken).ConfigureAwait(false);
        return new BatchCollection(results, settlement);
    }

    /// <summary>Cancels a batch. Requests already sent to the model run to completion and have (billed) results; the rest are "canceled".</summary>
    Task<BatchJob> CancelAsync(string batchId, CancellationToken cancellationToken = default);
}

/// <summary>A batch client that can check the request and the budget before transport is approved.</summary>
[Experimental(ZiarnoDiagnostics.BatchManifest)]
public interface IZiarnoBatchWithAdmission : IZiarnoBatch
{
    /// <summary>
    /// After preparing the request, the client calls <paramref name="beforeSend"/> once, before handing the batch to the provider.
    /// A refusal returns null without any transport. An exception during preparation propagates before the delegate is called.
    /// </summary>
    Task<BatchJob?> SubmitIfAsync(IEnumerable<BatchRequest> requests, Func<CancellationToken, Task<bool>> beforeSend,
        CancellationToken cancellationToken = default);
}

/// <summary>Model and provider of a batch, resolved by the alias from the identifier or from the task.</summary>
internal sealed record BatchTarget(ModelRoute Model, IBatchProvider Provider);

#pragma warning disable ZIARNO028 // The built-in client supports the optional reconciliation without changing the base contract.
internal sealed partial class ZiarnoBatch(
    TaskRoute route,
    Func<string, BatchTarget> resolve,
    UsageReporter reporter,
    ILlmBudget? budget,
    BudgetSubject? defaultPayer,
    bool requirePayer,
    TimeProvider time,
    ILogger logger,
    Tokens.TokenEstimator estimator) : IZiarnoBatchWithAdmission
#pragma warning restore ZIARNO028
{
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(30);

    /// <summary>Shortest time given to a single state check in <see cref="WaitAsync"/>, also at the end of its limit.</summary>
    private static readonly TimeSpan MinPollTime = TimeSpan.FromSeconds(5);

    public string Task => route.Task;

    public string Model => route.Primary.ModelAlias;

    public async Task<BatchJob> SubmitAsync(IEnumerable<BatchRequest> requests, CancellationToken cancellationToken = default) =>
        (await SubmitCoreAsync(requests, beforeSend: null, cancellationToken).ConfigureAwait(false))!;

    [Experimental(ZiarnoDiagnostics.BatchManifest)]
    public Task<BatchJob?> SubmitIfAsync(IEnumerable<BatchRequest> requests, Func<CancellationToken, Task<bool>> beforeSend,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(beforeSend);
        return SubmitCoreAsync(requests, beforeSend, cancellationToken);
    }

    private async Task<BatchJob?> SubmitCoreAsync(IEnumerable<BatchRequest> requests, Func<CancellationToken, Task<bool>>? beforeSend,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var list = requests.ToList();
        var target = resolve(route.Primary.ModelAlias);
        Validate(list, target.Provider.MaxRequests);

        // The same settings as in chat (ModelDefaultsChatClient): model, reasoning with its minimum level, output limit, task instructions.
        var model = route.Primary;
        var prepared = list
            .Select(r => new ProviderBatchRequest(r.CustomId, r.Messages, ModelDefaultsChatClient.Apply(r.Options, model)))
            .ToList();

        // A batch has one bill: the handle remembers the payer for the settlement of the results, which another process often collects.
        var payers = list.Select(r => LlmBudget.Resolve(r.Options) ?? defaultPayer).Distinct().ToList();
        if (payers.Count > 1)
        {
            throw new ArgumentException(
                $"The batch of task '{route.Task}' has requests of different payers (WithBudget in the options). Send a separate batch for each payer.", nameof(requests));
        }

        var payer = payers[0];
        BudgetGuard.RequirePayer(payer, requirePayer, $"Batch {model.ModelAlias} (task {route.Task})");
        if (budget is not null && payer is not null && model.Pricing is { } pricing)
        {
            // Check before sending: the whole batch at batch rates must fit in the limit. A reservation cannot wait hours for the results
            // (reservations in a database store may expire after minutes, and the results are often fetched by another process), so it is released
            // right away and GetResultsAsync settles the actual cost. The input comes from the model's calibrated token counter.
            var estimate = prepared.Sum(r => pricing.Calculate(
                estimator.EstimateForBudget(r.Messages, r.Options), 0,
                r.Options.MaxOutputTokens ?? ModelCostChatClient.DefaultOutputTokens)) * pricing.BatchRate;
            var reservation = await Filled(model, () => budget.ReserveAsync(new BudgetRequest(payer, route.Task, model.ModelAlias, estimate, pricing.Currency), cancellationToken).AsTask())
                .ConfigureAwait(false);
            await BudgetGuard.SettleAsync(budget, reservation, 0, logger).ConfigureAwait(false);
        }

        if (beforeSend is not null && !await beforeSend(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // The HTTP boundary hands the AI switch permit to the transport counter; without a counter it refuses every send.
        using var round = ModelTransportObservation.NewRound(cancellationToken).Enter();
        using var transport = ModelTransportObservation.Start(supported: false);
        ProviderBatch batch;
        try
        {
            using (transport.Enter())
            {
                batch = await Filled(model, () => target.Provider.SubmitAsync(model.ModelId, prepared, route.Task, cancellationToken)).ConfigureAwait(false);
            }
        }
        finally
        {
            // The remembered permits concern only requests accepted by the provider (2xx). They are also released when the file was uploaded
            // and creating the batch was refused; when the outcome of a send is uncertain or its answer broke off, the permit is left to be reconciled.
            await transport.CompleteSwitchPermitsAsync(logger).ConfigureAwait(false);
        }

        var job = ToJob(new BatchHandle(route.Task, model.ModelAlias, batch.Id, payer), model, batch);
        LogSubmitted(logger, route.Task, model.ModelAlias, batch.Id, list.Count);
        return job;
    }

    public async Task<BatchJob> GetAsync(string batchId, CancellationToken cancellationToken = default)
    {
        var handle = BatchHandle.Parse(batchId);
        var target = resolve(handle.Model);
        var batch = await Filled(target.Model, () => target.Provider.GetAsync(handle.ProviderBatchId, target.Model.ModelId, cancellationToken)).ConfigureAwait(false);
        return ToJob(handle, target.Model, batch);
    }

    /// <summary>Fills in the alias, provider and model of the batch in a provider or budget error.</summary>
    private static async Task<T> Filled<T>(ModelRoute model, Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (LlmException ex)
        {
            ex.FillModel(model.ModelAlias, model.Provider, model.ModelId);
            throw;
        }
    }

    public async Task<BatchJob> WaitAsync(
        string batchId, TimeSpan? pollInterval = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            timeout = null;
        }

        var interval = pollInterval is { } p && p > TimeSpan.Zero ? p : DefaultPollInterval;
        var providerId = BatchHandle.Parse(batchId).ProviderBatchId;   // for messages: the handle itself contains the payer
        var started = time.GetTimestamp();
        BatchJob? last = null;
        LlmException? lastError = null;
        var finalPoll = false;
        while (true)
        {
            try
            {
                if (await CheckAsync().ConfigureAwait(false) is not { } state)
                {
                    return last ?? throw lastError ?? new LlmException(LlmErrorKind.Timeout, $"The state of batch {providerId} did not arrive within {timeout}.");
                }

                last = state;
                if (last.IsEnded)
                {
                    return last;
                }
            }
            catch (LlmException ex) when (ex.IsTransient)
            {
                // Temporary unavailability of the batch API does not change the batch state, so keep checking.
                lastError = ex;
                LogPollFailed(logger, providerId, ex.Kind);
            }

            // The timer may fire slightly before the limit. After the scheduled final read, the API is not polled again.
            if (finalPoll) return last ?? throw lastError!;

            var delay = interval;
            if (timeout is { } limit)
            {
                var remaining = limit - time.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    // Without a single successful check there is no state to return, so throw the error of the last attempt.
                    return last ?? throw lastError!;
                }

                // A limit shorter than the interval (for example 10 s with the default 30 s): the final check runs at the end of the limit, not immediately.
                finalPoll = remaining <= interval;
                delay = finalPoll ? remaining : interval;
            }

            await System.Threading.Tasks.Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
        }

        // Null: the waiting time ended during the check. Every other cancellation goes to the caller.
        async Task<BatchJob?> CheckAsync()
        {
            if (timeout is not { } limit)
            {
                return await GetAsync(batchId, cancellationToken).ConfigureAwait(false);
            }

            // A day is far above every HTTP timeout and below the longest delay a timer accepts.
            var remaining = limit - time.GetElapsedTime(started);
            using var deadline = new CancellationTokenSource(TimeSpan.FromTicks(Math.Clamp(remaining.Ticks, MinPollTime.Ticks, TimeSpan.TicksPerDay)), time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            {
                return await GetAsync(batchId, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    public async Task<BatchResults> GetResultsAsync(string batchId, bool recordUsage = true, CancellationToken cancellationToken = default)
    {
        var read = await ReadResultsAsync(batchId, cancellationToken).ConfigureAwait(false);
        if (recordUsage)
        {
            await RecordAsync(read.Handle, read.Model, read.Accounting, read.KnownTotal, read.Incomplete).ConfigureAwait(false);
        }

        LogResults(logger, read.Handle.Task, read.Model.ModelAlias, read.Results.Job.ProviderBatchId,
            read.Results.Succeeded, read.Results.Items.Count, read.Results.Cost, read.Results.Currency ?? "");
        return read.Results;
    }

    [Experimental(ZiarnoDiagnostics.BatchManifest)]
    public async Task<BatchSettlementPreview> PrepareSettlementAsync(
        string batchId, BatchManifest manifest, CancellationToken cancellationToken = default) =>
        (await PrepareCollectionAsync(batchId, manifest, cancellationToken).ConfigureAwait(false)).Settlement;

    [Experimental(ZiarnoDiagnostics.BatchManifest)]
    public async Task<BatchCollection> PrepareCollectionAsync(
        string batchId, BatchManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var read = await ReadResultsAsync(batchId, cancellationToken).ConfigureAwait(false);
        var check = manifest.Check(read.Results);
        var payer = read.Handle.Payer;
        IEnumerable<BatchSettlementEntry> entries = check.IsComplete
            ? read.Accounting.Select(value => new BatchSettlementEntry
            {
                CustomId = value.Item.CustomId,
                Usage = CreateUsageRecord(read.Handle.Task, read.Model, value),
            })
            : [];
        return new BatchCollection(check, BatchSettlementPreview.Create(check, payer, entries));
    }

    private async Task<BatchRead> ReadResultsAsync(string batchId, CancellationToken cancellationToken)
    {
        var handle = BatchHandle.Parse(batchId);
        var target = resolve(handle.Model);
        var model = target.Model;
        var batch = await Filled(model, () => target.Provider.GetAsync(handle.ProviderBatchId, model.ModelId, cancellationToken)).ConfigureAwait(false);
        var job = ToJob(handle, model, batch);
        if (job.Status == BatchStatus.Failed)
        {
            throw new LlmException(
                LlmErrorKind.InvalidRequest, $"{model.Provider} ({model.ModelId}): batch {batch.Id} rejected: {job.Error ?? "no description"}", model.Provider, model.ModelId)
            {
                ModelAlias = model.ModelAlias,
            };
        }

        if (!job.HasResults)
        {
            throw new InvalidOperationException(
                $"Batch {batch.Id} is still running ({job.Status}, {job.Counts.Succeeded + job.Counts.Failed} of {job.Counts.Total} done). Wait for it (WaitAsync) or check later.");
        }

        var raw = await Filled(model, () => target.Provider.GetResultsAsync(batch, model.ModelId, cancellationToken)).ConfigureAwait(false);
        var pricing = model.Pricing;
        var ambiguous = raw.GroupBy(result => result.CustomId, StringComparer.Ordinal)
            .Where(group => string.IsNullOrWhiteSpace(group.Key) || group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var accounting = raw.Select(result => BatchUsageAccounting.Prepare(result, model, ambiguous.Contains(result.CustomId))).ToList();
        var items = accounting.Select(value => value.Item).ToList();
        // The quality of a single item and the completeness of the read are separate. Without the original manifest, even a matching count does not prove the set of IDs.
        var incomplete = raw.Count != job.Counts.Total;
        var knownTotal = accounting.Sum(value => value.Item.Cost ?? 0m);
        decimal? total = incomplete || accounting.Any(value => value.HasUnknownCost) ? null : knownTotal;
        if (total is null) LogUnknownCost(logger, batch.Id, knownTotal, pricing?.Currency ?? "", accounting.Count(value => value.HasUnknownCost), incomplete);

        return new BatchRead(handle, model, new BatchResults(job, items, total, pricing?.Currency), accounting, knownTotal, incomplete);
    }

    public async Task<BatchJob> CancelAsync(string batchId, CancellationToken cancellationToken = default)
    {
        var handle = BatchHandle.Parse(batchId);
        var target = resolve(handle.Model);
        var batch = await Filled(target.Model, () => LiteLlmOnlyHandler.StopWorkAsync(
            () => target.Provider.CancelAsync(handle.ProviderBatchId, target.Model.ModelId, cancellationToken))).ConfigureAwait(false);
        return ToJob(handle, target.Model, batch);
    }

    /// <summary>Checks the requests before sending, so that an error appears immediately and not as a batch rejected an hour later.</summary>
    internal static void Validate(IReadOnlyList<BatchRequest> requests, int maxRequests)
    {
        if (requests.Count == 0)
        {
            throw new ArgumentException("The batch contains no requests.", nameof(requests));
        }

        if (requests.Count > maxRequests)
        {
            throw new ArgumentException($"The batch has {requests.Count} requests; this provider accepts at most {maxRequests}. Split the batch.", nameof(requests));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var request in requests)
        {
            if (request is null || !IsValidCustomId(request.CustomId))
            {
                throw new ArgumentException(
                    $"Request identifier '{request?.CustomId}': 1–64 characters are allowed: letters, digits, '-' and '_' (an Anthropic requirement, applied to all providers).",
                    nameof(requests));
            }

            if (!seen.Add(request.CustomId))
            {
                throw new ArgumentException($"Request identifier '{request.CustomId}' is repeated in the batch; results are matched by it.", nameof(requests));
            }

            if (request.Messages is not { Count: > 0 })
            {
                throw new ArgumentException($"Request '{request.CustomId}' has no messages.", nameof(requests));
            }
        }
    }

    /// <summary>A record for every request (like a regular call, <c>Operation = "batch"</c>) and budget settlement of the total.</summary>
    private async Task RecordAsync(BatchHandle handle, ModelRoute model, List<BatchItemAccounting> items, decimal knownTotal, bool incomplete)
    {
        // The payer from the time of sending, also the default one (the handle has it). A batch without a payer does not charge whoever collects the results.
        var payer = handle.Payer;
        using var sender = LlmBudget.ForOrClear(payer);
        foreach (var value in items)
        {
            var record = CreateUsageRecord(handle.Task, model, value);
            await reporter.ReportAsync(record, CancellationToken.None, payer, exactPayer: true).ConfigureAwait(false);
        }
        if (incomplete)
        {
            // A missing or surplus item is not turned into an invented response. This record only denotes an unknown component of the read.
            var unknown = new BatchAccounting(new UsageDetails(), UsageTokenSource.Unknown, null, model.Pricing?.Currency);
            await reporter.ReportAsync(reporter.BatchItem(handle.Task, model, model.ModelId, unknown, false, LlmErrorKind.ServerError),
                CancellationToken.None, payer, exactPayer: true).ConfigureAwait(false);
        }

        if (budget is null || model.Pricing is null || knownTotal <= 0)
        {
            return;
        }

        if (payer is null)
        {
            LogNoPayer(logger, handle.ProviderBatchId, knownTotal, model.Pricing.Currency);
            return;
        }

        // The cost has already been incurred: a zero reservation that a used-up limit does not refuse, and settlement of the total. A budget of
        // the application that does not know AlreadyIncurred may still refuse; the cost is then only in the usage records, and the log warns.
        try
        {
            var request = new BudgetRequest(payer, handle.Task, model.ModelAlias, 0, model.Pricing.Currency) { AlreadyIncurred = true };
            var reservation = await budget.ReserveAsync(request, CancellationToken.None).ConfigureAwait(false);
            await BudgetGuard.SettleAsync(budget, reservation, knownTotal, logger).ConfigureAwait(false);
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
        {
            LogBudgetRefused(logger, handle.ProviderBatchId, payer.Tenant, knownTotal, ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The batch is paid for and the usage records are already sent: an exception would take the results away, and a retry would
            // record the cost a second time. BudgetGuard.SettleAsync behaves the same way.
            LogBudgetFailed(logger, handle.ProviderBatchId, payer.Tenant, knownTotal, LoggedException.From(ex));
        }
    }

    private LlmUsageRecord CreateUsageRecord(string task, ModelRoute model, BatchItemAccounting value)
    {
        var item = value.Item;
        return !item.Succeeded && item.Chargeability == BatchChargeability.NotChargeable
            ? reporter.BatchFailure(task, model, item.Error?.Kind)
            : reporter.BatchItem(task, model, item.Response?.ModelId ?? model.ModelId, value.Billing, item.Succeeded, item.Error?.Kind);
    }

    private sealed record BatchRead(
        BatchHandle Handle,
        ModelRoute Model,
        BatchResults Results,
        List<BatchItemAccounting> Accounting,
        decimal KnownTotal,
        bool Incomplete);

    private static BatchJob ToJob(BatchHandle handle, ModelRoute model, ProviderBatch batch) => new()
    {
        Id = handle.ToString(),
        ProviderBatchId = batch.Id,
        Task = handle.Task,
        Model = model.ModelAlias,
        Provider = model.Provider,
        Status = batch.Status,
        Counts = batch.Counts,
        CreatedAt = batch.CreatedAt,
        EndedAt = batch.EndedAt,
        ExpiresAt = batch.ExpiresAt,
        Error = batch.Error,
    };

    internal static bool IsValidCustomId(string? value) => value is not null && CustomIdPattern().IsMatch(value);

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex CustomIdPattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "{Task} → {Model}: batch {BatchId} sent ({Count} requests)")]
    private static partial void LogSubmitted(ILogger logger, string task, string model, string batchId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Task} → {Model}: results of batch {BatchId}: {Succeeded} of {Count} succeeded, cost {Cost} {Currency}")]
    private static partial void LogResults(ILogger logger, string task, string model, string batchId, int succeeded, int count, decimal? cost, string currency);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Batch {BatchId}: full cost unknown; known part {KnownCost} {Currency}, items without an amount {UnknownItems}, count mismatch {Incomplete}. The budget covers only the known part.")]
    private static partial void LogUnknownCost(ILogger logger, string batchId, decimal knownCost, string currency, int unknownItems, bool incomplete);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Batch {BatchId}: state check failed ({Kind}); checking again")]
    private static partial void LogPollFailed(ILogger logger, string batchId, LlmErrorKind kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Batch {BatchId} has no payer: the cost {Cost:0.######} {Currency} is in the usage records without a tenant and outside the budget. Submit the batch inside LlmBudget.For or set DefaultSubject")]
    private static partial void LogNoPayer(ILogger logger, string batchId, decimal cost, string currency);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Batch {BatchId}: the budget of tenant {Tenant} refused to settle {Cost} (limit exhausted after sending); the cost is only in the usage records: {Reason}")]
    private static partial void LogBudgetRefused(ILogger logger, string batchId, string tenant, decimal cost, string reason);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Batch {BatchId}: settling {Cost} in the budget of tenant {Tenant} failed; the cost is only in the usage records, check the counters")]
    private static partial void LogBudgetFailed(ILogger logger, string batchId, string tenant, decimal cost, LoggedException exception);
}

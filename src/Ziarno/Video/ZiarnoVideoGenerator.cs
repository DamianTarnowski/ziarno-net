using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Video;

/// <summary>
/// Video clip generator of a task: merges call options with configuration, selects models by state and capabilities, keeps durable budget
/// reservations, issues durable <c>zv1:…</c> handles that survive a process restart, writes <c>video-generation</c> records and marks
/// AI content (<see cref="ZiarnoKeys.AiGenerated"/>).
/// <para>
/// Money: a cost incurred at the provider reaches the budget and the usage records exactly once. A fallback model receives the request
/// only when the provider certainly did not accept the start or clearly reported that the operation failed. An operation that may have
/// started (timeout, polling error) is neither abandoned nor settled at zero: the caller gets an <see cref="LlmException"/> with
/// <see cref="LlmException.PendingOperationId"/>. Across processes the "exactly once" gate is the settlement marker in a durable budget
/// store; within a process it is the memory of settled handles.
/// </para>
/// <para>
/// One caller at a time settles an operation. The others wait for the settlement, not for the usage record, and only on that operation:
/// a usage sink can collect any operation of the generator that reports to it, and a budget notification any other operation.
/// </para>
/// </summary>
[Experimental(ZiarnoDiagnostics.Video)]
internal sealed partial class ZiarnoVideoGenerator(
    VideoTaskRoute route,
    Func<VideoModelRoute, IVideoProvider> providerFactory,
    Func<VideoModelRoute, VideoCapabilities> capabilities,
    TimeSpan defaultPollInterval,
    TimeSpan reservationTtl,
    ModelHealth health,
    UsageReporter reporter,
    RetryOptions retry,
    ILlmBudget? budget,
    BudgetSubject? defaultPayer,
    bool requirePayer,
    bool telemetry,
    TimeProvider time,
    ILogger logger,
    VideoResultCache results) : IZiarnoVideoGenerator
{
    private const string HandlePrefix = "zv1:";

    /// <summary>How long the process remembers settled handles (in-process gate; across processes the marker in the budget does this).</summary>
    private static readonly TimeSpan SettledMemoryTtl = TimeSpan.FromHours(24);

    /// <summary>A budget reservation without durable state (the application's own budget): kept in the process longer than its validity period.</summary>
    private static readonly TimeSpan NonDurableReservationMemory = TimeSpan.FromHours(24);

    private static readonly TimeSpan ProviderCancelTimeout = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, (BudgetReservation Reservation, long ExpiresUnixMs)> _inMemoryReservations = new(StringComparer.Ordinal);
    private readonly RecentIds _settledIds = new(65_536, SettledMemoryTtl, time);
    private readonly ConcurrentDictionary<string, Task> _settling = new(StringComparer.Ordinal);
    private static readonly AsyncLocal<Settlement?> Settling = new();
    private long _lastPruneUnixMs;

    internal int PendingReservations => _inMemoryReservations.Count;

    public async Task<VideoOperation> StartVideoAsync(
        VideoGenerationRequest request, VideoGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var spec = Spec.From(route, request, options, defaultPollInterval);
        var eligible = EligibleCandidates(spec);
        return await StartOnCandidatesAsync(eligible, spec, cancellationToken).ConfigureAwait(false);
    }

    public async Task<VideoOperation> GetVideoAsync(string operationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        var payload = DecodeHandle(operationId);
        if (!string.Equals(payload.Task, route.Task, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Ziarno: the video handle belongs to task '{payload.Task}', but task '{route.Task}' is being polled.",
                nameof(operationId));
        }

        EnsureSamePayer(payload);
        if (results.TryGet(operationId, out var cached))
        {
            return cached;
        }

        var model = StartedOn(payload);
        var provider = providerFactory(model);
        var state = await WithRetriesAsync(
            c => provider.GetAsync(payload.ProviderOperationId, model.ModelId, c),
            hasAlternative: false,
            cancellationToken).ConfigureAwait(false);

        if (state.Status is VideoOperationStatus.Queued or VideoOperationStatus.InProgress)
        {
            return new VideoOperation(
                operationId,
                payload.ProviderOperationId,
                route.Task,
                model.ModelAlias,
                model.Provider,
                model.ModelId,
                state.Status);
        }

        return await FinalizeStateAsync(operationId, payload, model, state).ConfigureAwait(false);
    }

    public async Task<VideoGenerationResult> GenerateVideoAsync(
        VideoGenerationRequest request,
        VideoGenerationOptions? options = null,
        IProgress<VideoOperation>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var spec = Spec.From(route, request, options, defaultPollInterval);
        var eligible = EligibleCandidates(spec);
        var timeout = TimeSpan.FromSeconds(route.Settings.TimeoutSeconds ?? 600);

        LlmException? last = null;
        for (var i = 0; i < eligible.Count; i++)
        {
            var candidate = eligible[i];
            var hasAlternative = i < eligible.Count - 1;
            using var timeoutCts = new CancellationTokenSource(timeout, time);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            // 1. Start. A fallback model only after a start that the provider certainly did not accept.
            VideoOperation current;
            var attempt = new StartAttempt();
            try
            {
                current = await StartSingleModelAsync(candidate, spec, hasAlternative, linkedCts.Token, attempt).ConfigureAwait(false);
            }
            catch (UncertainStartException uncertain)
            {
                throw uncertain.Error;
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                var timeoutError = new LlmException(
                    LlmErrorKind.Timeout,
                    $"Ziarno: the video start in task '{route.Task}' on model '{candidate.ModelAlias}' did not finish within the {timeout.TotalSeconds:0} s limit.",
                    candidate.Provider,
                    candidate.ModelId,
                    innerException: ex)
                {
                    ModelAlias = candidate.ModelAlias,
                };

                // Timeout while the start was being sent: it is unknown whether it was accepted. Before sending (reservation, delay between retries
                // of a certain refusal) the start certainly did not arrive: the reservation is settled at 0 and a fallback model is allowed.
                if (attempt.InFlight)
                {
                    throw UncertainStart(candidate, timeoutError);
                }

                if (!hasAlternative)
                {
                    throw timeoutError;
                }

                LogFailover(logger, route.Task, candidate.ModelAlias, timeoutError.Kind, timeoutError.Message);
                last = timeoutError;
                continue;
            }
            catch (LlmException ex) when (hasAlternative && CanFailover(ex))
            {
                LogFailover(logger, route.Task, candidate.ModelAlias, ex.Kind, Ziarno.Pipeline.FallbackChatClient.FailoverReason(ex));
                last = ex;
                continue;
            }

            progress?.Report(current);
            var handle = current.OperationId;

            // 2. Polling. From this moment the operation may be billable: it is not abandoned and not ordered a second time.
            try
            {
                while (!current.IsCompleted)
                {
                    await Task.Delay(spec.PollInterval, time, linkedCts.Token).ConfigureAwait(false);
                    try
                    {
                        current = await GetVideoAsync(handle, linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (LlmException ex) when (ex.IsTransient)
                    {
                        // Network, 429, 5xx after the retries of one poll are exhausted: keep trying until the timeout.
                        LogPollRetry(logger, route.Task, candidate.ModelAlias, ex.Kind, ex.Message);
                        continue;
                    }
                    catch (LlmException ex)
                    {
                        if (CanFailover(ex))
                        {
                            health.Failure(candidate.ModelAlias, ex);
                        }

                        throw Pending(candidate, ex.Kind, $"polling the video operation failed ({ex.Message}).", handle, ex);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && linkedCts.IsCancellationRequested))
                    {
                        // For example the budget database is unavailable while settling a finished clip: the clip waits at the provider and settlement can be repeated.
                        throw Pending(candidate, LlmErrorKind.Unknown, $"the clip is ready, but settlement failed ({ex.Message}).", handle, ex);
                    }

                    progress?.Report(current);
                }
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                var timeoutError = new LlmException(
                    LlmErrorKind.Timeout,
                    $"video generation in task '{route.Task}' on model '{candidate.ModelAlias}' exceeded the {timeout.TotalSeconds:0} s limit.",
                    candidate.Provider,
                    candidate.ModelId);
                health.Failure(candidate.ModelAlias, timeoutError);
                throw Pending(candidate, LlmErrorKind.Timeout, timeoutError.Message, handle, ex);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller gave up: best-effort cancellation request at the provider; the reservation stays until it expires, because
                // the operation may already have completed and been billed (the handle was in progress).
                await TryCancelAtProviderAsync(candidate, current.ProviderOperationId).ConfigureAwait(false);
                throw;
            }

            if (current.Status == VideoOperationStatus.Completed && current.Result is not null)
            {
                return current.Result;
            }

            // 3. The provider clearly reported a failure: settled at the usage it reported and recorded; a fallback model is allowed.
            var err = new LlmException(
                current.ErrorKind ?? LlmErrorKind.ServerError,
                current.ErrorMessage ?? $"{candidate.Provider} ({candidate.ModelId}): the video operation failed.",
                candidate.Provider,
                candidate.ModelId)
            {
                ModelAlias = candidate.ModelAlias,
            };

            if (hasAlternative && CanFailover(err))
            {
                LogFailover(logger, route.Task, candidate.ModelAlias, err.Kind, Ziarno.Pipeline.FallbackChatClient.FailoverReason(err));
                last = err;
                continue;
            }

            throw err;
        }

        throw last!;
    }

    internal async Task<(string? AnsweredBy, decimal? Cost, string? Problem)> CheckAsync(CancellationToken cancellationToken)
    {
        LlmException? last = null;
        foreach (var model in Order())
        {
            try
            {
                await providerFactory(model).ProbeAsync(model.ModelId, cancellationToken).ConfigureAwait(false);
                return (model.ModelAlias, 0m, null);
            }
            catch (LlmException ex) when (ex is not { Kind: LlmErrorKind.BudgetExceeded, ProviderCode: LlmException.TransportAttemptLimitCode })
            {
                LogCheckFailed(logger, route.Task, model.ModelAlias, ex.Kind, ex.Message);
                last = ex;
            }
        }

        throw last ?? (Exception)new InvalidOperationException($"Ziarno: video task '{route.Task}' has no models.");
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(VideoTaskRoute) ? route
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    /// <summary>The generator is shared by every caller of <c>ai.Video(task)</c>, so disposing it does nothing.</summary>
    public void Dispose()
    {
    }

    /// <summary>
    /// The model as it was when the operation started. The alias may lead to another model or price list by now, and the provider knows the
    /// operation only under the original model. A handle without the model identifier (an earlier format) uses the current route.
    /// </summary>
    private VideoModelRoute StartedOn(VideoHandlePayload payload)
    {
        var current = route.Candidates.FirstOrDefault(c => string.Equals(c.ModelAlias, payload.ModelAlias, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Ziarno: model '{payload.ModelAlias}' from the operation handle no longer exists in the route of task '{route.Task}'.");
        if (payload.ModelId is null)
        {
            return current;
        }

        if (!string.Equals(payload.Provider, current.Provider, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Ziarno: the video operation of task '{route.Task}' was started at provider '{payload.Provider}', but model '{payload.ModelAlias}' " +
                $"now uses provider '{current.Provider}'. Collect the clip with the configuration it was started with.");
        }

        return current with { ModelId = payload.ModelId, Pricing = payload.Pricing };
    }

    private async Task<VideoOperation> StartOnCandidatesAsync(List<VideoModelRoute> eligible, Spec spec, CancellationToken cancellationToken)
    {
        LlmException? last = null;
        for (var i = 0; i < eligible.Count; i++)
        {
            try
            {
                return await StartSingleModelAsync(eligible[i], spec, i < eligible.Count - 1, cancellationToken, new StartAttempt()).ConfigureAwait(false);
            }
            catch (UncertainStartException uncertain)
            {
                throw uncertain.Error;
            }
            catch (LlmException ex) when (i < eligible.Count - 1 && CanFailover(ex))
            {
                LogFailover(logger, route.Task, eligible[i].ModelAlias, ex.Kind, Ziarno.Pipeline.FallbackChatClient.FailoverReason(ex));
                last = ex;
            }
        }

        throw last!;
    }

    private async Task<VideoOperation> StartSingleModelAsync(
        VideoModelRoute model, Spec spec, bool hasAlternative, CancellationToken cancellationToken, StartAttempt attempt)
    {
        var started = time.GetTimestamp();
        var startedUtc = time.GetUtcNow();
        using var activity = telemetry ? ZiarnoTelemetry.StartCall("video_generation", model.Provider, model.ModelId) : null;
        var payer = LlmBudget.Subject ?? defaultPayer;
        BudgetReservation? reservation = null;
        var estimatedCost = 0m;
        VideoCapabilities caps;
        ProviderVideoStartRequest providerRequest;
        ProviderVideoState state;

        try
        {
            estimatedCost = EstimateCost(model, spec);
            reservation = await ReserveAsync(model, payer, estimatedCost, cancellationToken).ConfigureAwait(false);
            caps = capabilities(model);
            var provider = providerFactory(model);
            providerRequest = new ProviderVideoStartRequest(
                model.ModelId,
                spec.Prompt,
                spec.StartImage,
                spec.DurationSeconds,
                spec.Resolution,
                spec.AspectRatio,
                caps.Audio ? spec.Audio : null,
                caps.NegativePrompt ? spec.NegativePrompt : null,
                spec.PersonGeneration,
                spec.Seed,
                spec.Count);

            state = await StartWithRetriesAsync(provider, providerRequest, hasAlternative, attempt, cancellationToken).ConfigureAwait(false);
        }
        catch (VideoStartUncertainException ex)
        {
            // The request may have been accepted: the reservation stays until it expires (money that may have been spent is not released),
            // an error record without cost, no retry and no fallback model.
            var error = UncertainStart(model, ex.Error);
            if (CanFailover(ex.Error))
            {
                health.Failure(model.ModelAlias, ex.Error);
            }

            activity.RecordError(error);
            var record = reporter.Video(route.Task, model, null, spec.Resolution, spec.Audio, time.GetElapsedTime(started), error.Kind);
            await reporter.ReportAsync(record, CancellationToken.None, payer).ConfigureAwait(false);
            throw new UncertainStartException(error);
        }
        catch (Exception ex) when (attempt.InFlight && ex is not LlmException)
        {
            // Cancellation or an unexpected exception while the start was being sent: it is unknown whether the provider accepted the request, so
            // the reservation stays until it expires (not settled at 0).
            throw;
        }
        catch (LlmException ex)
        {
            ex.FillModel(model.ModelAlias, model.Provider, model.ModelId);
            if (CanFailover(ex))
            {
                health.Failure(model.ModelAlias, ex);
            }

            activity.RecordError(ex);
            if (reservation is not null && budget is not null)
            {
                await BudgetGuard.SettleAsync(budget, reservation, 0m, logger).ConfigureAwait(false);
            }

            var record = reporter.Video(route.Task, model, null, spec.Resolution, spec.Audio, time.GetElapsedTime(started), ex.Kind);
            await reporter.ReportAsync(record, CancellationToken.None, payer).ConfigureAwait(false);
            throw;
        }
        catch
        {
            if (reservation is not null && budget is not null)
            {
                await BudgetGuard.SettleAsync(budget, reservation, 0m, logger).ConfigureAwait(false);
            }

            throw;
        }

        // The provider accepted the start: from this moment no error releases the reservation; only collecting the result settles it.
        var durableBudget = reservation is not null && budget is not null ? budget.ExportDurableState(reservation) : null;
        var payload = new VideoHandlePayload(
            route.Task,
            model.ModelAlias,
            state.ProviderOperationId,
            spec.DurationSeconds,
            spec.Resolution,
            caps.Audio && spec.Audio,
            providerRequest.Count,
            startedUtc.ToUnixTimeMilliseconds(),
            payer?.Tenant,
            payer?.User,
            estimatedCost,
            model.Pricing?.Currency,
            durableBudget)
        {
            Scope = payer?.Scope,
            Provider = model.Provider,
            ModelId = model.ModelId,
            Pricing = model.Pricing?.At(startedUtc),
        };

        var operationId = EncodeHandle(payload);
        if (reservation is not null)
        {
            var nowMs = startedUtc.ToUnixTimeMilliseconds();
            PruneReservations(nowMs);
            var keep = durableBudget is null && reservationTtl < NonDurableReservationMemory ? NonDurableReservationMemory : reservationTtl;
            _inMemoryReservations[operationId] = (reservation, nowMs + Math.Max(60_000L, (long)keep.TotalMilliseconds));
        }

        if (state.Status is VideoOperationStatus.Completed or VideoOperationStatus.Failed)
        {
            try
            {
                return await FinalizeStateAsync(operationId, payload, StartedOn(payload), state).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // For example the budget database is unavailable: the handle must not be lost and a fallback model must not receive a second order
                // (kind Unknown does not trigger failover).
                throw Pending(model, LlmErrorKind.Unknown, $"the video operation finished immediately, but settlement failed ({ex.Message}).", operationId, ex);
            }
        }

        return new VideoOperation(
            operationId,
            state.ProviderOperationId,
            route.Task,
            model.ModelAlias,
            model.Provider,
            model.ModelId,
            state.Status);
    }

    /// <summary>
    /// The start is not idempotent (Google accepts neither an idempotency key nor <c>requestId</c> in <c>predictLongRunning</c> and the
    /// Interactions API), so only refusals where the provider certainly did not accept the request are retried: 429, 503 and a failure to
    /// connect before sending. 500, a timeout and a broken connection are not retried (the provider reports uncertain cases
    /// through <see cref="VideoStartUncertainException"/>).
    /// </summary>
    private async Task<ProviderVideoState> StartWithRetriesAsync(
        IVideoProvider provider, ProviderVideoStartRequest request, bool hasAlternative, StartAttempt progress, CancellationToken cancellationToken)
    {
        var timeouts = 0;
        for (var attempt = 0; ; attempt++)
        {
            TimeSpan delay;
            try
            {
                progress.InFlight = true;
                var state = await provider.StartAsync(request, cancellationToken).ConfigureAwait(false);
                progress.InFlight = false;
                return state;
            }
            catch (LlmException ex)
            {
                // A plain LlmException from the provider contract = the start was certainly not accepted (an uncertain one arrives as VideoStartUncertainException).
                progress.InFlight = false;
                if (!IsRefusedForSure(ex) || !ShouldRetry(ex, attempt, ref timeouts, hasAlternative, out delay))
                {
                    throw;
                }

                LogRetry(logger, ex.Provider, ex.ProviderModel ?? ex.ModelAlias, ex.Kind, attempt + 1, (long)delay.TotalMilliseconds);
            }

            await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A settlement in progress, visible to the code that its budget calls.</summary>
    private sealed class Settlement
    {
        public volatile bool Finished;
    }

    /// <summary>Whether the start request is currently on its way to the provider (an interruption then means an uncertain start, not a certain refusal).</summary>
    private sealed class StartAttempt
    {
        public bool InFlight { get; set; }
    }

    /// <summary>A refused start that can be safely retried: 429 or 503 from the provider, or no connection (no HTTP status).</summary>
    private static bool IsRefusedForSure(LlmException error) =>
        error.Kind == LlmErrorKind.RateLimited
        || (error.Kind == LlmErrorKind.Unavailable && error.StatusCode is null or 503);

    private async Task<VideoOperation> FinalizeStateAsync(
        string operationId, VideoHandlePayload payload, VideoModelRoute model, ProviderVideoState state)
    {
        VideoOperation finished;
        LlmUsageRecord? unreported;
        BudgetSubject? recordPayer;
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (_settling.GetOrAdd(operationId, settled.Task) is var current && current != settled.Task)
        {
            if (Settling.Value is { Finished: false } && !current.IsCompleted)
            {
                // The settlement of a video waits for the budget's subscribers. One that collects a video whose settlement is waiting too would
                // block both for good.
                throw new InvalidOperationException(
                    "This video is being settled right now. A budget threshold notification must not collect it and wait; collect it after the notification returns.");
            }

            await current.ConfigureAwait(false);
        }

        var outer = Settling.Value;
        var settlement = Settling.Value = new Settlement();
        try
        {
            if (results.TryGet(operationId, out var existing))
            {
                return existing;
            }

            var elapsedMs = Math.Max(0L, time.GetUtcNow().ToUnixTimeMilliseconds() - payload.StartedUnixMs);
            var duration = TimeSpan.FromMilliseconds(elapsedMs);

            // A completed operation with at least one clip is a success (empty items are skipped): settling at 0 and using a fallback model for
            // a partially successful, billed operation would order the clip a second time.
            var clips = state.Status == VideoOperationStatus.Completed
                ? (state.Clips ?? []).Where(static c => c.Data.Length > 0).ToList()
                : [];
            if (clips.Count > 0)
            {
                var usage = BuildUsage(state.Usage, clips.Count, payload.DurationSeconds, payload.Audio);
                var record = reporter.Video(route.Task, model, usage, payload.Resolution, payload.Audio, duration);

                // Budget first (the "exactly once" gate), then the record: a collection that lost the race does not write a second record. A budget write
                // error aborts the collection without a record: the clip waits at the provider and settlement can be repeated.
                (var outcome, recordPayer) = await SettleOnceAsync(operationId, payload, model, record.Cost ?? 0m).ConfigureAwait(false);
                unreported = outcome != BudgetSettlement.AlreadySettled ? record : null;
                if (unreported is null)
                {
                    LogAlreadySettled(logger, route.Task, model.ModelAlias);
                }

                health.Success(model.ModelAlias);
                var videos = new List<DataContent>(clips.Count);
                foreach (var clip in clips)
                {
                    var content = new DataContent(clip.Data, string.IsNullOrWhiteSpace(clip.MediaType) ? "video/mp4" : clip.MediaType)
                    {
                        AdditionalProperties = new AdditionalPropertiesDictionary
                        {
                            [ZiarnoKeys.AiGenerated] = true,
                            [ZiarnoKeys.Model] = model.ModelAlias,
                            [ZiarnoKeys.Provider] = model.Provider,
                            [ZiarnoKeys.VideoResolution] = payload.Resolution,
                            [ZiarnoKeys.VideoDurationSeconds] = payload.DurationSeconds,
                            [ZiarnoKeys.VideoWithAudio] = payload.Audio,
                        },
                    };
                    videos.Add(content);
                }

                var result = new VideoGenerationResult(
                    videos,
                    model.ModelAlias,
                    model.Provider,
                    model.ModelId,
                    payload.DurationSeconds,
                    payload.Resolution,
                    payload.Audio,
                    usage,
                    record.Cost,
                    record.Currency,
                    state.FilteredCount);

                finished = new VideoOperation(
                    operationId,
                    payload.ProviderOperationId,
                    route.Task,
                    model.ModelAlias,
                    model.Provider,
                    model.ModelId,
                    VideoOperationStatus.Completed,
                    Result: result);
            }
            else
            {
                var error = state.Error ?? (state.FilteredCount > 0
                    ? new LlmException(
                        LlmErrorKind.ContentFiltered,
                        $"{model.Provider} ({model.ModelId}): video rejected by the safety filter ({state.FilteredCount}).",
                        model.Provider,
                        model.ModelId)
                    : new LlmException(
                        LlmErrorKind.ServerError,
                        $"{model.Provider} ({model.ModelId}): the operation completed without a video clip.",
                        model.Provider,
                        model.ModelId));

                error.FillModel(model.ModelAlias, model.Provider, model.ModelId);
                if (CanFailover(error))
                {
                    health.Failure(model.ModelAlias, error);
                }

                // The provider clearly reported a failure: only the usage that it reported is settled (0 without it), also exactly once. Without a
                // clip there is no duration and no number of videos to charge.
                var record = reporter.Video(route.Task, model, state.Usage, payload.Resolution, payload.Audio, duration, error.Kind);
                (var outcome, recordPayer) = await SettleOnceAsync(operationId, payload, model, record.Cost ?? 0m).ConfigureAwait(false);
                unreported = outcome != BudgetSettlement.AlreadySettled ? record : null;

                finished = new VideoOperation(
                    operationId,
                    payload.ProviderOperationId,
                    route.Task,
                    model.ModelAlias,
                    model.Provider,
                    model.ModelId,
                    VideoOperationStatus.Failed,
                    ErrorMessage: error.Message,
                    ErrorKind: error.Kind);
            }

            _settledIds.Add(operationId);
            results.Add(operationId, finished);
        }
        finally
        {
            settlement.Finished = true;
            Settling.Value = outer;   // a settlement around this one is still open when the record is reported below
            _settling.TryRemove(operationId, out _);
            settled.SetResult();
        }

        // Only the caller that settled the operation gets here with a record. Usage sinks belong to the application, so nobody waits for them.
        if (unreported is not null)
        {
            await reporter.ReportAsync(unreported, CancellationToken.None, recordPayer).ConfigureAwait(false);
        }

        return finished;
    }

    /// <summary>
    /// Settle the durable reservation when available. After a restart a budget without durable reservations
    /// receives the known cost as already incurred. When a durable reservation cannot be restored, the clip
    /// stays available for collection after the budget store recovers.
    /// </summary>
    private async Task<(BudgetSettlement Outcome, BudgetSubject? Payer)> SettleOnceAsync(
        string operationId, VideoHandlePayload payload, VideoModelRoute model, decimal amount)
    {
        var payer = payload.Tenant is { } tenant ? new BudgetSubject(tenant, payload.User) { Scope = payload.Scope } : defaultPayer;
        if (_settledIds.Contains(operationId))
        {
            return (BudgetSettlement.AlreadySettled, payer);
        }

        if (budget is null || ResolveReservation(operationId, payload, payer) is not { } reservation)
        {
            if (!string.IsNullOrWhiteSpace(payload.DurableBudget))
            {
                throw Pending(
                    model,
                    LlmErrorKind.Unknown,
                    budget is null
                        ? "the operation finished, but it holds a budget reservation and this process has no budget, so nothing was settled (collect it " +
                          "in a process with the budget that was configured when the operation started)."
                        : "the operation finished, but the configured budget could not restore its reservation, so nothing was settled (it must be the " +
                          "budget that was configured when the operation started).",
                    operationId,
                    inner: null);
            }

            if (budget is not null && payer is not null && amount > 0m)
            {
                await ChargeIncurredAsync(budget, payer, payload, model, amount).ConfigureAwait(false);
            }

            return (BudgetSettlement.Settled, payer);
        }

        var outcome = await BudgetGuard.SettleDurableAsync(budget, reservation, amount).ConfigureAwait(false);
        _inMemoryReservations.TryRemove(operationId, out _);
        return (outcome, reservation.Request.Subject);
    }

    /// <summary>Account for a completed clip even if the budget limit has since been reached. Keep the clip on refusal.</summary>
    private async Task ChargeIncurredAsync(ILlmBudget target, BudgetSubject payer, VideoHandlePayload payload, VideoModelRoute model, decimal amount)
    {
        try
        {
            var request = new BudgetRequest(payer, payload.Task, model.ModelAlias, 0m, payload.Currency ?? model.Pricing?.Currency ?? "USD") { AlreadyIncurred = true };
            var reservation = await target.ReserveAsync(request, CancellationToken.None).ConfigureAwait(false);
            await BudgetGuard.SettleDurableAsync(target, reservation, amount).ConfigureAwait(false);
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
        {
            LogBudgetRefused(logger, payload.Task, model.ModelAlias, amount, ex.Message);
        }
    }

    private BudgetReservation? ResolveReservation(string operationId, VideoHandlePayload payload, BudgetSubject? payer)
    {
        var restorable = payer is not null && !string.IsNullOrWhiteSpace(payload.DurableBudget);
        if (_inMemoryReservations.TryGetValue(operationId, out var inMemory))
        {
            // After the validity period the reservation row may be gone from the budget; the durable state from the handle still settles the cost (without a release).
            if (!restorable || inMemory.ExpiresUnixMs > time.GetUtcNow().ToUnixTimeMilliseconds())
            {
                return inMemory.Reservation;
            }

            _inMemoryReservations.TryRemove(operationId, out _);
        }

        if (!restorable)
        {
            return null;
        }

        // An earlier handle does not name the scope of its reservation. The current payer (the same tenant and user, checked before polling) may
        // supply it; the budget compares the whole subject with the one that made the reservation.
        return Restore(payer!)
            ?? (payload.ModelId is null && payload.Scope is null && (LlmBudget.Subject ?? defaultPayer) is { Scope: not null } current ? Restore(current) : null);

        BudgetReservation? Restore(BudgetSubject subject) => budget!.RestoreDurableReservation(
            new BudgetRequest(subject, payload.Task, payload.ModelAlias, payload.EstimatedCost, payload.Currency ?? "USD") { TimeToLive = reservationTtl },
            payload.DurableBudget!);
    }

    /// <summary>
    /// The handle is not signed, so only the payer that started the operation can collect it (tenant and user from
    /// <see cref="LlmBudget.Subject"/> or the budget's default payer). The application must not accept a handle from a client without its own
    /// access control anyway: this check catches a context mistake, not a forgery.
    /// </summary>
    private void EnsureSamePayer(VideoHandlePayload payload)
    {
        var current = LlmBudget.Subject ?? defaultPayer;
        if (string.Equals(current?.Tenant, payload.Tenant, StringComparison.Ordinal)
            && string.Equals(current?.User, payload.User, StringComparison.Ordinal))
        {
            return;
        }

        throw new UnauthorizedAccessException(
            $"Ziarno: the video handle of task '{payload.Task}' belongs to payer {Describe(payload.Tenant, payload.User)}, but the current flow " +
            $"has {Describe(current?.Tenant, current?.User)}. Collect the result in the context of the same payer (LlmBudget.For or " +
            "a stored ZiarnoContext.Use()); the handle is not signed and must not come from a client without the application's access control.");

        static string Describe(string? tenant, string? user) =>
            tenant is null ? "(no payer)" : user is null ? $"'{tenant}'" : $"'{tenant}/{user}'";
    }

    private async Task TryCancelAtProviderAsync(VideoModelRoute model, string providerOperationId)
    {
        try
        {
            using var limit = new CancellationTokenSource(ProviderCancelTimeout, time);
            var accepted = await providerFactory(model).CancelAsync(providerOperationId, model.ModelId, limit.Token).ConfigureAwait(false);
            LogCancel(logger, route.Task, model.ModelAlias, accepted);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCancelFailed(logger, route.Task, model.ModelAlias, ex.Message);
        }
    }

    private LlmException UncertainStart(VideoModelRoute model, LlmException cause) =>
        new(
            cause.Kind,
            $"{cause.Message} Ziarno does not know whether {model.Provider} accepted the video start request: a billable operation may have started and its handle " +
            "is unknown. No retry and no fallback model (a second clip is not ordered); the budget reservation stays until it expires.",
            cause.Provider ?? model.Provider,
            cause.ProviderModel ?? model.ModelId,
            cause.StatusCode,
            cause.ProviderCode,
            cause.RetryAfter,
            cause)
        {
            ModelAlias = model.ModelAlias,
            ProviderMessage = cause.ProviderMessage,
            ProviderStatus = cause.ProviderStatus,
            ProviderReasons = cause.ProviderReasons,
            IsProviderBillingFailure = cause.IsProviderBillingFailure,
        };

    private static LlmException Pending(VideoModelRoute model, LlmErrorKind kind, string reason, string handle, Exception? inner) =>
        new(
            kind,
            $"Ziarno: {reason} The video operation may have started at the provider and been billed: no fallback model is used and the budget reservation " +
            "is not released; collect the result later through GetVideoAsync(PendingOperationId).",
            model.Provider,
            model.ModelId,
            (inner as LlmException)?.StatusCode,
            (inner as LlmException)?.ProviderCode,
            innerException: inner)
        {
            ModelAlias = model.ModelAlias,
            PendingOperationId = handle,
            ProviderMessage = (inner as LlmException)?.ProviderMessage,
            ProviderStatus = (inner as LlmException)?.ProviderStatus,
            ProviderReasons = (inner as LlmException)?.ProviderReasons ?? [],
            IsProviderBillingFailure = (inner as LlmException)?.IsProviderBillingFailure ?? false,
        };

    private static UsageDetails BuildUsage(UsageDetails? providerUsage, int videoCount, int durationSeconds, bool withAudio)
    {
        var usage = new UsageDetails
        {
            InputTokenCount = providerUsage?.InputTokenCount,
            CachedInputTokenCount = providerUsage?.CachedInputTokenCount,
            OutputTokenCount = providerUsage?.OutputTokenCount,
            ReasoningTokenCount = providerUsage?.ReasoningTokenCount,
            InputTextTokenCount = providerUsage?.InputTextTokenCount,
            InputAudioTokenCount = providerUsage?.InputAudioTokenCount,
            OutputAudioTokenCount = providerUsage?.OutputAudioTokenCount,
            TotalTokenCount = providerUsage?.TotalTokenCount,
            AdditionalCounts = [],
        };

        if (providerUsage?.AdditionalCounts is { } existing)
        {
            foreach (var (k, v) in existing)
            {
                usage.AdditionalCounts[k] = v;
            }
        }

        usage.AdditionalCounts[ZiarnoKeys.Videos] = videoCount;
        usage.AdditionalCounts[ZiarnoKeys.VideoDurationMs] = (long)videoCount * durationSeconds * 1_000L;
        if (withAudio)
        {
            usage.AdditionalCounts[ZiarnoKeys.VideoWithAudio] = 1;
        }

        return usage;
    }

    private decimal EstimateCost(VideoModelRoute model, Spec spec)
    {
        if (model.Pricing is null)
        {
            return 0m;
        }

        var withAudio = spec.Audio && capabilities(model).Audio;
        if (model.Pricing.VideoRatePerSecond(spec.Resolution, withAudio) is { } rate && rate > 0)
        {
            return rate * spec.DurationSeconds * spec.Count;
        }

        var tokensPerSecond = spec.Resolution.ToUpperInvariant() switch
        {
            "360P" => 2_000L,
            "480P" => 3_500L,
            "720P" => 6_000L,
            "1080P" => 11_000L,
            _ => 22_000L,
        };
        var textIn = Tokens.TokenEstimator.ForProviderType(model.ProviderType).EstimateText(spec.Prompt);
        var imageIn = spec.StartImage is not null ? 1_500L : 0L;
        var videoOut = tokensPerSecond * spec.DurationSeconds * spec.Count;
        var estimate = new UsageDetails
        {
            InputTokenCount = textIn + imageIn,
            InputTextTokenCount = textIn,
            OutputTokenCount = videoOut + 1_000L,
            AdditionalCounts = new()
            {
                [ZiarnoKeys.ImageInputTokens] = imageIn,
                [ZiarnoKeys.VideoOutputTokens] = videoOut,
                [ZiarnoKeys.Videos] = spec.Count,
                [ZiarnoKeys.VideoDurationMs] = (long)spec.Count * spec.DurationSeconds * 1_000L,
            },
        };
        return model.Pricing.CalculateVideo(estimate, spec.Resolution, withAudio);
    }

    private async ValueTask<BudgetReservation?> ReserveAsync(
        VideoModelRoute model, BudgetSubject? payer, decimal estimatedCost, CancellationToken cancellationToken)
    {
        if (budget is null)
        {
            return null;
        }

        var what = $"Video {route.Task}";
        BudgetGuard.RequirePayer(payer, requirePayer, what);
        if (payer is null || model.Pricing is null)
        {
            return null;
        }

        return await BudgetGuard.ReserveAsync(
            budget,
            payer,
            requirePayer,
            what,
            route.Task,
            model.ModelAlias,
            estimatedCost,
            model.Pricing.Currency,
            reservationTtl,
            cancellationToken).ConfigureAwait(false);
    }

    private List<VideoModelRoute> EligibleCandidates(Spec spec)
    {
        var order = Order();
        var eligible = order.Where(c => Fits(c, spec, out _)).ToList();
        if (eligible.Count == 0)
        {
            Fits(order[0], spec, out var reason);
            var unconfigured = route.Candidates.Where(c => !order.Contains(c) && Fits(c, spec, out _)).Select(c => c.ModelAlias).ToList();
            throw new NotSupportedException(
                $"Ziarno: video task '{route.Task}': no model meets the request: {reason}" +
                (unconfigured.Count == 0 ? "." : $" (would fit: {string.Join(", ", unconfigured)}, without credentials)."));
        }

        // Pricing without a rate for the requested resolution would silently give a cost of 0, so it is an error before the billable operation
        // (startup validation checks the resolution from the task configuration; this also covers one given in code).
        foreach (var model in eligible)
        {
            var caps = capabilities(model);
            if (model.Pricing is { } pricing && !VideoCatalog.HasVideoRate(pricing, caps, spec.Resolution, spec.Audio && caps.Audio))
            {
                throw new InvalidOperationException(
                    $"Ziarno: video task '{route.Task}': the pricing of model '{model.ModelAlias}' has no rate for resolution '{spec.Resolution}'" +
                    $"{(spec.Audio && caps.Audio ? " with audio" : "")} (VideoPerSecondByResolution / VideoPerSecond" +
                    $"{(caps.BilledByTokens ? " or VideoOutputPerMillion" : "")}). Set a price of 0 explicitly.");
            }
        }

        return eligible;
    }

    private List<VideoModelRoute> Order() => health.Order(route.Candidates, static c => c.ModelAlias);

    private bool Fits(VideoModelRoute model, Spec spec, out string reason)
    {
        var caps = capabilities(model);
        reason = spec.StartImage is not null && !caps.StartImage ? $"model '{model.ModelAlias}' does not accept a start frame"
            : !caps.Resolutions.Contains(spec.Resolution, StringComparer.OrdinalIgnoreCase) ? $"model '{model.ModelAlias}' does not support resolution '{spec.Resolution}'"
            : !caps.AspectRatios.Contains(spec.AspectRatio, StringComparer.OrdinalIgnoreCase) ? $"model '{model.ModelAlias}' does not support aspect ratio '{spec.AspectRatio}'"
            : !caps.AcceptsDuration(spec.DurationSeconds)
                ? $"model '{model.ModelAlias}' accepts a duration of {(caps.Durations is { } allowed ? string.Join("/", allowed) : $"{caps.MinDurationSeconds}–{caps.MaxDurationSeconds}")} s (requested {spec.DurationSeconds} s)"
            : spec.Count > Math.Max(caps.MaxVideosPerRequest, 1)
                ? $"model '{model.ModelAlias}' produces at most {Math.Max(caps.MaxVideosPerRequest, 1)} clip(s) in one request (requested {spec.Count})"
            : "";
        return reason.Length == 0;
    }

    private static bool CanFailover(LlmException error) =>
        !(error.Kind == LlmErrorKind.BudgetExceeded && string.Equals(error.ProviderCode, LlmException.TransportAttemptLimitCode, StringComparison.Ordinal))
        && error.Kind is LlmErrorKind.RateLimited or LlmErrorKind.QuotaExhausted
            or LlmErrorKind.Unavailable or LlmErrorKind.ServerError or LlmErrorKind.Timeout or LlmErrorKind.Unauthorized or LlmErrorKind.BudgetExceeded;

    private async Task<T> WithRetriesAsync<T>(Func<CancellationToken, Task<T>> call, bool hasAlternative, CancellationToken cancellationToken)
    {
        var timeouts = 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(cancellationToken).ConfigureAwait(false);
            }
            catch (LlmException ex) when (ShouldRetry(ex, attempt, ref timeouts, hasAlternative, out var delay))
            {
                LogRetry(logger, ex.Provider, ex.ProviderModel ?? ex.ModelAlias, ex.Kind, attempt + 1, (long)delay.TotalMilliseconds);
                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private bool ShouldRetry(LlmException error, int attempt, ref int timeouts, bool hasAlternative, out TimeSpan delay)
    {
        var before = timeouts;
        if (error.Kind == LlmErrorKind.Timeout)
        {
            timeouts++;
        }

        return RetryPolicy.ShouldRetry(error, attempt, retry, hasAlternative ? FailoverAlternatives.Yes : null, before, out delay);
    }

    private static string EncodeHandle(VideoHandlePayload payload)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, VideoHandleJsonContext.Default.VideoHandlePayload);
        var base64Url = Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return HandlePrefix + base64Url;
    }

    private static VideoHandlePayload DecodeHandle(string operationId)
    {
        if (!operationId.StartsWith(HandlePrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("Ziarno: invalid video operation handle (expected prefix zv1:).", nameof(operationId));
        }

        var body = operationId[HandlePrefix.Length..].Replace('-', '+').Replace('_', '/');
        var mod = body.Length % 4;
        if (mod is 2 or 3)
        {
            body += new string('=', 4 - mod);
        }
        else if (mod == 1)
        {
            throw new ArgumentException("Ziarno: corrupted video operation handle.", nameof(operationId));
        }

        try
        {
            var bytes = Convert.FromBase64String(body);
            return JsonSerializer.Deserialize(bytes, VideoHandleJsonContext.Default.VideoHandlePayload)
                ?? throw new ArgumentException("Ziarno: empty video operation handle.", nameof(operationId));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new ArgumentException("Ziarno: invalid format of the video operation handle.", nameof(operationId), ex);
        }
    }

    /// <summary>
    /// Time-based rule: a reservation in process memory lives as long as its validity period in the budget (without durable state, at least
    /// 24 h); after that, collecting the result settles the cost from the durable state in the handle. Cleanup runs at most once a minute.
    /// </summary>
    private void PruneReservations(long nowUnixMs)
    {
        var last = Interlocked.Read(ref _lastPruneUnixMs);
        if (nowUnixMs - last < 60_000L || Interlocked.CompareExchange(ref _lastPruneUnixMs, nowUnixMs, last) != last)
        {
            return;
        }

        foreach (var (key, entry) in _inMemoryReservations)
        {
            if (entry.ExpiresUnixMs <= nowUnixMs)
            {
                _inMemoryReservations.TryRemove(key, out _);
            }
        }
    }

    private sealed class UncertainStartException(LlmException error) : Exception(error.Message, error)
    {
        public LlmException Error { get; } = error;
    }

    private sealed record Spec(
        string Prompt,
        DataContent? StartImage,
        int DurationSeconds,
        string Resolution,
        string AspectRatio,
        bool Audio,
        string? NegativePrompt,
        string? PersonGeneration,
        int? Seed,
        int Count,
        TimeSpan PollInterval)
    {
        public static Spec From(VideoTaskRoute route, VideoGenerationRequest request, VideoGenerationOptions? options, TimeSpan defaultPollInterval)
        {
            var settings = route.Settings;
            if (string.IsNullOrWhiteSpace(request.Prompt))
            {
                throw new ArgumentException("Ziarno: missing video scene description (Prompt).", nameof(request));
            }

            DataContent? startImage = null;
            if (request.OriginalMedia is { Count: > 0 } media)
            {
                if (media.Count > 1)
                {
                    throw new ArgumentException("Ziarno: video generation accepts at most one start frame in OriginalMedia.", nameof(request));
                }

                startImage = media[0] is DataContent { Data.Length: > 0 } data
                    ? data
                    : throw new ArgumentException("Ziarno: the video start frame must be a DataContent with non-empty image bytes.", nameof(request));
            }

            var duration = options?.Duration is { } ts ? (int)Math.Round(ts.TotalSeconds)
                : options?.DurationSeconds ?? settings.DurationSeconds ?? 4;
            if (duration is < 1 or > VideoCatalog.MaxDurationSeconds)
            {
                throw new ArgumentOutOfRangeException(nameof(options), duration, $"Ziarno: video duration {duration} s: allowed 1–{VideoCatalog.MaxDurationSeconds} s.");
            }

            var resolution = VideoCatalog.NormalizeResolution(options?.Resolution)
                ?? VideoCatalog.NormalizeResolution(settings.Resolution)
                ?? VideoCatalog.DefaultResolution;
            if (!VideoCatalog.Resolutions.Contains(resolution, StringComparer.Ordinal))
            {
                throw new ArgumentException($"Ziarno: unknown video resolution '{resolution}' ({string.Join(", ", VideoCatalog.Resolutions)}).", nameof(options));
            }

            var aspect = (options?.AspectRatio ?? settings.AspectRatio ?? "16:9").Trim();
            if (!ImageSizes.TryParseAspectRatio(aspect, out _))
            {
                throw new ArgumentException($"Ziarno: aspect ratio '{aspect}': expected 'width:height', for example 16:9.", nameof(options));
            }

            var personGeneration = (options?.PersonGeneration ?? settings.PersonGeneration)?.Trim().ToLowerInvariant();
            if (personGeneration is not null && !VideoCatalog.PersonGenerationModes.Contains(personGeneration, StringComparer.Ordinal))
            {
                throw new ArgumentException(
                    $"Ziarno: PersonGeneration '{personGeneration}': allowed values: {string.Join(", ", VideoCatalog.PersonGenerationModes)}.",
                    nameof(options));
            }

            var count = options?.Count ?? settings.Count ?? 1;
            if (count is < 1 or > VideoCatalog.MaxCount)
            {
                throw new ArgumentOutOfRangeException(nameof(options), count, $"Ziarno: number of clips {count}: allowed 1–{VideoCatalog.MaxCount}.");
            }

            var pollInterval = options?.PollInterval ?? defaultPollInterval;
            if (pollInterval < TimeSpan.FromMilliseconds(1) || pollInterval > TimerLimits.Max)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options), pollInterval, $"Ziarno: PollInterval must be between 1 ms and {TimerLimits.MaxSeconds} s.");
            }

            var instructions = string.Join(
                "\n\n",
                new[] { settings.Instructions, options?.Instructions }
                    .Where(static s => !string.IsNullOrWhiteSpace(s))
                    .Select(static s => s!.Trim()));
            var prompt = instructions.Length == 0 ? request.Prompt.Trim() : $"{instructions}\n\n{request.Prompt.Trim()}";
            var negative = string.Join(
                ", ",
                new[] { settings.NegativePrompt, options?.NegativePrompt }
                    .Where(static s => !string.IsNullOrWhiteSpace(s))
                    .Select(static s => s!.Trim()));

            return new Spec(
                prompt,
                startImage,
                duration,
                resolution,
                aspect,
                options?.Audio ?? settings.Audio ?? true,
                negative.Length == 0 ? null : negative,
                personGeneration,
                options?.Seed,
                count,
                pollInterval);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider}/{Model} returned {Kind}, retry {Attempt} in {DelayMs} ms")]
    private static partial void LogRetry(ILogger logger, string? provider, string? model, LlmErrorKind kind, int attempt, long delayMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: model {Model} failed ({Kind}: {Reason}), trying the next one")]
    private static partial void LogFailover(ILogger logger, string task, string model, LlmErrorKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: polling the video operation on {Model} failed ({Kind}: {Reason}), retrying within the timeout")]
    private static partial void LogPollRetry(ILogger logger, string task, string model, LlmErrorKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Task}: the video operation on {Model} was settled earlier (the handle was collected elsewhere), no second record")]
    private static partial void LogAlreadySettled(ILogger logger, string task, string model);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: budget declined settlement for a completed video on {Model} ({Cost}). Only the usage record has the cost. Reason: {Reason}")]
    private static partial void LogBudgetRefused(ILogger logger, string task, string model, decimal cost, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Task}: cancellation request for the video operation on {Model}, accepted: {Accepted}")]
    private static partial void LogCancel(ILogger logger, string task, string model, bool accepted);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: cancelling the video operation on {Model} failed ({Reason})")]
    private static partial void LogCancelFailed(ILogger logger, string task, string model, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Check of video task {Task}: model {Model} does not work ({Kind}: {Reason})")]
    private static partial void LogCheckFailed(ILogger logger, string task, string model, LlmErrorKind kind, string reason);
}

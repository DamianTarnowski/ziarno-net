using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Budgets;
using Ziarno.Pipeline;

namespace Ziarno.Speech;

/// <summary>
/// Shared by synthesis and transcription: model order by health (without credentials — skipped, circuit open — last), retries as in chat
/// (Retry-After, backoff; a timeout with a fallback model available fails over immediately), which errors switch the model, budget
/// (reservation of the estimate, settlement of the cost from the record), OpenTelemetry trace and usage records.
/// </summary>
internal sealed partial class SpeechRunner(
    string task,
    string operation,
    ModelHealth health,
    UsageReporter reporter,
    RetryOptions retry,
    ILlmBudget? budget,
    BudgetSubject? defaultPayer,
    bool requirePayer,
    bool telemetry,
    TimeProvider time,
    ILogger logger)
{
    /// <summary>Models in the order they are tried: without unconfigured ones, those with an open circuit breaker last.</summary>
    public List<SpeechModelRoute> Order(IReadOnlyList<SpeechModelRoute> candidates) => health.Order(candidates, static c => c.ModelAlias);

    private string What => operation == "text-to-speech" ? $"Speech synthesis {task}" : $"Transcription {task}";

    /// <summary>Refuses a call without a payer when the budget requires one; the same check as in <see cref="ReserveAsync"/>, before any work.</summary>
    public void RequirePayer()
    {
        if (budget is not null)
        {
            BudgetGuard.RequirePayer(LlmBudget.Subject ?? defaultPayer, requirePayer, What);
        }
    }

    /// <summary>Errors after which the next model is worth trying (as in chat, without the content filter and the hard limit of transport attempts).</summary>
    public static bool CanFailover(LlmException error) =>
        !(error.Kind == LlmErrorKind.BudgetExceeded && string.Equals(error.ProviderCode, LlmException.TransportAttemptLimitCode, StringComparison.Ordinal))
        && error.Kind is LlmErrorKind.RateLimited or LlmErrorKind.QuotaExhausted
            or LlmErrorKind.Unavailable or LlmErrorKind.ServerError or LlmErrorKind.Timeout or LlmErrorKind.Unauthorized or LlmErrorKind.BudgetExceeded;

    /// <summary>One request to the provider with retries of transient errors.</summary>
    public async Task<T> WithRetriesAsync<T>(
        Func<CancellationToken, Task<T>> call, bool hasAlternative, CancellationToken cancellationToken, Action<UsageDetails>? billed = null)
    {
        var timeouts = 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The provider may have billed an attempt that failed or was cancelled: the usage of every attempt goes to the record, also of a retried one.
                if (BilledUsage.Take(ex) is { } usage)
                {
                    billed?.Invoke(usage);
                }

                if (ex is not LlmException error || !ShouldRetry(error, attempt, ref timeouts, hasAlternative, out var delay))
                {
                    throw;
                }

                LogRetry(logger, error.Provider, error.ProviderModel ?? error.ModelAlias, error.Kind, attempt + 1, (long)delay.TotalMilliseconds);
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

    /// <summary>Budget reservation before the model call (null — no budget, payer or pricing).</summary>
    public async ValueTask<BudgetReservation?> ReserveAsync(SpeechModelRoute model, Func<UsageDetails> estimate, CancellationToken cancellationToken)
    {
        if (budget is null)
        {
            return null;
        }

        var payer = LlmBudget.Subject ?? defaultPayer;
        RequirePayer();
        if (payer is null || model.Pricing is null)
        {
            return null;
        }

        return await BudgetGuard.ReserveAsync(
            budget, payer, requirePayer, What, task, model.ModelAlias, model.Pricing.Calculate(estimate()), model.Pricing.Currency, cancellationToken)
            .ConfigureAwait(false);
    }

    public ValueTask SettleAsync(BudgetReservation? reservation, decimal cost) =>
        reservation is null || budget is null ? ValueTask.CompletedTask : BudgetGuard.SettleAsync(budget, reservation, cost, logger);

    public Activity? StartActivity(SpeechModelRoute model) =>
        telemetry ? ZiarnoTelemetry.StartCall(ZiarnoTelemetry.NormalizeOperationName(operation), model.Provider, model.ModelId) : null;

    /// <summary>Successful call: model health, usage record (cost from pricing), trace.</summary>
    public async ValueTask<LlmUsageRecord> SuccessAsync(
        SpeechModelRoute model, UsageDetails? usage, long audioMs, TimeSpan duration, Activity? activity, BudgetSubject? payer = null)
    {
        health.Success(model.ModelAlias);
        var record = reporter.Speech(task, model, operation, usage, audioMs, duration);
        activity.RecordUsage(record.InputTokens, record.OutputTokens, record.ProviderModelId);
        await reporter.ReportAsync(record, CancellationToken.None, payer).ConfigureAwait(false);
        return record;
    }

    /// <summary>
    /// Call interrupted by the consumer (cancellation or early exit from the stream) after some chunks were done: an <c>abandoned</c> record
    /// (<c>Success = false</c>, <c>Error = null</c>), without marking the OTel trace as a provider error and without triggering the circuit
    /// breaker.
    /// </summary>
    public async ValueTask<decimal> InterruptedAsync(
        SpeechModelRoute model, UsageDetails? paid, TimeSpan duration, BudgetSubject? payer = null)
    {
        var record = reporter.Speech(task, model, "abandoned", paid is not null && HasUsage(paid) ? paid : null, 0, duration, error: null);
        await reporter.ReportAsync(record, CancellationToken.None, payer).ConfigureAwait(false);
        return record.Cost ?? 0;
    }

    /// <summary>
    /// Failed call: model health, trace, failure record; when part of the work was already paid for (dialog lines before the error), an
    /// <c>abandoned</c> record with the cost of that part.
    /// </summary>
    public async ValueTask<decimal> FailureAsync(
        SpeechModelRoute model, LlmException error, UsageDetails? paid, TimeSpan duration, Activity? activity, bool failover,
        bool? recordHealth = null, BudgetSubject? payer = null)
    {
        error.FillModel(model.ModelAlias, model.Provider, model.ModelId);   // model fields in the error, also for errors from the budget
        if (recordHealth ?? failover)
        {
            health.Failure(model.ModelAlias, error);
        }

        if (failover)
        {
            LogFailover(logger, task, model.ModelAlias, error.Kind, Ziarno.Pipeline.FallbackChatClient.FailoverReason(error));
        }

        activity.RecordError(error);
        var record = paid is not null && HasUsage(paid)
            ? reporter.Speech(task, model, "abandoned", paid, 0, duration, error.Kind)
            : reporter.Speech(task, model, operation, null, 0, duration, error.Kind);
        await reporter.ReportAsync(record, CancellationToken.None, payer).ConfigureAwait(false);
        return record.Cost ?? 0;
    }

    private static bool HasUsage(UsageDetails usage) =>
        (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0) > 0 || usage.AdditionalCounts is { Count: > 0 };

    /// <summary>
    /// A call that ended with an exception outside the provider contract (cancellation, a recording that cannot be read) after the provider
    /// had already billed something: the usage is recorded and settled, and the caller gets the original exception.
    /// </summary>
    public ValueTask<decimal> PaidFailureAsync(SpeechModelRoute model, Exception error, UsageDetails? paid, TimeSpan duration, Activity? activity, BudgetSubject? payer = null) =>
        FailureAsync(
            model,
            new LlmException(LlmErrorKind.Unknown, error is OperationCanceledException ? "canceled" : error.Message, model.Provider, model.ModelId, innerException: error),
            paid, duration, activity, failover: false, payer: payer);

    /// <summary>Total usage of several requests (lines, parts of a dialog).</summary>
    public static UsageDetails Sum(UsageDetails? total, UsageDetails? next)
    {
        if (next is null)
        {
            return total ?? new UsageDetails();
        }

        total ??= new UsageDetails();
        total.Add(next);
        return total;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider}/{Model} returned {Kind} — retry {Attempt} in {DelayMs} ms")]
    private static partial void LogRetry(ILogger logger, string? provider, string? model, LlmErrorKind kind, int attempt, long delayMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Task}: model {Model} failed ({Kind}: {Reason}) — trying the next one")]
    private static partial void LogFailover(ILogger logger, string task, string model, LlmErrorKind kind, string reason);
}

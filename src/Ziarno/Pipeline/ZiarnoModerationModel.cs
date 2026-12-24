using Ziarno.Providers;

namespace Ziarno.Pipeline;

/// <summary>
/// Moderation classifier from configuration: retries after 429/5xx as in chat, an OpenTelemetry trace and a usage record
/// (<c>Operation = "moderation"</c>, cost from the model's pricing; <c>omni-moderation-latest</c> is free, so without pricing it is 0).
/// It does not use the tenant's budget: a free classifier has nothing to reserve.
/// </summary>
internal sealed class ZiarnoModerationModel(
    ModelRoute model,
    LlmException? notConfigured,
    Func<IModerationProvider> provider,
    UsageReporter reporter,
    TimeProvider time) : IZiarnoModerationModel
{
    private static readonly RetryOptions Retry = new() { MaxRetries = 2, BaseDelayMs = 500, MaxDelayMs = 5_000, MaxRetryAfterSeconds = 10 };

    public string Alias => model.ModelAlias;

    public async Task<ModerationModelResponse> ModerateAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Any(i => i is null))
        {
            throw new ArgumentException("A text to moderate must not be null.", nameof(inputs));
        }

        if (inputs.Count == 0)
        {
            return new ModerationModelResponse(model.ModelId, []);
        }

        if (notConfigured is not null)
        {
            throw notConfigured.FillModel(model.ModelAlias, model.Provider, model.ModelId);
        }

        using var activity = ZiarnoTelemetry.StartCall("moderation", model.Provider, model.ModelId);
        var started = time.GetTimestamp();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var response = await provider().ModerateAsync(model.ModelId, inputs, cancellationToken).ConfigureAwait(false);
                if (response.Results.Count != inputs.Count)
                {
                    throw new LlmException(
                        LlmErrorKind.ServerError, $"{model.Provider} ({model.ModelId}): {response.Results.Count} moderation results for {inputs.Count} texts.",
                        model.Provider, model.ModelId);
                }

                await reporter.ReportAsync(Record(response.Model, time.GetElapsedTime(started), null), CancellationToken.None).ConfigureAwait(false);
                return response;
            }
            catch (LlmException ex) when (RetryPolicy.ShouldRetry(ex, attempt, Retry, out var delay))
            {
                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
            }
            catch (LlmException ex)
            {
                ex.FillModel(model.ModelAlias, model.Provider, model.ModelId);   // so that the error names the model it concerns
                activity.RecordError(ex);
                await reporter.ReportAsync(Record(null, time.GetElapsedTime(started), ex.Kind), CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
    }

    private LlmUsageRecord Record(string? providerModelId, TimeSpan duration, LlmErrorKind? error) => new()
    {
        Task = "moderation:" + model.ModelAlias,
        Tenant = Budgets.LlmBudget.Subject?.Tenant,
        User = Budgets.LlmBudget.Subject?.User,
        Model = model.ModelAlias,
        Provider = model.Provider,
        ProviderModelId = providerModelId ?? model.ModelId,
        Operation = "moderation",
        TokenSource = error is null ? UsageTokenSource.UnitBilled : UsageTokenSource.Estimate,
        Cost = error is null ? model.Pricing?.Calculate(0, 0, 0) : null,
        Currency = error is null ? model.Pricing?.Currency : null,
        Duration = duration,
        Success = error is null,
        Error = error,
        Timestamp = time.GetUtcNow(),
    };
}

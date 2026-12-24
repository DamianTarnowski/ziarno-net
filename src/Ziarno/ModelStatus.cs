namespace Ziarno;

/// <summary>Model state according to the circuit breaker.</summary>
public enum ModelState
{
    /// <summary>The last call succeeded, or the model has not been called yet.</summary>
    Healthy,

    /// <summary>Recent calls failed, but the model is not being skipped yet.</summary>
    Failing,

    /// <summary>
    /// The model is skipped until <see cref="ModelStatus.SkippedUntil"/> and tasks go to the fallback models; without a fallback the model is
    /// still called (an attempt is better than no answer).
    /// </summary>
    Skipped,

    /// <summary>
    /// The model's provider had no credentials at startup (API key, ADC file) and <see cref="ZiarnoOptions.FailOnMissingCredentials"/>
    /// = false: the model is skipped until a restart with a correct configuration. Tasks go to the fallback models; without a fallback the
    /// call ends immediately with <see cref="LlmException"/> (without contacting the provider). <see cref="ModelStatus.LastError"/> describes
    /// what is missing; the kind is <see cref="LlmErrorKind.Unauthorized"/>.
    /// </summary>
    NotConfigured,
}

/// <summary>
/// State of one model (an alias from <c>Ziarno:Models</c>) for an admin screen, a health check or an alert, e.g. "flash: skipped until
/// 11:40, QuotaExhausted: billing disabled". The state lives in process memory; after a restart models start healthy.
/// </summary>
/// <param name="Model">Model alias, or "embeddings:name" for an embedding generator.</param>
/// <param name="State">Healthy, failing, skipped or not configured (missing provider credentials).</param>
/// <param name="ConsecutiveFailures">Consecutive errors since the last success (excluding errors while the model is skipped).</param>
/// <param name="LastErrorKind">Kind of the last error (also one from before the last success).</param>
/// <param name="LastError">Text of the last provider error (shortened; without request data).</param>
/// <param name="LastErrorAt">When the last error occurred.</param>
/// <param name="LastSuccessAt">Last successful call.</param>
/// <param name="SkippedUntil">Until when the model is skipped (only in the <see cref="ModelState.Skipped"/> state).</param>
public sealed record ModelStatus(
    string Model,
    ModelState State,
    int ConsecutiveFailures,
    LlmErrorKind? LastErrorKind,
    string? LastError,
    DateTimeOffset? LastErrorAt,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? SkippedUntil);

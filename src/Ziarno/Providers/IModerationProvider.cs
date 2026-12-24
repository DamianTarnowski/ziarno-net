namespace Ziarno.Providers;

/// <summary>
/// The provider's moderation classifier; currently OpenAI <c>/v1/moderations</c> (<c>omni-moderation-latest</c>, free).
/// Microsoft.Extensions.AI has no moderation abstraction, so this is Ziarno's own contract. Several texts go in one request, and results come
/// in the order of the texts. HTTP errors are a <see cref="LlmException"/>.
/// </summary>
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public interface IModerationProvider
{
    Task<ModerationModelResponse> ModerateAsync(string modelId, IReadOnlyList<string> inputs, CancellationToken cancellationToken);
}

/// <summary>Response of a moderation classifier: the model at the provider and a result per text (in input order).</summary>
public sealed record ModerationModelResponse(string? Model, IReadOnlyList<ModerationModelResult> Results);

/// <summary>
/// Result for one text: whether the provider flagged it, scores 0–1 per provider category (OpenAI: <c>harassment</c>,
/// <c>harassment/threatening</c>, <c>hate</c>, <c>self-harm/intent</c>, <c>self-harm/instructions</c>, <c>sexual/minors</c>…)
/// and the categories the provider flagged by its own thresholds.
/// </summary>
public sealed record ModerationModelResult(bool Flagged, IReadOnlyDictionary<string, double> Scores, IReadOnlyCollection<string> FlaggedCategories);

/// <summary>Moderation classifier from <c>Ziarno:Models</c>: usage and cost go to the records as in chat.</summary>
public interface IZiarnoModerationModel
{
    /// <summary>Model alias from configuration.</summary>
    string Alias { get; }

    Task<ModerationModelResponse> ModerateAsync(IReadOnlyList<string> inputs, CancellationToken cancellationToken = default);
}

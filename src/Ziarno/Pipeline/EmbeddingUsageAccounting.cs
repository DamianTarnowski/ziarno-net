using Microsoft.Extensions.AI;
using Ziarno.Tokens;

namespace Ziarno.Pipeline;

/// <summary>One rule for the record and the budget; the raw MEAI usage is never filled in with an estimate.</summary>
internal static class EmbeddingUsageAccounting
{
    /// <summary>
    /// Providers whose generator reports the complete token count in <c>InputTokenCount</c>, or null when it is missing (with a lower bound in
    /// <see cref="ZiarnoKeys.EmbeddingProviderInputTokens"/>): OpenAI and Azure, Vertex, Gemini API and Ollama. Others (e.g. an application's
    /// own provider) get <see cref="UsageTokenSource.Unknown"/>, because it is not known whether their zero means "zero" or "missing".
    /// </summary>
    public static bool Applies(EmbeddingRoute route) => route.ProviderType is { } type && ReportingProviders.Contains(type);

    private static readonly HashSet<string> ReportingProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "OpenAI", "AzureOpenAI", "Vertex", "GeminiApi", "Ollama",
    };

    public static long Estimate(EmbeddingRoute route, IEnumerable<string> inputs) => inputs.Sum(TokenEstimator.ForProviderType(route.ProviderType).EstimateText);

    public static EmbeddingAccounting Resolve(EmbeddingRoute route, UsageDetails? usage, long estimate, int inputCount)
    {
        var tokens = usage?.InputTokenCount ?? 0;
        var source = UsageTokenSource.Unknown;
        if (Applies(route) && inputCount > 0)
        {
            if (usage?.InputTokenCount is long reported && reported >= 0)
            {
                tokens = reported;
                source = UsageTokenSource.Provider;
            }
            else
            {
                var lowerBound = usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.EmbeddingProviderInputTokens, out var known) == true ? Math.Max(0, known) : 0;
                tokens = Math.Max(Math.Max(0, estimate), lowerBound);
                source = UsageTokenSource.Estimate;
            }
        }
        return new(tokens, source, route.Pricing?.Calculate(tokens, 0, 0));
    }
}

internal readonly record struct EmbeddingAccounting(long InputTokens, UsageTokenSource TokenSource, decimal? Cost);

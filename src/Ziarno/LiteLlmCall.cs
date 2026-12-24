using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Headers;

namespace Ziarno;

/// <summary>Metadata of a single attempt at the gateway, without request content or credentials.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record LiteLlmCall
{
    /// <summary>Identifier assigned before sending. It stays available after the connection breaks.</summary>
    public required string ClientAttemptId { get; init; }

    public string? CallId { get; init; }
    public string? DeploymentId { get; init; }

    /// <summary>Data class checked by the local rule when this request was sent.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DataClass { get; init; }

    public string? ModelGroup { get; init; }
    public string? GatewayVersion { get; init; }
    public int? StatusCode { get; init; }
    public int? Retries { get; init; }
    public int? Fallbacks { get; init; }
    public string? AppliedGuardrails { get; init; }

    /// <summary>Revision named in the condition for sending to a verified deployment.</summary>
    public string? PinnedModelRevision { get; init; }
    public string? PinnedConfigurationRevision { get; init; }
    public string? PromptSha256 { get; init; }

    /// <summary>The attempt may have reached the model, but the pipeline did not obtain a final result.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OutcomeUnknown { get; init; }

    /// <summary>Cost read from the header. Zero may mean that the gateway did not recognize a rate.</summary>
    public decimal? HeaderCostUsd { get; init; }

    /// <summary>Cost from the final usage in the stream body, if the gateway reported it.</summary>
    public decimal? TerminalCostUsd { get; init; }

    /// <summary>Gateway cost that Ziarno actually used to settle this attempt.</summary>
    public decimal? UsedCostUsd { get; init; }

    internal Audit.AiPublishedKnowledge? PublishedKnowledge { get; init; }

    internal static LiteLlmCall Start(Providers.LiteLlmPinnedRequest.Receipt? receipt) => new()
    {
        ClientAttemptId = Guid.NewGuid().ToString("N"),
        PinnedModelRevision = receipt?.ModelRevision,
        PinnedConfigurationRevision = receipt?.ConfigurationRevision,
        PromptSha256 = receipt?.PromptSha256,
    };

    internal LiteLlmCall Accept(HttpResponseMessage response)
    {
        var headers = response.Headers;
        return this with
        {
            CallId = Read(headers, "x-litellm-call-id"),
            DeploymentId = Read(headers, "x-litellm-model-id"),
            ModelGroup = Read(headers, "x-litellm-model-group"),
            GatewayVersion = Read(headers, "x-litellm-version"),
            StatusCode = (int)response.StatusCode,
            Retries = Number(headers, "x-litellm-attempted-retries"),
            Fallbacks = Number(headers, "x-litellm-attempted-fallbacks"),
            AppliedGuardrails = Read(headers, "x-litellm-applied-guardrails"),
            HeaderCostUsd = Decimal(headers, "x-litellm-response-cost"),

            PublishedKnowledge = Read(headers, "x-litellm-cache-hit")?.ToUpperInvariant() is "TRUE" or "1" or "HIT"
                ? null : PublishedKnowledge,
        };
    }

    private static string? Read(HttpResponseHeaders headers, string name)
    {
        if (!headers.TryGetValues(name, out var values)) return null;
        using var items = values.GetEnumerator();
        return items.MoveNext() && items.Current is { Length: > 0 and <= 512 } value
            && !value.Any(char.IsControl) && !items.MoveNext() ? value : null;
    }

    private static int? Number(HttpResponseHeaders headers, string name) =>
        int.TryParse(Read(headers, name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    internal static decimal? Decimal(HttpResponseHeaders headers, string name) =>
        decimal.TryParse(Read(headers, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : null;
}

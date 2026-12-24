using System.Diagnostics.CodeAnalysis;

namespace Ziarno;

/// <summary>Pins an alias to a revision that the gateway operator verifies before sending to the provider.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class LiteLlmModelPin
{
    /// <summary>Alias visible to an ordinary application key in the LiteLLM catalog.</summary>
    public string Alias { get; set; } = "";

    /// <summary>Identifier of a single deployment in the gateway catalog.</summary>
    public string DeploymentId { get; set; } = "";

    /// <summary>Name of the deployment at the provider, from `litellm_params.model`.</summary>
    public string UpstreamModel { get; set; } = "";

    /// <summary>Explicit immutable revision from the provider or the deployment owner.</summary>
    public string ModelRevision { get; set; } = "";

    /// <summary>LiteLLM version covered by the measurement of this route.</summary>
    public string GatewayVersion { get; set; } = "";

    /// <summary>Gateway configuration revision covered by the measurement, published in the catalog.</summary>
    public string ConfigurationRevision { get; set; } = "";
}

/// <summary>Conditions for approving a prompt and the model capabilities for a pinned chat route.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class LiteLlmTaskApproval
{
    /// <summary>SHA-256 fingerprint of the instructions and system messages sent to LiteLLM.</summary>
    public string PromptSha256 { get; set; } = "";

    public bool RequiresImages { get; set; }
    public bool RequiresTools { get; set; }
    public bool RequiresJsonSchema { get; set; }
    public long? RequiredInputCapacity { get; set; }

    /// <summary>The route may accept a stream only when an explicit filter verdict has been measured for the configuration and key.</summary>
    public bool RequiresExplicitStreamFilterVerdict { get; set; }

    /// <summary>Fingerprint of the version, configuration, deployment and key from the positive filter measurement.</summary>
    public string? StreamFilterEvidenceScope { get; set; }
}

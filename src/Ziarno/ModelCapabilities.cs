using System.Globalization;
using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>
/// Public, AOT-safe capability profile of a chat model (no reflection over the providers' internal types).
/// It reflects the provider's request-building rules for a specific model ID and provider settings.
/// </summary>
public sealed record ModelCapabilityProfile
{
    public required string ProviderType { get; init; }

    public required string ModelId { get; init; }

    /// <summary>Whether the model supports controlling the reasoning effort (<c>Reasoning</c> / <c>thinking</c>).</summary>
    public bool SupportsReasoning { get; init; }

    /// <summary>Whether the model accepts the explicit <c>max</c> effort without lowering it to <c>xhigh</c>/<c>high</c> (e.g. selected Claude models).</summary>
    public bool SupportsMaxEffort { get; init; }

    /// <summary>Whether the model accepts the <c>xhigh</c> level without lowering it to <c>high</c>.</summary>
    public bool SupportsExtraHighEffort { get; init; }

    /// <summary>Whether the model accepts a minimal / zero thinking level (<c>none</c>/<c>minimal</c>).</summary>
    public bool SupportsMinimalThinking { get; init; }

    /// <summary>Lowest reasoning level required by the model's API (e.g. <see cref="ReasoningEffort.Low"/> for <c>gpt-6.1-sol</c>, Gemini 3.7+/4.x); <see langword="null"/> when no minimum is imposed.</summary>
    public ReasoningEffort? MinReasoning { get; init; }

    /// <summary>Whether the model supports a server-side fallback on refusal (<c>fallbacks: "default"</c> in Anthropic).</summary>
    public bool SupportsRefusalFallback { get; init; }

    /// <summary>Whether the model supports fast mode (<c>speed: "fast"</c>) at the time of evaluation (taking into account beta preview expiry dates and <c>Settings:FastModeModels</c>).</summary>
    public bool SupportsFastSpeed { get; init; }

    /// <summary>Whether this model's fast mode requires the provider's beta header.</summary>
    public bool RequiresFastSpeedBeta { get; init; }

    /// <summary>Whether the model verifies that reasoning blocks are bound to the beginning of the conversation ("preserved thinking" in Anthropic).</summary>
    public bool SupportsPreservedThinking { get; init; }

    /// <summary>Whether the model rejects a forced <c>tool_choice</c> (<c>any</c>/<c>tool</c>) with a 400 error.</summary>
    public bool RejectsForcedToolChoice { get; init; }

    /// <summary>Whether the model supports dynamic web search filtering (<c>web_search_20260209</c> in Anthropic).</summary>
    public bool SupportsDynamicWebSearch { get; init; }

    /// <summary>Whether the provider sends tool schemas in <c>strict</c> mode with the current provider settings.</summary>
    public bool SupportsStrictTools { get; init; }

    /// <summary>Whether the provider passes custom sampling parameters (<c>temperature</c>, <c>topP</c>, <c>topK</c>); <see langword="false"/> for the Gemini 4 family, among others.</summary>
    public bool SupportsCustomSampling { get; init; } = true;

    /// <summary>Whether the provider supports prompt prefix caching with the current settings.</summary>
    public bool SupportsPromptCaching { get; init; }

    /// <summary>Whether the provider exposes an exact token counting endpoint (<see cref="IZiarno.Tokens"/>).</summary>
    public bool SupportsTokenCounting { get; init; }

    /// <summary>Whether the provider supports the Batch API (<see cref="IZiarno.Batch"/>).</summary>
    public bool SupportsBatch { get; init; }

    /// <summary>A concise, unambiguous diagnostic description of the profile (without secrets).</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"{ProviderType}/{ModelId}: reasoning={SupportsReasoning} (min={MinReasoning?.ToString() ?? "none"}, xhigh={SupportsExtraHighEffort}, max={SupportsMaxEffort}, minimal={SupportsMinimalThinking}), strictTools={SupportsStrictTools}, refusalFallback={SupportsRefusalFallback}, fastSpeed={SupportsFastSpeed}{(RequiresFastSpeedBeta ? " (beta)" : "")}, preservedThinking={SupportsPreservedThinking}, rejectsForcedToolChoice={RejectsForcedToolChoice}, dynamicWebSearch={SupportsDynamicWebSearch}, customSampling={SupportsCustomSampling}, promptCaching={SupportsPromptCaching}, tokenCount={SupportsTokenCounting}, batch={SupportsBatch}");
}

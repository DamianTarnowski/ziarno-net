namespace Ziarno.OpenAI;

/// <summary>
/// Differences between the GPT-6.x models in the Responses API, probed on OpenAI and Azure in December 2026: reasoning levels and sampling
/// parameters. An Azure deployment name with a suffix (such as <c>gpt-6.1-sol-eu</c>) works like the model name; for other deployment names
/// the request is not changed.
/// </summary>
internal static class OpenAIModels
{
    /// <summary>The GPT-6 family (including 6.1, 6.2 and 6.3).</summary>
    public static bool IsGpt6(string? model) => ShortId(model).StartsWith("gpt-6", StringComparison.OrdinalIgnoreCase);

    /// <summary>Sol and Astra reject <c>none</c>: their lowest level is <c>low</c>. Terra and Luna accept <c>none</c>.</summary>
    public static bool RequiresReasoning(string? model) =>
        IsGpt6(model)
        && (ShortId(model).Contains("-sol", StringComparison.OrdinalIgnoreCase) || ShortId(model).Contains("-astra", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The reasoning level the model accepts. In GPT-6 <c>minimal</c> becomes <c>low</c>, <c>none</c> becomes <c>low</c> in models that do not
    /// have it, and <c>max</c> is sent as is. For all other models <c>max</c> becomes <c>xhigh</c>.
    /// </summary>
    public static string? Effort(string? model, string? effort) => effort switch
    {
        "max" when !IsGpt6(model) => "xhigh",
        "minimal" when IsGpt6(model) => "low",
        "none" when RequiresReasoning(model) => "low",
        _ => effort,
    };

    /// <summary>GPT-6 accepts <c>temperature</c> and <c>top_p</c> only with reasoning <c>none</c>; otherwise it returns 400 "Unsupported parameter".</summary>
    public static bool AcceptsSampling(string? model, string? effort) => !IsGpt6(model) || effort == "none";

    private static ReadOnlySpan<char> ShortId(string? model) => model is null ? default : model.AsSpan(model.LastIndexOf('/') + 1).Trim();
}

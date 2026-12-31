using System.Globalization;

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

    /// <summary>
    /// From GPT-6.2 the API appends the <c>instructions</c> field after <c>input</c>, out of reach of the prompt cache, and always bills it at
    /// the full rate. Fixed instructions should go as the first <c>developer</c> message.
    /// </summary>
    public static bool AppendsInstructions(string? model)
    {
        var id = ShortId(model);
        if (!id.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        id = id[4..];
        var (major, minor) = (Number(ref id), id is ['.', ..] ? Number(ref id) : 0);
        return major is > 6 and < 35 || (major == 6 && minor >= 2);   // "gpt-35-turbo" is GPT-3.5 in Azure

        static int Number(ref ReadOnlySpan<char> text)
        {
            text = text.TrimStart('.');
            var end = text.IndexOfAnyExceptInRange('0', '9');
            var digits = end < 0 ? text : text[..end];
            text = text[digits.Length..];
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
        }
    }

    private static ReadOnlySpan<char> ShortId(string? model) => model is null ? default : model.AsSpan(model.LastIndexOf('/') + 1).Trim();
}

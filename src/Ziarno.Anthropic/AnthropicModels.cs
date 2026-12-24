using System.Globalization;

namespace Ziarno.Anthropic;

/// <summary>
/// Capabilities of Claude models in the Messages API, by exact identifier (Anthropic documentation, as of 2026-12-22).
/// A family prefix is used only where the whole family behaves the same; otherwise a new model of the same family (e.g. the base
/// <c>claude-fable-5</c> next to <c>claude-fable-5-2</c>) would get a parameter that it rejects with a 400. The identifier is
/// reduced to its short form: without the path (<c>models/…</c>, <c>publishers/anthropic/models/…</c>), without the Vertex version
/// (<c>@20261101</c>) and without the snapshot date (<c>-20261110</c>).
/// </summary>
internal static class AnthropicModels
{
    /// <summary>Beta header for fast mode in research preview (Claude Opus 5 and Opus 4.8).</summary>
    public const string FastModeBeta = "fast-mode-2026-02-01";

    /// <summary>
    /// Fast mode without a beta header (<c>speed: "fast"</c>). Opus 5.6 has it only on Google Cloud and the Anthropic API returns an error,
    /// so it is not on the list; where it works, add the model in <c>Settings:FastModeModels</c>.
    /// </summary>
    private static readonly HashSet<string> FastModeNative = new(["claude-opus-5-5", "claude-fable-5-2", "claude-mythos-5-2"], StringComparer.Ordinal);

    /// <summary>
    /// Fast mode with the <see cref="FastModeBeta"/> header and the moment it ends (UTC). Opus 4.8 loses fast mode after
    /// 2026-11-30: from then on <c>speed: "fast"</c> is a 400 error, as on Opus 4.7, so Ziarno stops sending it on 2026-12-01.
    /// </summary>
    private static readonly Dictionary<string, DateTimeOffset?> FastModeWithBeta = new(StringComparer.Ordinal)
    {
        ["claude-opus-5"] = null,
        ["claude-opus-4-8"] = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
    };

    /// <summary>Full effort ladder: <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>.</summary>
    private static readonly HashSet<string> FullEffortLadder = new(
    [
        "claude-fable-5", "claude-fable-5-1", "claude-fable-5-2", "claude-mythos-5", "claude-mythos-5-1", "claude-mythos-5-2",
        "claude-opus-5-6", "claude-opus-5-5", "claude-opus-5", "claude-opus-4-8", "claude-opus-4-7",
        "claude-sonnet-5-6", "claude-sonnet-5-5", "claude-sonnet-5", "claude-haiku-5-5",
    ], StringComparer.Ordinal);

    /// <summary>Effort without <c>xhigh</c>: <c>low</c>, <c>medium</c>, <c>high</c>, <c>max</c>.</summary>
    private static readonly HashSet<string> EffortWithoutXHigh = new(["claude-opus-4-6", "claude-sonnet-4-6"], StringComparer.Ordinal);

    /// <summary>Only <c>low</c>, <c>medium</c>, <c>high</c>.</summary>
    private static readonly HashSet<string> EffortUpToHigh = new(["claude-opus-4-5"], StringComparer.Ordinal);

    /// <summary>Models on which <c>output_config.effort</c> is an error.</summary>
    private static readonly HashSet<string> NoEffort = new(["claude-sonnet-4-5", "claude-haiku-4-5"], StringComparer.Ordinal);

    /// <summary>Models that reject a forced <c>tool_choice</c> (<c>any</c>/<c>tool</c>) with a 400; the base Fable 5 and Mythos 5 accept it.</summary>
    private static readonly HashSet<string> NoForcedToolChoice = new(
        ["claude-fable-5-2", "claude-fable-5-1", "claude-mythos-5-2", "claude-mythos-5-1", "claude-opus-5-6", "claude-opus-5-5", "claude-sonnet-5-6", "claude-sonnet-5-5"],
        StringComparer.Ordinal);

    /// <summary>
    /// Models with preserved thinking: a thinking block is bound to the conversation that produced it (system prompt, tools, earlier
    /// messages), and the API checks this on replay. Only these models get <c>thinking.block_binding</c> and the beta header
    /// <c>thinking-binding-controls-2026-08-01</c> (Anthropic documentation, "Preserved thinking", as of 2026-11-14).
    /// </summary>
    private static readonly HashSet<string> PreservedThinking = new(
        ["claude-fable-5-2", "claude-mythos-5-2", "claude-fable-5-1", "claude-mythos-5-1", "claude-opus-5-6", "claude-opus-5-5", "claude-sonnet-5-6", "claude-sonnet-5-5", "claude-haiku-5-5"],
        StringComparer.Ordinal);

    /// <summary>Models with a server-side fallback on refusal (<c>fallbacks: "default"</c>, beta <c>server-side-fallback-2026-07-01</c>).</summary>
    private static readonly HashSet<string> ServerFallback = new(
        ["claude-fable-5-2", "claude-fable-5-1", "claude-opus-5-6", "claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-6", "claude-sonnet-5-5"], StringComparer.Ordinal);

    /// <summary>
    /// Web search with dynamic filtering (<c>web_search_20260209</c>): the whole Fable and Mythos families and the listed models
    /// (matched by prefix, because these families are uniform here); other models get <c>web_search_20250305</c>.
    /// </summary>
    private static readonly string[] DynamicWebSearchPrefixes =
    [
        "claude-fable-5", "claude-mythos-5", "claude-opus-5", "claude-opus-4-8", "claude-opus-4-7", "claude-opus-4-6",
        "claude-sonnet-5", "claude-sonnet-4-6",
    ];

    /// <summary>Kind of fast mode a model has.</summary>
    public enum FastMode
    {
        /// <summary>The model has no fast mode; <c>speed</c> is not sent.</summary>
        None,

        /// <summary><c>speed: "fast"</c> without a beta header.</summary>
        Native,

        /// <summary><c>speed: "fast"</c> with the <see cref="FastModeBeta"/> header.</summary>
        Beta,
    }

    /// <summary>Short identifier: without the path, the Vertex version (<c>@…</c>) and the snapshot date (<c>-YYYYMMDD</c>), in lower case.</summary>
    public static string Normalize(string model)
    {
        var trimmed = model.AsSpan().Trim();
        var id = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        if (id.IndexOf('@') is var at and >= 0)
        {
            id = id[..at].TrimEnd();
        }

        if (id.Length > 9 && id[^9] == '-' && IsDigits(id[^8..]))
        {
            id = id[..^9];
        }

        return id.ToString().ToLowerInvariant();

        static bool IsDigits(ReadOnlySpan<char> text)
        {
            foreach (var c in text)
            {
                if (c is < '0' or > '9')
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Fast mode of a model at <paramref name="now"/>. <paramref name="extraNative"/> lists models added in the provider configuration
    /// (<c>Providers:x:Settings:FastModeModels</c>), e.g. a new model with fast mode before a Ziarno release knows about it.
    /// </summary>
    public static FastMode FastModeFor(string model, DateTimeOffset now, IReadOnlySet<string>? extraNative = null)
    {
        var id = Normalize(model);
        if (FastModeNative.Contains(id) || extraNative?.Contains(id) == true)
        {
            return FastMode.Native;
        }

        return FastModeWithBeta.TryGetValue(id, out var until) && (until is null || now < until) ? FastMode.Beta : FastMode.None;
    }

    /// <summary>
    /// The <c>output_config.effort</c> level for a model, or <c>null</c> when the model does not accept the field. <paramref name="requested"/> is
    /// <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c> or <c>max</c>. A level the model does not know is lowered to the nearest lower one
    /// (cost is never raised silently); for an unknown model <c>max</c> is lowered to <c>xhigh</c>.
    /// </summary>
    public static string? Effort(string model, string requested)
    {
        var id = Normalize(model);
        if (FullEffortLadder.Contains(id))
        {
            return requested;
        }

        if (NoEffort.Contains(id))
        {
            return null;
        }

        if (EffortWithoutXHigh.Contains(id))
        {
            return requested == "xhigh" ? "high" : requested;
        }

        if (EffortUpToHigh.Contains(id))
        {
            return requested is "xhigh" or "max" ? "high" : requested;
        }

        return requested == "max" ? "xhigh" : requested;
    }

    /// <summary>
    /// Models that accept a change of tools during a conversation (<c>tool_addition</c>): Opus from 4.8, Sonnet from 5.5, Haiku from 5.5,
    /// and Fable and Mythos from 5.
    /// </summary>
    public static bool SupportsToolChanges(string model) => IsLaterThan55(model)
        || Normalize(model) is "claude-fable-5-2" or "claude-mythos-5-2" or "claude-fable-5-1" or "claude-mythos-5-1" or "claude-fable-5" or "claude-mythos-5"
            or "claude-opus-5-5" or "claude-opus-5" or "claude-opus-4-8" or "claude-sonnet-5-5" or "claude-haiku-5-5";

    public static bool RejectsForcedToolChoice(string model) => NoForcedToolChoice.Contains(Normalize(model));

    public static bool SupportsFallback(string model) => ServerFallback.Contains(Normalize(model));

    /// <summary>
    /// Whether the model has preserved thinking (it checks that thinking blocks match the beginning of the conversation).
    /// <paramref name="extra"/> lists models added in the provider configuration (<c>Settings:PreservedThinkingModels</c>) before Ziarno's table
    /// knows them.
    /// </summary>
    public static bool HasPreservedThinking(string model, IReadOnlySet<string>? extra = null)
    {
        var id = Normalize(model);
        return PreservedThinking.Contains(id) || extra?.Contains(id) == true;
    }

    /// <summary>
    /// Whether the model keeps the thinking of all earlier turns in the context (Anthropic documentation, "Thinking context and caching"):
    /// all models from Opus 4.5 and Sonnet 4.6; Haiku 4.5, Sonnet 4.5 and older ones keep only the current turn.
    /// </summary>
    public static bool KeepsEarlierThinking(string model)
    {
        var id = Normalize(model);
        return !(id.StartsWith("claude-3", StringComparison.Ordinal)
            || id is "claude-haiku-4-5" or "claude-sonnet-4-5" or "claude-opus-4-1" or "claude-opus-4" or "claude-sonnet-4" or "claude-opus-4-0" or "claude-sonnet-4-0");
    }

    /// <summary>
    /// Whether the model is later than Claude 5.5 (version number above 5.5). In strict mode these models reject keywords outside JSON Schema,
    /// and they can end a response with <c>schema_enforcement_failed</c>. According to the documentation Fable 5.2 and Mythos 5.2 are earlier.
    /// </summary>
    public static bool IsLaterThan55(string model)
    {
        var parts = Normalize(model).Split('-');
        return parts.Length >= 3 && parts[0] == "claude"
            && !char.IsAsciiDigit(parts[1].FirstOrDefault())   // old naming: claude-3-7-sonnet
            && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            && (major > 5 || (major == 5 && parts.Length >= 4
                && int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) && minor > 5));
    }

    public static bool SupportsDynamicWebSearch(string model)
    {
        var id = Normalize(model);
        foreach (var prefix in DynamicWebSearchPrefixes)
        {
            if (id.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Model list from a setting (separated by commas or semicolons), with normalized identifiers.</summary>
    public static IReadOnlySet<string> ParseList(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(
                value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Normalize),
                StringComparer.Ordinal);
}

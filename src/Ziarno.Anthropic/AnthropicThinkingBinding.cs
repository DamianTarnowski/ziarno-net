using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Anthropic;

/// <summary>Behavior when a thinking block does not match the beginning of the conversation (<c>Settings:ThinkingPrefixMismatch</c>).</summary>
internal enum ThinkingBindingMode
{
    /// <summary>No beta header and no field: the outcome depends on the model and the account (a 400, or the block is let through without a trace).</summary>
    Default,

    /// <summary>Beta header without the field: behaves like <see cref="Default"/>, but the response carries <c>input_transformations</c>.</summary>
    Observe,

    /// <summary><c>prefix_mismatch_behavior: "error"</c>: a mismatched block is always a 400.</summary>
    Error,

    /// <summary><c>prefix_mismatch_behavior: "drop_block"</c>: the API drops mismatched blocks and the turn succeeds.</summary>
    DropBlock,

    /// <summary><c>"error"</c>, and after a 400 one retry with <c>"drop_block"</c>; a conversation with dropped blocks keeps that behavior (marker in the thread).</summary>
    Recover,
}

/// <summary>
/// Check that binds Claude thinking blocks to a conversation: the beta header <c>thinking-binding-controls-2026-08-01</c>, the field
/// <c>thinking.block_binding.prefix_mismatch_behavior</c>, the <c>input_transformations</c> trace from the response, and a fingerprint of
/// the system prompt and tools stored on the assistant message with a thinking block. The fingerprint lets Ziarno see cheaply that the
/// beginning of the request changed between turns (log warning and a hint in the 400 error).
/// </summary>
internal static class AnthropicThinkingBinding
{
    public const string Beta = "thinking-binding-controls-2026-08-01";

    /// <summary>Diagnosis header in the response (not documented by Anthropic; used only in the log and the message when present).</summary>
    public const string DiagnosisHeader = "anthropic-thinking-prefix-mismatch";

    /// <summary>Fingerprint of the system prompt and tools at the time a thinking block was created (<c>s=…;t=…</c>), on the assistant message.</summary>
    public const string PrefixKey = "ziarno.anthropic.prefix";

    /// <summary>Marker of a conversation that <see cref="ThinkingBindingMode.Recover"/> switched to dropping (value <c>drop_block</c>).</summary>
    public const string RecoveredKey = "ziarno.anthropic.thinking_binding";

    public const string DropBlock = "drop_block";

    public const string Error = "error";

    /// <summary>Reads the setting: empty means <see cref="ThinkingBindingMode.Default"/>; case-insensitive, and both <c>drop_block</c> and <c>DropBlock</c> are accepted.</summary>
    public static bool TryParse(string? value, out ThinkingBindingMode mode)
    {
        mode = ThinkingBindingMode.Default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        switch (value.Trim().Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant())
        {
            case "default":
                return true;
            case "observe":
                mode = ThinkingBindingMode.Observe;
                return true;
            case "error":
                mode = ThinkingBindingMode.Error;
                return true;
            case "dropblock":
                mode = ThinkingBindingMode.DropBlock;
                return true;
            case "recover":
                mode = ThinkingBindingMode.Recover;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Provider setting; an unreadable value stops startup in <c>AnthropicProvider.Validate</c>, so this is only a fallback.</summary>
    public static ThinkingBindingMode ParseOrDefault(string? value) => TryParse(value, out var mode) ? mode : ThinkingBindingMode.Default;

    /// <summary>Mode of a call: <see cref="ZiarnoKeys.ThinkingPrefixMismatch"/> from the options, or the provider's mode when it is missing or unreadable.</summary>
    public static ThinkingBindingMode Resolve(ChatOptions? options, ThinkingBindingMode configured) =>
        options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.ThinkingPrefixMismatch, out var raw) == true
        && AnthropicRequest.AsString(raw) is { } text && !string.IsNullOrWhiteSpace(text) && TryParse(text, out var mode)
            ? mode
            : configured;

    /// <summary>Value of the <c>prefix_mismatch_behavior</c> field for a mode; null means the field is not sent.</summary>
    public static string? Behavior(ThinkingBindingMode mode, bool recovered) => mode switch
    {
        ThinkingBindingMode.Error => Error,
        ThinkingBindingMode.DropBlock => DropBlock,
        ThinkingBindingMode.Recover => recovered ? DropBlock : Error,
        _ => null,
    };

    /// <summary>Sets <c>prefix_mismatch_behavior</c> in a finished request (Recover mode retry); false when the request has no such field.</summary>
    public static bool SetBehavior(JsonObject body, string behavior)
    {
        if (body["thinking"]?["block_binding"] is not JsonObject binding)
        {
            return false;
        }

        binding["prefix_mismatch_behavior"] = behavior;
        return true;
    }

    /// <summary>Value of the field in a finished request (null means the field is not sent).</summary>
    public static string? BehaviorOf(JsonObject body) => AnthropicParser.Str(body["thinking"]?["block_binding"]?["prefix_mismatch_behavior"]);

    /// <summary>Whether the request contains a summary that Ziarno put in place of older turns (conversation compaction).</summary>
    public static bool IsCompacted(IEnumerable<ChatMessage> messages) =>
        messages.Any(static m => m.Role == ChatRole.User && m.AdditionalProperties?.ContainsKey(ZiarnoKeys.CompactionSummary) == true);

    /// <summary>Whether the history (same provider) contains the marker of a conversation switched to dropping.</summary>
    public static bool HasRecoveredMarker(IEnumerable<ChatMessage> messages, string provider)
    {
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.Assistant && SameProvider(message, provider)
                && message.AdditionalProperties?.TryGetValue(RecoveredKey, out var value) == true
                && string.Equals(AnthropicRequest.AsString(value), DropBlock, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Fingerprint of the system prompt and tools of a finished request: <c>s=…;t=…</c> (12 characters of SHA-256 each). Excludes
    /// <c>cache_control</c> markers, because Ziarno moves them and the API does not compare them.
    /// </summary>
    public static string Fingerprint(JsonObject body) => $"s={Hash(body["system"])};t={Hash(body["tools"])}";

    /// <summary>
    /// What changed at the beginning of the request since the turn with a thinking block (fingerprint stored on the assistant message of the
    /// same provider): "the system prompt", "the tool set" or both; null means nothing, or a history without fingerprints. Compares with the
    /// latest message that has a fingerprint (the most recent change), and when that one matches, with the first mismatched one (an older
    /// change whose blocks are still in the history). <paramref name="stored"/> is the fingerprint compared against (for one warning per change).
    /// </summary>
    public static string? DescribeChange(IEnumerable<ChatMessage> messages, string provider, string current, out string? stored)
    {
        stored = null;
        string? latest = null;
        string? firstMismatch = null;
        foreach (var message in messages)
        {
            if (message.Role != ChatRole.Assistant || !SameProvider(message, provider)
                || message.AdditionalProperties?.TryGetValue(PrefixKey, out var value) != true
                || AnthropicRequest.AsString(value) is not { } recorded)
            {
                continue;
            }

            latest = recorded;
            if (firstMismatch is null && !string.Equals(recorded, current, StringComparison.Ordinal))
            {
                firstMismatch = recorded;
            }
        }

        var compared = latest is not null && !string.Equals(latest, current, StringComparison.Ordinal) ? latest : firstMismatch;
        if (compared is null)
        {
            return null;
        }

        stored = compared;
        var (oldSystem, oldTools) = Split(compared);
        var (newSystem, newTools) = Split(current);
        var system = !string.Equals(oldSystem, newSystem, StringComparison.Ordinal);
        var tools = !string.Equals(oldTools, newTools, StringComparison.Ordinal);
        return (system, tools) switch
        {
            (true, true) => "the system prompt and the tool set",
            (true, false) => "the system prompt",
            (false, true) => "the tool set",
            _ => null,
        };
    }

    /// <summary>Number of <c>thinking_dropped</c> entries with the reason <c>prefix_binding_mismatch</c> (changed beginning of the conversation).</summary>
    public static int PrefixDrops(JsonArray? transformations) =>
        transformations?.OfType<JsonObject>().Count(static t =>
            AnthropicParser.Str(t["type"]) == "thinking_dropped" && AnthropicParser.Str(t["reason"]) == "prefix_binding_mismatch") ?? 0;

    /// <summary>Number of <c>thinking_mismatch_allowed</c> entries (a mismatched block still passed to the model; an account without enforcement).</summary>
    public static int Allowed(JsonArray? transformations) =>
        transformations?.OfType<JsonObject>().Count(static t => AnthropicParser.Str(t["type"]) == "thinking_mismatch_allowed") ?? 0;

    /// <summary>Paths of the entries (<c>messages.N.content.M</c>) for the log, without content.</summary>
    public static string Paths(JsonArray? transformations) =>
        string.Join(", ", transformations?.OfType<JsonObject>().Select(static t => $"{AnthropicParser.Str(t["path"])} ({AnthropicParser.Str(t["reason"])})") ?? []);

    /// <summary>
    /// Key of the first block with an entry about a changed beginning: a hash of the signature of the block at that path in the sent request
    /// (paths shift with the history, the signature does not), so the warning is given once per conversation and place of change.
    /// </summary>
    public static string? FirstBlockKey(JsonObject body, JsonArray? transformations)
    {
        foreach (var entry in transformations?.OfType<JsonObject>() ?? [])
        {
            if (AnthropicParser.Str(entry["reason"]) == "prefix_binding_mismatch" && AnthropicParser.Str(entry["path"]) is not null)
            {
                return BlockKey(body, entry);
            }
        }

        return null;
    }

    /// <summary>
    /// Fingerprints of the blocks dropped because the beginning of the conversation changed (<c>thinking_dropped</c> /
    /// <c>prefix_binding_mismatch</c> entries), without duplicates. The same block in the next tool round or turn has the same fingerprint
    /// (a hash of the signature), so the usage record layer counts it once per turn.
    /// </summary>
    public static IReadOnlyList<string> DroppedBlockKeys(JsonObject body, JsonArray? transformations)
    {
        var keys = new List<string>();
        foreach (var entry in transformations?.OfType<JsonObject>() ?? [])
        {
            if (AnthropicParser.Str(entry["type"]) == "thinking_dropped" && AnthropicParser.Str(entry["reason"]) == "prefix_binding_mismatch"
                && BlockKey(body, entry) is { } key && !keys.Contains(key, StringComparer.Ordinal))
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    /// <summary>Hash of the signature of the block at the entry's path (<c>messages.N.content.M</c>) in the sent request; without a signature, the path itself.</summary>
    private static string? BlockKey(JsonObject body, JsonObject entry)
    {
        if (AnthropicParser.Str(entry["path"]) is not { } path)
        {
            return null;
        }

        var parts = path.Split('.');
        if (parts.Length == 4 && parts[0] == "messages" && parts[2] == "content"
            && int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var m)
            && int.TryParse(parts[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var c)
            && body["messages"] is JsonArray messages && m >= 0 && m < messages.Count
            && messages[m]?["content"] is JsonArray content && c >= 0 && c < content.Count
            && (AnthropicParser.Str(content[c]?["signature"]) ?? AnthropicParser.Str(content[c]?["data"])) is { Length: > 0 } signature)
        {
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(signature)))[..16];
        }

        return path;
    }

    /// <summary>Whether the assistant content (Anthropic blocks) has a thinking block; only then does a prefix fingerprint make sense.</summary>
    public static bool HasThinking(IEnumerable<JsonObject> blocks) =>
        blocks.Any(static b => AnthropicParser.Str(b["type"]) is "thinking" or "redacted_thinking");

    /// <summary>Value of the diagnosis header (the first one), shortened; it may quote paths, not content.</summary>
    public static string? Diagnosis(System.Net.Http.Headers.HttpResponseHeaders headers) =>
        headers.TryGetValues(DiagnosisHeader, out var values) && values.FirstOrDefault() is { Length: > 0 } value
            ? ProviderHttp.Shorten(value)
            : null;

    private static bool SameProvider(ChatMessage message, string provider) =>
        message.AdditionalProperties?.TryGetValue(AnthropicRequest.ContentProviderKey, out var recorded) == true
        && string.Equals(AnthropicRequest.AsString(recorded), provider, StringComparison.OrdinalIgnoreCase);

    private static (string System, string Tools) Split(string fingerprint)
    {
        var separator = fingerprint.IndexOf(';', StringComparison.Ordinal);
        return separator < 0 ? (fingerprint, "") : (fingerprint[..separator], fingerprint[(separator + 1)..]);
    }

    private static string Hash(JsonNode? node)
    {
        if (node is null)
        {
            return "-";
        }

        var copy = node.DeepClone();
        // Tools added during the conversation stand at the end of the list and do not change its beginning.
        if (copy is JsonArray tools)
        {
            foreach (var deferred in tools.Where(ToolChanges.IsDeferred).ToList())
            {
                tools.Remove(deferred);
            }
        }

        // Cache markers only on system blocks and tool definitions, not in schemas (a tool parameter may have the same name).
        foreach (var item in copy as JsonArray ?? [])
        {
            (item as JsonObject)?.Remove("cache_control");
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(copy.ToJsonString())))[..12];
    }
}

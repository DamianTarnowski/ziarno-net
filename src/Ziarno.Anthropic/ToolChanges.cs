using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Anthropic;

/// <summary>
/// Tools added during a conversation (<see cref="ZiarnoKeys.ToolSet"/>). The first non-empty record is the initial set; later tools stand
/// at the end of <c>tools</c> with <c>defer_loading</c> and become available through a <c>tool_addition</c> system message after the
/// question of their turn. The beginning of the request then does not change, so the prompt cache and the thinking of earlier turns stay valid.
/// </summary>
internal sealed class ToolChanges
{
    /// <summary>A header that also works on Bedrock and Vertex (the newer <c>inline-tools-2026-09-15</c> does not).</summary>
    public const string Beta = "mid-conversation-tool-changes-2026-07-01";

    private readonly HashSet<string> _available;
    private readonly Dictionary<string, int> _groups = new(StringComparer.Ordinal);
    private readonly JsonArray _pending = [];
    private int _group = -1;

    private ToolChanges(HashSet<string> available) => _available = available;

    public static ToolChanges? For(ChatOptions? options, string model) =>
        options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.ToolSet, out var flag) == true && flag is true
        && options.Tools is { Count: > 0 } tools && AnthropicModels.SupportsToolChanges(model)
            ? new ToolChanges(new HashSet<string>(tools.OfType<AIFunctionDeclaration>().Select(t => t.Name), StringComparer.Ordinal))
            : null;

    /// <summary>The turn in which a tool was added: 0 means the initial set or a tool without a record.</summary>
    public int Group(string name) => _groups.GetValueOrDefault(name);

    public void Read(ChatMessage message)
    {
        if (message.AdditionalProperties?.TryGetValue(ZiarnoKeys.ToolSet, out var value) != true || Names(AnthropicRequest.AsString(value)) is not { } names)
        {
            return;
        }

        // Names outside the catalog (a tool withdrawn from the application) are skipped: a reference to an unknown tool ends with a 400.
        List<string> added = [.. names.Where(n => _available.Contains(n) && !_groups.ContainsKey(n)).Distinct(StringComparer.Ordinal)];
        if (added.Count == 0)
        {
            return;
        }

        _group++;
        foreach (var name in added)
        {
            _groups[name] = _group;
            if (_group > 0)
            {
                _pending.AddNode(new JsonObject
                {
                    ["type"] = "tool_addition",
                    ["tool"] = new JsonObject { ["type"] = "tool_reference", ["name"] = name },
                });
            }
        }
    }

    /// <summary>Appends the collected tools after the user turn, the only place where the API accepts such a message.</summary>
    public void Flush(JsonArray turns)
    {
        if (_pending.Count == 0 || turns.Count == 0 || AnthropicParser.Str(turns[^1]?["role"]) != "user")
        {
            return;
        }

        turns.AddNode(new JsonObject { ["role"] = "system", ["content"] = _pending.DeepClone() });
        _pending.Clear();
    }

    /// <summary>Whether a tool definition is deferred (a request with such a tool needs the <see cref="Beta"/> header).</summary>
    public static bool IsDeferred(JsonNode? tool) => tool?["defer_loading"] is JsonValue value && value.TryGetValue<bool>(out var deferred) && deferred;

    private static List<string>? Names(string? json)
    {
        try
        {
            return json is null || JsonNode.Parse(json) is not JsonArray array ? null
                : [.. array.Select(n => AnthropicParser.Str(n)).OfType<string>()];
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

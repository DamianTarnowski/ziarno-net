using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno.Tools;

/// <summary>
/// Tool set of a conversation that only grows (<see cref="ToolOptions.StablePreselection"/>): the tools added in a turn are stored with
/// its question (<see cref="ZiarnoKeys.ToolSet"/>), so the next turn restores the same list in the same order.
/// </summary>
internal static class StableToolSet
{
    private static readonly Lock Gate = new();

    /// <summary>Names stored with the question; null means no record or an unreadable one.</summary>
    public static IReadOnlyList<string>? Read(ChatMessage message)
    {
        if (message.Role != ChatRole.User || message.AdditionalProperties?.TryGetValue(ZiarnoKeys.ToolSet, out var value) != true
            || (value as string ?? (value is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : null)) is not { } json)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) is JsonArray array
                ? [.. array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var name) ? name : null).OfType<string>()]
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Options with the list: non-function tools, then functions in the order in which they joined the conversation. New ones (selected,
    /// already called and required by the tool mode) are stored with the question of the turn. A forced call without any function gets
    /// the full catalog.
    /// </summary>
    public static ChatOptions Apply(IReadOnlyList<ChatMessage> messages, int turn, ChatOptions options, IReadOnlyCollection<string> selected)
    {
        var order = new List<string>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in messages.SelectMany(m => Read(m) ?? []))
        {
            if (known.Add(name))
            {
                order.Add(name);
            }
        }

        var wanted = new HashSet<string>(selected, StringComparer.Ordinal);
        wanted.UnionWith(messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.Name));
        if (options.ToolMode is RequiredChatToolMode { RequiredFunctionName: { } required })
        {
            wanted.Add(required);
        }

        var catalog = new Dictionary<string, AITool>(StringComparer.Ordinal);
        foreach (var function in options.Tools!.OfType<AIFunctionDeclaration>())
        {
            catalog.TryAdd(function.Name, function);
        }

        List<string> added = [.. catalog.Keys.Where(n => wanted.Contains(n) && !known.Contains(n))];
        order.AddRange(added);
        List<AITool> tools = [.. options.Tools!.Where(t => t is not AIFunctionDeclaration), .. order.Where(catalog.ContainsKey).Select(n => catalog[n])];
        if (options.ToolMode is RequiredChatToolMode && !tools.Any(t => t is AIFunctionDeclaration))
        {
            // An empty list is an error at the provider. The full catalog is stored with the question, otherwise the next turn would change the beginning of the request.
            return Apply(messages, turn, options, catalog.Keys);
        }

        var question = messages[turn];
        if (added.Count > 0 || Read(question) is null)
        {
            // A new dictionary: another call may be reading or changing the one of the same question at this moment.
            lock (Gate)
            {
                var properties = question.AdditionalProperties?.Clone() ?? [];
                // Text, not an object: it survives every way of storing the conversation.
                properties[ZiarnoKeys.ToolSet] = new JsonArray(
                    [.. (Read(question) ?? []).Union(added, StringComparer.Ordinal).Select(n => (JsonNode?)JsonValue.Create(n))]).ToJsonString();
                question.AdditionalProperties = properties;
            }
        }

        var clone = options.Clone();
        clone.Tools = tools;
        (clone.AdditionalProperties ??= [])[ZiarnoKeys.ToolSet] = true;
        return clone;
    }
}

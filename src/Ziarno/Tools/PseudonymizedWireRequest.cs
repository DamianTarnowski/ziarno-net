using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Ziarno.Tools;

internal sealed class PseudonymizedWireRequest(AiPseudonymizationSession session, AIFunctionDeclaration? declaration)
{
    private readonly string? _tool = declaration?.Name;
    private readonly string? _description = declaration?.Description;
    private readonly JsonElement? _schema = declaration?.JsonSchema.Clone();

    internal bool BelongsTo(AiPseudonymizationSession candidate) => ReferenceEquals(session, candidate);

    internal void Check(JsonElement body) => session.CheckWire(body);
    internal int CountReplacements(JsonElement body) => AiPseudonymizationSession.CountReplacements(body);
    internal void CheckMetadata(HttpRequestMessage request) => session.CheckMetadata(request.Headers
        .Where(header => !header.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase)
            && !header.Key.Equals("x-api-key", StringComparison.OrdinalIgnoreCase))
        .SelectMany(header => header.Value));

    internal bool Accepts(string endpoint, JsonProperty field)
    {
        var value = field.Value;
        if (field.NameEquals("tools"))
            return _tool is not null && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1
                && ToolMatches(endpoint, value[0]);
        if (field.NameEquals("tool_choice"))
        {
            if (_tool is null) return false;
            if (value.ValueKind == JsonValueKind.String) return value.GetString() is "auto" or "required" or "none";
            if (value.ValueKind != JsonValueKind.Object || !String(value, "type", out var type)) return false;
            if (endpoint == "v1/messages")
                return type == "tool" && value.EnumerateObject().All(entry => entry.Name is "type" or "name" or "disable_parallel_tool_use")
                    && String(value, "name", out var name) && name == _tool
                    && (!value.TryGetProperty("disable_parallel_tool_use", out var disabled) || disabled.ValueKind == JsonValueKind.True);
            if (type != "function") return false;
            return endpoint == "v1/responses"
                ? value.EnumerateObject().Count() == 2 && String(value, "name", out var direct) && direct == _tool
                : value.EnumerateObject().Count() == 2 && value.TryGetProperty("function", out var function)
                    && function.ValueKind == JsonValueKind.Object && function.EnumerateObject().Count() == 1
                    && String(function, "name", out var selected) && selected == _tool;
        }
        return field.NameEquals("parallel_tool_calls") && _tool is not null && value.ValueKind == JsonValueKind.False;
    }

    private bool ToolMatches(string endpoint, JsonElement tool)
    {
        if (tool.ValueKind != JsonValueKind.Object || _schema is not { ValueKind: JsonValueKind.Object } schema) return false;
        if (endpoint != "v1/messages")
        {
            if (!String(tool, "type", out var kind) || kind != "function") return false;
            if (endpoint == "v1/chat/completions")
            {
                if (tool.EnumerateObject().Count() != 2 || !tool.TryGetProperty("function", out tool)
                    || tool.ValueKind != JsonValueKind.Object)
                    return false;
            }
        }
        var schemaKey = endpoint == "v1/messages" ? "input_schema" : "parameters";
        return tool.EnumerateObject().All(field => field.Name == schemaKey || field.Name is "name" or "description"
                || field.NameEquals("type") && endpoint == "v1/responses"
                || field.NameEquals("strict") && field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            && String(tool, "name", out var name) && name == _tool
            && (tool.TryGetProperty("description", out _) ? String(tool, "description", out var description) && description == _description
                : string.IsNullOrEmpty(_description))
            && tool.TryGetProperty(schemaKey, out var actual) && JsonElement.DeepEquals(schema, actual);
    }

    private static bool String(JsonElement value, string key, out string? text)
    {
        text = value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return text is not null;
    }
}

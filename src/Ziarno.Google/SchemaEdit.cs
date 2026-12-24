using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ziarno.Providers;

/// <summary>Changes of the form of a JSON schema that keep its meaning, for providers that read only a part of the standard. Linked by other provider packages.</summary>
internal static class SchemaEdit
{
    /// <summary>Calls the action for the schema and every schema inside it; names of fields and definitions, <c>enum</c> and <c>default</c> are not schemas.</summary>
    public static void ForEach(JsonNode? node, Action<JsonObject> action)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                ForEach(item, action);
            }
        }
        else if (node is JsonObject schema)
        {
            action(schema);
            foreach (var (key, value) in schema.ToList())
            {
                if (key is "properties" or "$defs" or "definitions" or "patternProperties" or "dependentSchemas")
                {
                    foreach (var (_, named) in value as JsonObject ?? [])
                    {
                        ForEach(named, action);
                    }
                }
                else if (key is not ("enum" or "const" or "default" or "example" or "examples" or "required"))
                {
                    ForEach(value, action);
                }
            }
        }
    }

    /// <summary>
    /// Moves a required field into the alternatives when only they declare it. System.Text.Json writes the schema of a type with
    /// <c>[JsonDerivedType]</c> with <c>"required":["$type"]</c> next to <c>anyOf</c>; Gemini refuses it and a grammar of Ollama skips it.
    /// </summary>
    public static void RequireInAlternatives(JsonObject schema)
    {
        if (schema["required"] is not JsonArray required || (schema["anyOf"] ?? schema["oneOf"]) is not JsonArray { Count: > 0 } alternatives)
        {
            return;
        }

        foreach (var item in required.ToList())
        {
            if (Name(item) is not { } name || schema["properties"] is JsonObject own && own.ContainsKey(name)
                || !alternatives.All(a => a is JsonObject alternative && alternative["properties"] is JsonObject fields && fields.ContainsKey(name)
                    && alternative["required"] is null or JsonArray))
            {
                continue;
            }

            required.Remove(item);
            foreach (var alternative in alternatives.OfType<JsonObject>())
            {
                var names = alternative["required"] as JsonArray;
                if (names is null)
                {
                    alternative["required"] = names = [];
                }

                if (!names.Any(n => Name(n) == name))
                {
                    names.Insert(0, JsonValue.Create(name));
                }
            }
        }

        if (required.Count == 0)
        {
            schema.Remove("required");
        }

        static string? Name(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var name) ? name : null;
    }

    /// <summary>
    /// <c>const</c> as an <c>enum</c> with one value. Gemini ignores <c>const</c> (measured on 24 December 2026: 0 of 24 answers kept the value, with
    /// <c>enum</c> 24 of 24). An <c>enum</c> next to it that does not contain the value stays: replacing it would allow what the schema forbids.
    /// </summary>
    public static void ConstToEnum(JsonObject schema)
    {
        var type = schema["const"]?.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => schema["const"]!.ToJsonString().AsSpan().ContainsAny('.', 'e', 'E') ? "number" : "integer",
            _ => null,
        };
        if (type is null || (schema["enum"] is JsonArray values && !values.Any(v => JsonNode.DeepEquals(v, schema["const"]))))
        {
            return;
        }

        var value = schema["const"]!.DeepClone();
        schema.Remove("const");
        schema["type"] = type;
        schema["enum"] = new JsonArray(value);
    }
}

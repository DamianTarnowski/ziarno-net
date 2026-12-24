using System.Text.Json;

namespace Ziarno.Extraction;

// A limited, closed subset of JSON Schema. Validation also works with a provider that does not enforce schemas.
internal sealed class UntrustedResultSchema
{
    private readonly string _type;
    private readonly bool _nullable;
    private readonly Dictionary<string, UntrustedResultSchema>? _properties;
    private readonly HashSet<string>? _required;
    private readonly UntrustedResultSchema? _items;

    private UntrustedResultSchema(string type, bool nullable, Dictionary<string, UntrustedResultSchema>? properties = null,
        HashSet<string>? required = null, UntrustedResultSchema? items = null)
    {
        _type = type;
        _nullable = nullable;
        _properties = properties;
        _required = required;
        _items = items;
    }

    internal static UntrustedResultSchema Read(JsonElement schema)
    {
        var result = Read(schema, 0);
        if (result._type != "object" || result._nullable)
            throw InvalidSchema();
        return result;
    }

    private static UntrustedResultSchema Read(JsonElement schema, int depth)
    {
        if (depth > 20 || schema.ValueKind != JsonValueKind.Object)
            throw InvalidSchema();

        var schemaKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in schema.EnumerateObject())
        {
            if (!schemaKeys.Add(key.Name) || key.Name is not ("type" or "properties" or "required" or "additionalProperties"
                or "items" or "description" or "title")
                || key.Name is ("description" or "title") && key.Value.ValueKind != JsonValueKind.String)
                throw InvalidSchema();
        }

        if (!schema.TryGetProperty("type", out var rawType))
            throw InvalidSchema();

        var (type, nullable) = ReadType(rawType);
        if (type == "object")
        {
            if (schemaKeys.Contains("items") || !schema.TryGetProperty("additionalProperties", out var additional)
                || additional.ValueKind != JsonValueKind.False || !schema.TryGetProperty("properties", out var fields)
                || fields.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("required", out var required)
                || required.ValueKind != JsonValueKind.Array)
                throw InvalidSchema();

            var properties = new Dictionary<string, UntrustedResultSchema>(StringComparer.Ordinal);
            foreach (var field in fields.EnumerateObject())
                if (field.Name.Length is < 1 or > 128 || !properties.TryAdd(field.Name, Read(field.Value, depth + 1)))
                    throw InvalidSchema();

            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in required.EnumerateArray())
                if (name.ValueKind != JsonValueKind.String || !properties.ContainsKey(name.GetString()!) || !names.Add(name.GetString()!))
                    throw InvalidSchema();
            return new(type, nullable, properties, names);
        }

        if (schemaKeys.Contains("properties") || schemaKeys.Contains("required") || schemaKeys.Contains("additionalProperties"))
            throw InvalidSchema();
        if (type == "array")
        {
            return schema.TryGetProperty("items", out var items)
                ? new(type, nullable, items: Read(items, depth + 1))
                : throw InvalidSchema();
        }
        if (schemaKeys.Contains("items"))
            throw InvalidSchema();
        return new(type, nullable);
    }

    private static (string Type, bool Nullable) ReadType(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && KnownType(value.GetString()))
            return (value.GetString()!, false);
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2
            && value[0].ValueKind == JsonValueKind.String && value[1].ValueKind == JsonValueKind.String)
        {
            var first = value[0].GetString();
            var second = value[1].GetString();
            var other = first == "null" ? second : second == "null" ? first : null;
            if (KnownType(other) && other != "null")
                return (other!, true);
        }
        throw InvalidSchema();
    }

    private static bool KnownType(string? type) =>
        type is "object" or "array" or "string" or "integer" or "number" or "boolean" or "null";

    internal bool Matches(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return _nullable || _type == "null";

        return _type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object && MatchesObject(value),
            "array" => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(_items!.Matches),
            "string" => value.ValueKind == JsonValueKind.String,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => false,
        };
    }

    private bool MatchesObject(JsonElement value)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateObject())
            if (!seen.Add(item.Name) || !_properties!.TryGetValue(item.Name, out var field) || !field.Matches(item.Value))
                return false;
        return _required!.IsSubsetOf(seen);
    }

    private static LlmException InvalidSchema() =>
        UntrustedStructuredRead.Refused("The extraction schema must explicitly specify types and close the list of fields.");
}

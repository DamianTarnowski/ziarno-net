using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno.Providers;

/// <summary>
/// JSON schemas for the providers' strict mode (OpenAI strict, Anthropic structured outputs / strict tools): every object
/// has <c>properties</c> and <c>additionalProperties: false</c>, every array has <c>items</c>, and there are no "any" schemas.
/// The MEAI transformation does not check these rules (for example <c>Dictionary&lt;string,T&gt;</c> leaves <c>additionalProperties</c>
/// with a schema) — a schema that violates strict but is sent as strict gives a 400 error instead of a response.
/// </summary>
public static class StrictSchema
{
    private static readonly AIJsonSchemaTransformOptions DisallowExtra = new()
    {
        DisallowAdditionalProperties = true,
        ConvertBooleanSchemas = true,
        MoveDefaultKeywordToDescription = true,
    };

    private static readonly AIJsonSchemaTransformOptions DisallowExtraRequireAll = DisallowExtra with { RequireAllProperties = true };

    private const int MaxExpandedNodes = 2048;

    // Keywords that describe a value without constraining it.
    private static readonly HashSet<string> Annotations = new(StringComparer.Ordinal)
    {
        "title", "description", "default", "examples", "$comment", "deprecated", "readOnly", "writeOnly",
    };

    /// <summary>
    /// The strict version of the schema, or <c>null</c> when it cannot be written that way. <paramref name="requireAll"/> — all fields
    /// required and <c>anyOf</c> as the only composition (OpenAI; <c>oneOf</c> is converted when its alternatives exclude each other); <paramref name="removeKeywords"/> —
    /// keywords the provider does not support (removed).
    /// Local references <c>$ref</c> (<c>#/…</c>, for example <c>#/properties/…</c> from MEAI for repeated records) that do not expand
    /// infinitely are expanded in place before the transformation, because OpenAI and Anthropic reject a <c>$ref</c> outside
    /// <c>#/$defs/…</c> and a <c>$ref</c> with a sibling <c>description</c> with a 400 error. Recursion (tree
    /// types: <c>{"$ref":"#"}</c> from MEAI or <c>#/$defs/…</c>) stays — OpenAI strict mode accepts it in that form.
    /// </summary>
    public static JsonNode? TryCreate(JsonElement schema, bool requireAll, IReadOnlySet<string>? removeKeywords = null) =>
        TryCreate(schema, requireAll, removeKeywords, allowRecursion: true);

    /// <summary>
    /// Like <see cref="TryCreate(JsonElement, bool, IReadOnlySet{string}?)"/>; <paramref name="allowRecursion"/> = <c>false</c> is for
    /// providers without recursive schemas (Anthropic structured outputs and strict tools: "Recursive schemas — not supported") —
    /// a schema with a reference that cannot be expanded then returns <c>null</c> (the provider goes without strict instead of a 400 error).
    /// </summary>
    public static JsonNode? TryCreate(JsonElement schema, bool requireAll, IReadOnlySet<string>? removeKeywords, bool allowRecursion)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            JsonElement source = schema;
            JsonDocument? inlinedDocument = null;
            try
            {
                var raw = schema.GetRawText();
                if (raw.Contains("\"$ref\"", StringComparison.Ordinal)
                    && JsonNode.Parse(raw) is JsonObject parsed
                    && TryInlineLocalReferences(parsed) is { } inlined)
                {
                    inlinedDocument = JsonDocument.Parse(inlined.ToJsonString());
                    source = inlinedDocument.RootElement;
                }

                var transformed = JsonNode.Parse(AIJsonUtilities.TransformSchema(source, requireAll ? DisallowExtraRequireAll : DisallowExtra).GetRawText());
                if (transformed is null)
                {
                    return null;
                }

                if (removeKeywords is { Count: > 0 })
                {
                    RemoveKeywords(transformed, removeKeywords);
                }

                if (requireAll && !TryUseAnyOfOnly(transformed, transformed as JsonObject, isRoot: true))
                {
                    return null;
                }

                if (allowRecursion)
                {
                    StripRecursiveReferenceAnnotations(transformed);
                }

                return IsCompatible(transformed, transformed as JsonObject, allowRecursion) ? transformed : null;
            }
            finally
            {
                inlinedDocument?.Dispose();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or JsonException)
        {
            return null;
        }
    }

    // OpenAI's Structured Outputs guide: these keywords are not supported, and a schema that has them is rejected with a 400 error.
    private static readonly string[] UnsupportedComposition = ["allOf", "not", "if", "then", "else", "dependentRequired", "dependentSchemas"];

    /// <summary>
    /// The only composition in OpenAI strict mode is <c>anyOf</c>, so <c>oneOf</c> becomes <c>anyOf</c> when no value can match two of its
    /// alternatives; otherwise <c>anyOf</c> would accept values that the schema forbids. False means a keyword that cannot be written that
    /// way (or <c>oneOf</c> at the root, where <c>anyOf</c> is not allowed either); the provider then sends the original without strict.
    /// </summary>
    private static bool TryUseAnyOfOnly(JsonNode? node, JsonObject? root, bool isRoot = false)
    {
        if (node is JsonArray array)
        {
            return array.All(item => TryUseAnyOfOnly(item, root));
        }

        if (node is not JsonObject schema)
        {
            return true;
        }

        if (UnsupportedComposition.Any(schema.ContainsKey) || (schema.ContainsKey("oneOf") && (isRoot || schema.ContainsKey("anyOf"))))
        {
            return false;
        }

        if (schema["oneOf"] is { } alternatives)
        {
            if (alternatives is not JsonArray list || !ExcludeEachOther(list, root!))
            {
                return false;
            }

            schema.Remove("oneOf");
            schema["anyOf"] = alternatives;
        }

        return schema.All(p => p.Key switch
        {
            "enum" or "const" or "default" or "examples" or "required" => true,
            "properties" or "$defs" or "definitions" or "patternProperties" when p.Value is JsonObject named => named.All(n => TryUseAnyOfOnly(n.Value, root)),
            _ => TryUseAnyOfOnly(p.Value, root),
        });
    }

    private const int MaxExclusionSteps = 512;

    private static bool ExcludeEachOther(JsonArray alternatives, JsonObject root)
    {
        for (var i = 0; i < alternatives.Count; i++)
        {
            for (var j = i + 1; j < alternatives.Count; j++)
            {
                var steps = MaxExclusionSteps;
                if (!AreExclusive(alternatives[i], alternatives[j], root, ref steps))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Whether it is certain that no value matches both schemas: different types, different <c>enum</c> or <c>const</c> values, or objects with
    /// a field required in both whose schemas exclude each other (a discriminator). Everything else counts as a possible overlap, also a
    /// comparison that exceeds <paramref name="steps"/> (recursive unions have no end).
    /// </summary>
    private static bool AreExclusive(JsonNode? first, JsonNode? second, JsonObject root, ref int steps)
    {
        if (--steps < 0 || first is not JsonObject a || second is not JsonObject b)
        {
            return false;
        }

        if (Reference(a) is { } pointerA)
        {
            return AreExclusive(pointerA == "#" ? root : ResolvePointer(root, pointerA), b, root, ref steps);
        }

        if (Reference(b) is { } pointerB)
        {
            return AreExclusive(a, pointerB == "#" ? root : ResolvePointer(root, pointerB), root, ref steps);
        }

        if (AllExclusive(a, b, root, ref steps) || AllExclusive(b, a, root, ref steps))
        {
            return true;
        }

        var valuesA = Values(a);
        var valuesB = Values(b);
        if (valuesA is not null && valuesB is not null && !valuesA.Any(x => valuesB.Any(y => JsonNode.DeepEquals(x, y))))
        {
            return true;
        }

        var shared = Kinds(a, valuesA);
        shared.IntersectWith(Kinds(b, valuesB));
        if (shared.Count == 0)
        {
            return true;
        }

        if (shared.Count > 1 || !shared.Contains("object") || a["properties"] is not JsonObject fieldsA || b["properties"] is not JsonObject fieldsB)
        {
            return false;
        }

        foreach (var (name, field) in fieldsA)
        {
            if (Requires(a, name) && Requires(b, name) && AreExclusive(field, fieldsB[name], root, ref steps))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether every alternative of a union excludes the other schema; false for a schema without a union.</summary>
    private static bool AllExclusive(JsonObject union, JsonObject other, JsonObject root, ref int steps)
    {
        if ((union["anyOf"] ?? union["oneOf"]) is not JsonArray { Count: > 0 } alternatives)
        {
            return false;
        }

        foreach (var alternative in alternatives)
        {
            if (!AreExclusive(alternative, other, root, ref steps))
            {
                return false;
            }
        }

        return true;
    }

    private static string? Reference(JsonObject schema) => schema["$ref"] is JsonValue value && value.TryGetValue<string>(out var pointer) ? pointer : null;

    private static bool Requires(JsonObject schema, string name) =>
        schema["required"] is JsonArray required && required.Any(r => r is JsonValue value && value.TryGetValue<string>(out var field) && field == name);

    /// <summary>The only values the schema allows, or null when it does not list them. A null item is the JSON null.</summary>
    private static List<JsonNode?>? Values(JsonObject schema) =>
        schema.TryGetPropertyValue("const", out var constant) ? [constant] : schema["enum"] is JsonArray values ? [.. values] : null;

    /// <summary>JSON types the schema may allow. An integer is also a number.</summary>
    private static HashSet<string> Kinds(JsonObject schema, List<JsonNode?>? values)
    {
        HashSet<string> kinds = schema["type"] switch
        {
            JsonValue single when single.TryGetValue<string>(out var type) => [type],
            JsonArray list => [.. list.Select(n => n is JsonValue v && v.TryGetValue<string>(out var type) ? type : null).OfType<string>()],
            _ => ["object", "array", "string", "number", "boolean", "null"],
        };
        if (kinds.Remove("integer"))
        {
            kinds.Add("number");
        }

        if (values is not null)
        {
            kinds.IntersectWith(values.Select(v => v?.GetValueKind() switch
            {
                null => "null",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                { } kind => kind.ToString().ToLowerInvariant(),
            }));
        }

        return kinds;
    }

    /// <summary>Whether the schema satisfies the strict mode rules (with recursion through <c>#</c> and <c>#/$defs/…</c>, as in OpenAI).</summary>
    public static bool IsCompatible(JsonNode node) => IsCompatible(node, node as JsonObject, allowRecursion: true);

    private static bool IsCompatible(JsonNode node, JsonObject? root, bool allowRecursion)
    {
        if (node is not JsonObject schema)
        {
            return false;
        }

        if (schema["$ref"] is { } refNode)
        {
            // After expansion only recursive (or unresolvable) references remain. In OpenAI strict mode they may point
            // only to the root (#) or to #/$defs/<name> / #/definitions/<name>, with no sibling keywords (even a
            // description next to $ref gives 400 invalid_json_schema); Anthropic does not accept recursive schemas at all.
            if (!allowRecursion
                || schema.Count != 1
                || refNode is not JsonValue refValue
                || !refValue.TryGetValue<string>(out var pointer)
                || root is null)
            {
                return false;
            }

            return pointer == "#"
                || ((pointer.StartsWith("#/$defs/", StringComparison.Ordinal) || pointer.StartsWith("#/definitions/", StringComparison.Ordinal))
                    && ResolvePointer(root, pointer) is JsonObject);
        }

        var types = schema["type"] switch
        {
            JsonValue value when value.TryGetValue<string>(out var single) => [single],
            JsonArray list => list.Select(n => n is JsonValue v && v.TryGetValue<string>(out var t) ? t : null).OfType<string>().ToArray(),
            _ => Array.Empty<string>(),
        };
        var composite = schema["anyOf"] ?? schema["oneOf"] ?? schema["allOf"];
        if (types.Length == 0 && composite is null && schema["enum"] is null && schema["const"] is null)
        {
            return false;
        }

        if (types.Contains("object"))
        {
            if (schema["properties"] is not JsonObject properties
                || schema["additionalProperties"] is not JsonValue additional
                || !additional.TryGetValue<bool>(out var allowed)
                || allowed
                || properties.Any(p => p.Value is null || !IsCompatible(p.Value, root, allowRecursion)))
            {
                return false;
            }
        }

        if (types.Contains("array") && (schema["items"] is not { } items || !IsCompatible(items, root, allowRecursion)))
        {
            return false;
        }

        if (composite is JsonArray alternatives && alternatives.Any(a => a is null || !IsCompatible(a, root, allowRecursion)))
        {
            return false;
        }

        foreach (var definitions in new[] { schema["$defs"], schema["definitions"] })
        {
            if (definitions is JsonObject named && named.Any(d => d.Value is null || !IsCompatible(d.Value, root, allowRecursion)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Description and title next to a recursive reference (<c>{"description":"…","$ref":"#"}</c>) — strict mode rejects every keyword
    /// next to <c>$ref</c>, and the reference cannot be expanded, so the annotations are removed (the type's description stays where the reference points).
    /// </summary>
    private static void StripRecursiveReferenceAnnotations(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj.ContainsKey("$ref"))
                {
                    obj.Remove("description");
                    obj.Remove("title");
                }

                foreach (var (key, child) in obj.ToList())
                {
                    if (key is not ("enum" or "const" or "default" or "examples" or "required"))
                    {
                        StripRecursiveReferenceAnnotations(child);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    StripRecursiveReferenceAnnotations(item);
                }

                break;
        }
    }

    private static JsonObject? TryInlineLocalReferences(JsonObject root)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        var nodes = 0;
        var hasRemainingRef = false;
        if (InlineNode(root, root, active, ref nodes, ref hasRemainingRef) is not JsonObject resolved)
        {
            return null;
        }

        if (!hasRemainingRef)
        {
            resolved.Remove("$defs");
            resolved.Remove("definitions");
        }

        return resolved;
    }

    private static JsonNode? InlineNode(JsonNode? node, JsonObject root, HashSet<string> active, ref int nodes, ref bool hasRemainingRef)
    {
        if (++nodes > MaxExpandedNodes)
        {
            return null;
        }

        switch (node)
        {
            case JsonObject obj when obj["$ref"] is JsonValue refValue && refValue.TryGetValue<string>(out var pointer):
            {
                if (!pointer.StartsWith("#/", StringComparison.Ordinal)
                    || active.Contains(pointer)
                    || ResolvePointer(root, pointer) is not JsonObject target)
                {
                    hasRemainingRef = true;
                    return obj.DeepClone();
                }

                active.Add(pointer);
                try
                {
                    if (InlineNode(target, root, active, ref nodes, ref hasRemainingRef) is not JsonObject inlinedTarget)
                    {
                        return null;
                    }

                    foreach (var (key, sibling) in obj)
                    {
                        if (key == "$ref")
                        {
                            continue;
                        }

                        var inlinedSibling = InlineNode(sibling, root, active, ref nodes, ref hasRemainingRef);
                        if (sibling is not null && inlinedSibling is null)
                        {
                            return null;
                        }

                        // Both the target and its siblings apply. An annotation at the reference takes precedence, but two different
                        // constraints under one keyword have no single value, so such a schema has no strict version.
                        if (!Annotations.Contains(key) && inlinedTarget.TryGetPropertyValue(key, out var constraint)
                            && !JsonNode.DeepEquals(constraint, inlinedSibling))
                        {
                            throw new NotSupportedException($"The keyword {key} next to $ref contradicts the referenced schema.");
                        }

                        inlinedTarget[key] = inlinedSibling;
                    }

                    return inlinedTarget;
                }
                finally
                {
                    active.Remove(pointer);
                }
            }

            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var (key, child) in obj)
                {
                    if ((key is "properties" or "$defs" or "definitions" or "patternProperties") && child is JsonObject map)
                    {
                        var mapCopy = new JsonObject();
                        foreach (var (entryKey, entryVal) in map)
                        {
                            var inlinedEntry = InlineNode(entryVal, root, active, ref nodes, ref hasRemainingRef);
                            if (entryVal is not null && inlinedEntry is null)
                            {
                                return null;
                            }

                            mapCopy[entryKey] = inlinedEntry;
                        }

                        copy[key] = mapCopy;
                    }
                    else if (key is "enum" or "const" or "default" or "examples" or "required")
                    {
                        copy[key] = child?.DeepClone();
                    }
                    else
                    {
                        var inlinedChild = InlineNode(child, root, active, ref nodes, ref hasRemainingRef);
                        if (child is not null && inlinedChild is null)
                        {
                            return null;
                        }

                        copy[key] = inlinedChild;
                    }
                }

                return copy;
            }

            case JsonArray array:
            {
                var copy = new JsonArray();
                foreach (var item in array)
                {
                    var inlinedItem = InlineNode(item, root, active, ref nodes, ref hasRemainingRef);
                    if (item is not null && inlinedItem is null)
                    {
                        return null;
                    }

                    copy.AddNode(inlinedItem);
                }

                return copy;
            }

            default:
                return node?.DeepClone();
        }
    }

    private static JsonNode? ResolvePointer(JsonNode root, string pointer)
    {
        if (!pointer.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        JsonNode? current = root;
        foreach (var rawSegment in pointer.AsSpan(2).ToString().Split('/'))
        {
            var segment = rawSegment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            current = current switch
            {
                JsonObject obj => obj[segment],
                JsonArray arr when int.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
                    && index >= 0 && index < arr.Count => arr[index],
                _ => null,
            };
            if (current is null)
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>
    /// Removes the given keywords from the whole schema (for example <c>minimum</c>, <c>maxLength</c>). Field names in <c>properties</c>
    /// and definition names in <c>$defs</c> are not keywords — a field named "minimum" stays.
    /// </summary>
    public static void RemoveKeywords(JsonNode? node, IReadOnlySet<string> keywords)
    {
        if (node is JsonArray array)
        {
            foreach (var child in array.ToList())
            {
                RemoveKeywords(child, keywords);
            }

            return;
        }

        if (node is not JsonObject schema)
        {
            return;
        }

        foreach (var key in schema.Select(p => p.Key).Where(keywords.Contains).ToList())
        {
            schema.Remove(key);
        }

        foreach (var (key, value) in schema.ToList())
        {
            if (key is "properties" or "$defs" or "definitions" or "patternProperties" && value is JsonObject named)
            {
                foreach (var (_, subschema) in named.ToList())
                {
                    RemoveKeywords(subschema, keywords);
                }
            }
            else if (key is not ("enum" or "const" or "default" or "examples" or "required") && value is JsonObject or JsonArray)
            {
                RemoveKeywords(value, keywords);
            }
        }
    }

    private static readonly HashSet<string> StandardKeywords = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$ref", "$defs", "$comment", "$anchor", "$dynamicRef", "$dynamicAnchor", "$vocabulary", "definitions",
        "type", "enum", "const", "title", "description", "default", "examples", "deprecated", "readOnly", "writeOnly",
        "format", "pattern", "contentEncoding", "contentMediaType", "contentSchema", "allOf", "anyOf", "oneOf", "not", "if", "then", "else",
        "properties", "patternProperties", "additionalProperties", "propertyNames", "required", "dependentRequired", "dependentSchemas",
        "dependencies", "unevaluatedProperties", "minProperties", "maxProperties", "items", "prefixItems", "additionalItems",
        "unevaluatedItems", "contains", "minContains", "maxContains", "minItems", "maxItems", "uniqueItems",
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength",
    };

    /// <summary>
    /// A copy of the schema without keywords from outside JSON Schema (for example <c>x-order</c> from an MCP server or <c>example</c> from
    /// OpenAPI). Claude models newer than 5.5 reject them in strict mode with a 400 error. <c>nullable: true</c> from OpenAPI becomes
    /// <c>anyOf</c> with <c>null</c>, so the field still accepts a missing value. Field names and <c>enum</c>/<c>default</c> values stay unchanged.
    /// </summary>
    public static JsonNode WithStandardKeywordsOnly(JsonNode schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return Standardize(schema, root: true);
    }

    private static JsonNode Standardize(JsonNode node, bool root)
    {
        if (node is JsonArray array)
        {
            var items = new JsonArray();
            foreach (var item in array)
            {
                items.AddNode(item is null ? null : Standardize(item, root: false));
            }

            return items;
        }

        if (node is not JsonObject schema)
        {
            return node.DeepClone();
        }

        var copy = new JsonObject();
        foreach (var (key, value) in schema)
        {
            if (!StandardKeywords.Contains(key))
            {
                continue;
            }

            if (key is "properties" or "$defs" or "definitions" or "patternProperties" or "dependentSchemas" or "dependencies" && value is JsonObject named)
            {
                var map = new JsonObject();
                foreach (var (name, subschema) in named)
                {
                    // "dependencies" from draft-07: a list of field names or a schema.
                    map[name] = subschema is JsonObject ? Standardize(subschema, root: false) : subschema?.DeepClone();
                }

                copy[key] = map;
            }
            else
            {
                copy[key] = value is null || key is "enum" or "const" or "default" or "examples" or "required" or "type" or "dependentRequired" or "$vocabulary"
                    ? value?.DeepClone()
                    : Standardize(value, root: false);
            }
        }

        var nullable = !root && schema["nullable"] is JsonValue flag && flag.TryGetValue<bool>(out var allowsNull) && allowsNull
            && !(copy["type"] is JsonArray types && types.Any(t => t is JsonValue v && v.TryGetValue<string>(out var name) && name == "null"));
        return nullable
            ? new JsonObject { ["anyOf"] = new JsonArray().AddNode(copy).AddNode(new JsonObject { ["type"] = "null" }) }
            : copy;
    }
}

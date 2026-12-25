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
[System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class StrictSchema
{
    private static readonly AIJsonSchemaTransformOptions DisallowExtra = new()
    {
        DisallowAdditionalProperties = true,
        ConvertBooleanSchemas = true,
        MoveDefaultKeywordToDescription = true,
    };

    private static readonly AIJsonSchemaTransformOptions DisallowExtraRequireAll = DisallowExtra with { RequireAllProperties = true };

    // Without closing: a definition that accepts other fields still has no strict version.
    private static readonly AIJsonSchemaTransformOptions RequireAllInDefinitions = DisallowExtraRequireAll with { DisallowAdditionalProperties = false };

    private const int MaxExpandedNodes = 2048;
    private const int MaxNotedConstraint = 300;

    // Keywords that describe a value without constraining it.
    private static readonly HashSet<string> Annotations = new(StringComparer.Ordinal)
    {
        "title", "description", "default", "examples", "$comment", "deprecated", "readOnly", "writeOnly",
    };

    /// <summary>
    /// The strict version of the schema, or <c>null</c> when it cannot be written that way. <paramref name="requireAll"/> — all fields
    /// required and <c>anyOf</c> as the only composition (OpenAI; <c>oneOf</c> is converted when its alternatives exclude each other); <paramref name="removeKeywords"/> —
    /// keywords the provider does not support (moved to the description of the field, so the model still sees them).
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

                if (requireAll)
                {
                    RequireAllFieldsInDefinitions(transformed);
                }

                if (requireAll || removeKeywords is { Count: > 0 })
                {
                    MoveToDescription(transformed, removeKeywords, requireAll);
                }

                if (requireAll && (!TryUseAnyOfOnly(transformed, JsonNode.Parse(source.GetRawText()), roots: null, isRoot: true)
                    || !HasFiniteValues(transformed as JsonObject)))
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

    /// <summary>
    /// Whether a tool schema has a field that can only be left out: not required, without a default and without <c>null</c> among its values. The
    /// parameters count and the fields of all objects inside them, also in arrays, variants and references. In OpenAI's strict mode every field is
    /// required, so the model would have to invent a date or a filter that nobody gave.
    /// </summary>
    public static bool HasParameterThatCanOnlyBeOmitted(JsonElement schema)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var nullability = new Dictionary<string, bool?>(StringComparer.Ordinal);
        var nullChecksLeft = 100_000;
        var pending = new Stack<JsonElement>();
        pending.Push(schema);
        while (pending.TryPop(out var node))
        {
            if (node.ValueKind != JsonValueKind.Object) continue;
            if (node.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            {
                var required = node.TryGetProperty("required", out var names) && names.ValueKind == JsonValueKind.Array
                    ? names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!).ToHashSet(StringComparer.Ordinal)
                    : [];
                foreach (var property in properties.EnumerateObject())
                {
                    if (!required.Contains(property.Name) && (property.Value.ValueKind == JsonValueKind.False
                        || (property.Value.ValueKind == JsonValueKind.Object && !property.Value.TryGetProperty("default", out _)
                            && MayBeNull(property.Value, 0) != true)))
                    {
                        return true;
                    }

                    pending.Push(property.Value);
                }
            }

            // Only referenced definitions count. Walk the fields iteratively, even for long reference chains.
            if (node.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String
                && visited.Add(reference.GetString()!) && ResolvePointer(schema, reference.GetString()!) is { } target)
                pending.Push(target);
            if (node.TryGetProperty("items", out var items)) pending.Push(items);
            foreach (var keyword in (ReadOnlySpan<string>)["prefixItems", "anyOf", "oneOf", "allOf"])
            {
                if (node.TryGetProperty(keyword, out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var member in list.EnumerateArray()) pending.Push(member);
            }
        }

        return false;

        // An unresolved cycle or an excessive depth is no evidence that null can replace an omitted field.
        bool? MayBeNull(JsonElement value, int depth)
        {
            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
            if (depth > 128 || --nullChecksLeft < 0 || value.ValueKind != JsonValueKind.Object) return null;
            if (value.TryGetProperty("type", out var type)
                && !(type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Any(IsNull) : IsNull(type)))
            {
                return false;
            }

            if ((value.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array && !values.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.Null))
                || (value.TryGetProperty("const", out var constant) && constant.ValueKind != JsonValueKind.Null))
            {
                return false;
            }

            bool? allowed = true;
            if (value.TryGetProperty("not", out var excluded)) allowed &= !MayBeNull(excluded, depth + 1);
            foreach (var keyword in (ReadOnlySpan<string>)["anyOf", "oneOf", "allOf"])
            {
                if (!value.TryGetProperty(keyword, out var alternatives) || alternatives.ValueKind != JsonValueKind.Array) continue;
                var matches = 0;
                var unresolved = 0;
                foreach (var alternative in alternatives.EnumerateArray())
                {
                    var accepts = MayBeNull(alternative, depth + 1);
                    if (accepts is true) matches++;
                    if (accepts is null) unresolved++;
                }

                bool? acceptsNull = keyword switch
                {
                    "anyOf" when matches > 0 => true,
                    "oneOf" when matches > 1 => false,
                    "allOf" when matches + unresolved < alternatives.GetArrayLength() => false,
                    _ when unresolved > 0 => null,
                    "allOf" => true,
                    _ => matches == 1,
                };
                allowed &= acceptsNull;
                if (allowed is false) return false;
            }

            if (value.TryGetProperty("$ref", out var reference) && reference.ValueKind == JsonValueKind.String)
            {
                var pointer = reference.GetString()!;
                if (!nullability.TryGetValue(pointer, out var permitsNull))
                {
                    nullability[pointer] = null;
                    permitsNull = ResolvePointer(schema, pointer) is { } target ? MayBeNull(target, depth + 1) : null;
                    // An active cycle can be undecided here and resolved in the next field. Cache only definite answers.
                    if (permitsNull is null) nullability.Remove(pointer);
                    else nullability[pointer] = permitsNull;
                }
                allowed &= permitsNull;
            }
            return allowed;
        }

        static bool IsNull(JsonElement type) => type.ValueKind == JsonValueKind.String && type.ValueEquals("null");
    }

    private static JsonElement? ResolvePointer(JsonElement root, string pointer)
    {
        if (pointer == "#")
        {
            return root;
        }

        if (!pointer.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        var current = root;
        foreach (var rawSegment in pointer[2..].Split('/'))
        {
            var segment = rawSegment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(segment, out var field))
            {
                current = field;
            }
            else if (current.ValueKind == JsonValueKind.Array
                && int.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
                && index < current.GetArrayLength())
            {
                current = current[index];
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    // OpenAI strict mode, checked on 2026-12-24: another format of a string and these keywords give a 400 error ("'uri' is not a valid format",
    // "'uniqueItems' is not permitted"). Formats of numbers, lengths, ranges and patterns are accepted.
    private static readonly HashSet<string> OpenAIStringFormats = new(StringComparer.Ordinal)
    {
        "date-time", "time", "date", "duration", "email", "hostname", "ipv4", "ipv6", "uuid",
    };

    private static readonly HashSet<string> OpenAIUnsupportedKeywords = new(StringComparer.Ordinal)
    {
        "uniqueItems", "minProperties", "maxProperties", "propertyNames", "contains", "minContains", "maxContains", "unevaluatedProperties", "unevaluatedItems",
    };

    /// <summary>
    /// Removes the constraints that the provider's strict mode does not accept and writes them in the description of the same field:
    /// "Rating (minimum: 1, maximum: 5)". Without that the model would know less than without strict mode.
    /// </summary>
    private static void MoveToDescription(JsonNode? node, IReadOnlySet<string>? keywords, bool openAI)
    {
        if (node is JsonArray array)
        {
            foreach (var child in array)
            {
                MoveToDescription(child, keywords, openAI);
            }

            return;
        }

        if (node is not JsonObject schema)
        {
            return;
        }

        List<string>? notes = null;
        foreach (var (key, value) in schema.ToList())
        {
            var unsupported = keywords?.Contains(key) == true || (openAI && (OpenAIUnsupportedKeywords.Contains(key)
                || (key == "format" && !IsNumeric(schema) && (value is not JsonValue format || !format.TryGetValue<string>(out var name) || !OpenAIStringFormats.Contains(name)))));
            if (!unsupported)
            {
                continue;
            }

            schema.Remove(key);
            if (value?.ToJsonString() is { } constraint && (value is JsonValue || constraint.Length <= MaxNotedConstraint))
            {
                (notes ??= []).Add($"{key}: {(value is JsonValue ? constraint.Trim('"') : constraint)}");   // also a schema, as in "contains"
            }
        }

        if (notes is not null)
        {
            var description = schema["description"] is JsonValue current && current.TryGetValue<string>(out var text) ? text.TrimEnd() : "";
            var added = $"({string.Join(", ", notes)})";
            schema["description"] = description.Length == 0 ? added : $"{description} {added}";
        }

        foreach (var (key, value) in schema.ToList())
        {
            if (key is "properties" or "$defs" or "definitions" or "patternProperties" && value is JsonObject named)
            {
                foreach (var (_, subschema) in named)
                {
                    MoveToDescription(subschema, keywords, openAI);
                }
            }
            else if (key is not ("enum" or "const" or "default" or "examples" or "required") && value is JsonObject or JsonArray)
            {
                MoveToDescription(value, keywords, openAI);
            }
        }

        static bool IsNumeric(JsonObject schema) => schema["type"] switch
        {
            JsonArray types => types.Any(t => t is JsonValue v && v.TryGetValue<string>(out var type) && type is "integer" or "number")
                && !types.Any(t => t is JsonValue v && v.TryGetValue<string>(out var type) && type == "string"),
            JsonValue single => single.TryGetValue<string>(out var type) && type is "integer" or "number",
            _ => false,
        };
    }

    /// <summary>
    /// The MEAI transform skips <c>$defs</c>, where recursive types stay. An optional field outside <c>required</c> and <c>default</c> end with a 400
    /// error in OpenAI's strict mode.
    /// </summary>
    private static void RequireAllFieldsInDefinitions(JsonNode transformed)
    {
        foreach (var key in new[] { "$defs", "definitions" })
        {
            if ((transformed as JsonObject)?[key] is not JsonObject definitions)
            {
                continue;
            }

            foreach (var (name, definition) in definitions.ToList())
            {
                if (definition is JsonObject)
                {
                    using var document = JsonDocument.Parse(definition.ToJsonString());
                    definitions[name] = JsonNode.Parse(AIJsonUtilities.TransformSchema(document.RootElement, RequireAllInDefinitions).GetRawText());
                }
            }
        }
    }

    /// <summary>
    /// Whether every type that a reference leads to can be written in finite JSON. With all fields required, an optional field of the same type
    /// without <c>null</c> ("child" in a tree) would have to nest without end, and a server that enforces the schema would lead the model up to the
    /// output limit. Such a schema goes without strict.
    /// </summary>
    private static bool HasFiniteValues(JsonObject? root)
    {
        if (root is null)
        {
            return true;
        }

        var targets = new HashSet<JsonNode>(ReferenceEqualityComparer.Instance) { root };
        AddReferenced(root, root, targets);

        // Every pass proves more from what is already proven: that a type has a finite value of this kind. With no progress the rest has none.
        var unproven = targets.SelectMany(static type => JsonKinds.Select(kind => (Type: type, Kind: kind))).ToHashSet();
        while (unproven.RemoveWhere(fact => Ends(fact.Type, fact.Kind, root, unproven)) > 0)
        {
        }

        return targets.All(type => JsonKinds.Any(kind => !unproven.Contains((type, kind))));
    }

    private static void AddReferenced(JsonNode? node, JsonObject root, HashSet<JsonNode> targets)
    {
        if (node is JsonObject schema && Reference(schema) is { } pointer && (pointer == "#" ? root : ResolvePointer(root, pointer)) is { } target
            && targets.Add(target))
        {
            AddReferenced(target, root, targets);
        }

        // Definitions come in only through a reference: an unused one forces nothing.
        var isRoot = ReferenceEquals(node, root);
        foreach (var child in node is JsonObject map
            ? map.Where(field => !isRoot || field.Key is not ("$defs" or "definitions")).Select(static field => field.Value)
            : node as JsonArray ?? [])
        {
            AddReferenced(child, root, targets);
        }
    }

    /// <summary>
    /// Whether the schema has a finite value of this JSON type. Everything in one schema applies together: its fields, one of the alternatives of its
    /// union and the referenced type must allow the same type of value.
    /// </summary>
    private static bool Ends(JsonNode? node, string kind, JsonObject root, HashSet<(JsonNode Type, string Kind)> unproven)
    {
        if (node is not JsonObject schema)
        {
            return true;
        }

        var values = Values(schema);
        if (!Kinds(schema, values).Contains(kind)
            || (Reference(schema) is { } pointer && (pointer == "#" ? root : ResolvePointer(root, pointer)) is { } target && unproven.Contains((target, kind)))
            || (Union(schema) is { } alternatives && !alternatives.Any(alternative => Ends(alternative, kind, root, unproven))))
        {
            return false;
        }

        return values is not null || kind switch
        {
            "array" => !HasRequiredItems(schema) || HasEnd(schema["items"]),
            "object" => Required(schema).All(name => HasEnd((schema["properties"] as JsonObject)?[name])),
            _ => true,
        };

        bool HasEnd(JsonNode? inner) => JsonKinds.Any(any => Ends(inner, any, root, unproven));
    }

    // 1, 1.0 and 1e0 are the same number in JSON Schema.
    private static bool HasRequiredItems(JsonObject schema) =>
        schema["minItems"] is JsonValue count && (count.TryGetValue<int>(out var whole) ? whole > 0 : count.TryGetValue<double>(out var min) && min > 0);

    // OpenAI's Structured Outputs guide: these keywords are not supported, and a schema that has them is rejected with a 400 error.
    private static readonly string[] UnsupportedComposition = ["allOf", "not", "if", "then", "else", "dependentRequired", "dependentSchemas"];

    /// <summary>
    /// The only composition in OpenAI strict mode is <c>anyOf</c>, so <c>oneOf</c> becomes <c>anyOf</c> when no value can match two of its
    /// alternatives; otherwise <c>anyOf</c> would accept values that the schema forbids. False means a keyword that cannot be written that
    /// way (or <c>oneOf</c> at the root, where <c>anyOf</c> is not allowed either); the provider then sends the original without strict.
    /// </summary>
    private static bool TryUseAnyOfOnly(JsonNode? node, JsonNode? original, Roots? roots, bool isRoot = false)
    {
        if (node is JsonArray array)
        {
            return array.Select((item, i) => TryUseAnyOfOnly(item, original is JsonArray items && i < items.Count ? items[i] : null, roots)).All(static done => done);
        }

        if (node is not JsonObject schema)
        {
            return true;
        }

        var source = original as JsonObject;
        roots ??= new Roots(schema, source ?? []);

        if (UnsupportedComposition.Any(schema.ContainsKey) || (schema.ContainsKey("oneOf") && (isRoot || schema.ContainsKey("anyOf"))))
        {
            return false;
        }

        if (schema["oneOf"] is { } alternatives)
        {
            if (alternatives is not JsonArray list || source?["oneOf"] is not JsonArray originals || !ExcludeEachOther(list, originals, roots))
            {
                return false;
            }

            schema.Remove("oneOf");
            schema["anyOf"] = alternatives;
        }

        return schema.All(p => p.Key switch
        {
            "enum" or "const" or "default" or "examples" or "required" => true,
            "properties" or "$defs" or "definitions" or "patternProperties" when p.Value is JsonObject named =>
                named.All(n => TryUseAnyOfOnly(n.Value, (source?[p.Key] as JsonObject)?[n.Key], roots)),
            "anyOf" => TryUseAnyOfOnly(p.Value, source?["anyOf"] ?? source?["oneOf"], roots),   // oneOf was just replaced above
            _ => TryUseAnyOfOnly(p.Value, source?[p.Key], roots),
        });
    }

    private const int MaxExclusionSteps = 512;

    /// <summary>
    /// Whether every value that the strict version of one alternative allows is forbidden in the original of every other. Comparing the strict
    /// versions alone is not enough: closed objects exclude each other also when in the original one accepts the additional fields of the other.
    /// </summary>
    private static bool ExcludeEachOther(JsonArray alternatives, JsonArray originals, Roots roots)
    {
        if (alternatives.Count != originals.Count)
        {
            return false;
        }

        for (var i = 0; i < alternatives.Count; i++)
        {
            for (var j = 0; j < alternatives.Count; j++)
            {
                var steps = MaxExclusionSteps;
                if (i != j && !NeverFits(alternatives[i], originals[j], roots, ref steps))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>The roots in which references are looked up: the transformed schema and the original.</summary>
    private sealed record Roots(JsonObject Strict, JsonObject Original);

    /// <summary>
    /// Whether it is certain that no value of <paramref name="strict"/> (an object has exactly the declared fields) matches
    /// <paramref name="original"/>: another type, other <c>enum</c> or <c>const</c> values, a missing field that the original requires, a field that
    /// the original does not allow, or a field whose schemas exclude each other (a discriminator). Everything else counts as a possible match,
    /// also a comparison that exceeds <paramref name="steps"/> (recursive unions have no end).
    /// </summary>
    private static bool NeverFits(JsonNode? strict, JsonNode? original, Roots roots, ref int steps)
    {
        if (--steps < 0 || strict is not JsonObject a || original is not JsonObject b)
        {
            return false;
        }

        if (Reference(a) is { } pointerA)
        {
            return NeverFits(pointerA == "#" ? roots.Strict : ResolvePointer(roots.Strict, pointerA), b, roots, ref steps);
        }

        if (Reference(b) is { } pointerB)
        {
            return NeverFits(a, pointerB == "#" ? roots.Original : ResolvePointer(roots.Original, pointerB), roots, ref steps);
        }

        if (Union(a) is { } fromStrict)
        {
            var all = true;
            foreach (var alternative in fromStrict)
            {
                all = all && NeverFits(alternative, b, roots, ref steps);
            }

            if (all)
            {
                return true;
            }
        }

        if (Union(b) is { } fromOriginal)
        {
            var all = true;
            foreach (var alternative in fromOriginal)
            {
                all = all && NeverFits(a, alternative, roots, ref steps);
            }

            if (all)
            {
                return true;
            }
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

        if (shared.Count > 1 || !shared.Contains("object"))
        {
            return false;
        }

        var fieldsA = a["properties"] as JsonObject;
        var fieldsB = b["properties"] as JsonObject;
        if ((IsClosed(a) && Required(b).Any(name => fieldsA?.ContainsKey(name) != true))
            || (IsClosed(b) && Required(a).Any(name => fieldsB?.ContainsKey(name) != true)))
        {
            return true;
        }

        foreach (var name in Required(a))
        {
            if (fieldsB?[name] is { } field && NeverFits(fieldsA?[name], field, roots, ref steps))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonArray? Union(JsonObject schema) => (schema["anyOf"] ?? schema["oneOf"]) is JsonArray { Count: > 0 } alternatives ? alternatives : null;

    /// <summary>Whether the object accepts no fields outside <c>properties</c>.</summary>
    private static bool IsClosed(JsonObject schema) =>
        schema["additionalProperties"] is JsonValue extra && extra.TryGetValue<bool>(out var allowed) && !allowed && schema["patternProperties"] is null;

    private static IEnumerable<string> Required(JsonObject schema) =>
        schema["required"] is JsonArray required
            ? required.Select(r => r is JsonValue value && value.TryGetValue<string>(out var name) ? name : null).OfType<string>()
            : [];

    private static string? Reference(JsonObject schema) => schema["$ref"] is JsonValue value && value.TryGetValue<string>(out var pointer) ? pointer : null;

    /// <summary>The only values the schema allows, or null when it does not list them. A null item is the JSON null.</summary>
    private static List<JsonNode?>? Values(JsonObject schema) =>
        schema.TryGetPropertyValue("const", out var constant) ? [constant] : schema["enum"] is JsonArray values ? [.. values] : null;

    /// <summary>The simple types go first: most schemas end with one of them, without a look inside.</summary>
    private static readonly string[] JsonKinds = ["null", "boolean", "number", "string", "array", "object"];

    /// <summary>JSON types the schema may allow. An integer is also a number.</summary>
    private static HashSet<string> Kinds(JsonObject schema, List<JsonNode?>? values)
    {
        HashSet<string> kinds = schema["type"] switch
        {
            JsonValue single when single.TryGetValue<string>(out var type) => [type],
            JsonArray list => [.. list.Select(n => n is JsonValue v && v.TryGetValue<string>(out var type) ? type : null).OfType<string>()],
            _ => [.. JsonKinds],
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

        // Closed parts exclude each other's fields: {id} and {name} in allOf, or shared fields next to anyOf. No object would fit such a schema.
        var closedParts = (schema["properties"] is JsonObject { Count: > 0 } ? 1 : 0)
            + (schema["allOf"] is JsonArray parts ? parts.Count(IsObjectPart) : 0)
            + (new[] { "anyOf", "oneOf" }.Any(key => schema[key] is JsonArray union && union.Any(IsObjectPart)) ? 1 : 0);
        if (closedParts > 1)
        {
            return false;
        }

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

    private static bool IsObjectPart(JsonNode? node) => node is JsonObject part
        && (part["properties"] is JsonObject { Count: > 0 } || part.ContainsKey("$ref")
            || (part["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name == "object"));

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

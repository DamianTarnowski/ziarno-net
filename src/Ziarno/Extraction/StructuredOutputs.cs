using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Ziarno.Extraction;

/// <summary>Shared by structured extraction and generation: checking JSON metadata before the call, and truncation by the limit.</summary>
internal static class StructuredOutputs
{
    /// <summary>
    /// Result type metadata in the JSON options; without it the schema cannot be built and the response cannot be read. Checked before
    /// a paid model call, with a message saying what to set (instead of a System.Text.Json resolver exception from deep inside MEAI).
    /// </summary>
    public static void EnsureTypeInfo<T>(JsonSerializerOptions options, string method)
    {
        try
        {
            _ = options.GetTypeInfo(typeof(T));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            var name = typeof(T).Name;
            var cause = options.TypeInfoResolver is null
                ? "the supplied JsonSerializerOptions have no TypeInfoResolver"
                : $"the TypeInfoResolver of the supplied JsonSerializerOptions ({options.TypeInfoResolver.GetType().Name}) does not know type {name}";
            throw new ArgumentException(
                $"{method}<{name}>: {cause}, so the schema cannot be built and the response cannot be read. Pass options from a source generator "
                + $"context that has [JsonSerializable(typeof({name}))] (for example MyJsonContext.Default.Options), or "
                + $"JsonSerializerOptions with a TypeInfoResolver that knows {name} (in Native AOT only a generator context). The model was not called.",
                "serializerOptions", ex);
        }
    }

    /// <summary>
    /// Reads the result as <see cref="ChatResponse{T}.TryGetResult"/> does, and also from a response that is one ```json code block: models
    /// without an enforced schema often add it despite the instruction.
    /// </summary>
    public static bool TryRead<T>(ChatResponse<T> response, JsonSerializerOptions options, Tools.StructuredUnionOutput? unions, out T? value)
    {
        if (response.TryGetResult(out value))
        {
            return true;
        }

        if (Unfenced(ResultText(response)) is not { } json)
        {
            return false;
        }

        try
        {
            var typeInfo = (unions?.SerializerOptions ?? options).GetTypeInfo(typeof(T));
            if (unions is null && ChatResponseFormat.ForJsonSchema<T>(options).Schema is { } schema && IsWrapped(schema))
            {
                using var document = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowTrailingCommas = options.AllowTrailingCommas, CommentHandling = options.ReadCommentHandling, MaxDepth = options.MaxDepth,
                });
                value = (T?)Unwrapped(document.RootElement).Deserialize(typeInfo);
                return true;
            }

            value = (T?)JsonSerializer.Deserialize(json, typeInfo);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>
    /// The text that <see cref="ChatResponse{T}.TryGetResult"/> reads: only the last message. Earlier ones hold what the model said before
    /// calling a tool, and joined with it the result is no longer JSON.
    /// </summary>
    private static string ResultText(ChatResponse response) => response.Messages is [.., var last] ? last.Text.Trim() : "";

    /// <summary>
    /// Whether MEAI asks for the result, and reads it, wrapped in {"data": …}: when the schema does not say itself that it is an object (an
    /// array, a number). The same condition as in MEAI, because a type may have a „data” field of its own.
    /// </summary>
    private static bool IsWrapped(JsonElement schema) =>
        !(schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("object"));

    private static JsonElement Unwrapped(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) ? data : root;

    /// <summary>The inside of a text that is one code block; null for other texts.</summary>
    private static string? Unfenced(string text) =>
        text.StartsWith("```", StringComparison.Ordinal) && text.IndexOf('\n') is > 0 and var firstLine
        && text.EndsWith("```", StringComparison.Ordinal) && text.Length - 3 > firstLine
            ? text[(firstLine + 1)..^3].Trim()
            : null;

    /// <summary>
    /// Fields where the response does not match the schema although it can be read: a required field that is missing or null while the schema
    /// does not allow null, and a value outside an enumeration of names (System.Text.Json reads any number as an enum). Without this check the
    /// application would get 0 for an amount that the model did not give. Null when everything matches or it cannot be determined.
    /// </summary>
    public static string? Mismatch<T>(ChatResponse response, JsonSerializerOptions options, Tools.StructuredUnionOutput? unions)
    {
        var text = ResultText(response);
        text = Unfenced(text) ?? text;
        if (text is not ['{' or '[' or '/', ..])   // the options of the call may allow a comment before the value
        {
            return null;
        }

        try
        {
            if ((unions?.Format.Schema ?? ChatResponseFormat.ForJsonSchema<T>(options).Schema) is not { } schema)
            {
                return null;
            }

            // Only the first value, as the reader does: text after it must not switch the check off. Nor may a comma that the reader allows.
            var reading = unions?.SerializerOptions ?? options;
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(text), new JsonReaderOptions
            {
                AllowTrailingCommas = reading.AllowTrailingCommas, CommentHandling = reading.ReadCommentHandling, MaxDepth = reading.MaxDepth,
            });
            if (!reader.Read() || reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
            {
                return null;
            }

            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;

            if (unions is null && IsWrapped(schema))
            {
                root = Unwrapped(root);
            }

            var found = new List<string>();
            Compare(root, schema, new Check(schema, options.PropertyNameCaseInsensitive, unions is not null, found), "", 0);
            return found.Count == 0 ? null : string.Join(", ", found);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private const int MaxReported = 10;

    private sealed record Check(JsonElement Root, bool IgnoreCase, bool Unions, List<string> Found)
    {
        /// <summary>The union reader finds the „case” field, and the name in it, without regard to letter case, whatever the options say.</summary>
        public bool IsUnionCase(string name) => Unions && name == Tools.GeneratedAIFunction.UnionCaseProperty;
    }

    private static void Compare(JsonElement value, JsonElement schema, Check check, string path, int depth)
    {
        schema = Resolve(schema, check.Root);
        if (schema.ValueKind != JsonValueKind.Object || depth > 64 || check.Found.Count >= MaxReported)
        {
            return;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            if (!AllowsNull(schema, check.Root, explicitly: false))
            {
                check.Found.Add(path + " is null");
            }

            return;
        }

        if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number && schema.TryGetProperty("enum", out var names)
            && names.ValueKind == JsonValueKind.Array && names.EnumerateArray().All(n => n.ValueKind is JsonValueKind.String or JsonValueKind.Null)
            && (value.ValueKind == JsonValueKind.Number || long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            && !names.EnumerateArray().Any(n => JsonElement.DeepEquals(n, value)))
        {
            check.Found.Add(path + " is not one of the allowed values");
            return;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            if (schema.TryGetProperty("items", out var items))
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    Compare(item, items, check, $"{path}[{(index++).ToString(CultureInfo.InvariantCulture)}]", depth + 1);
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            CompareFields(value, schema, check, path, depth);
        }

        foreach (var keyword in (ReadOnlySpan<string>)["anyOf", "oneOf"])
        {
            // With several alternatives of the same kind it is not known which one the model meant, so only an unambiguous one is compared.
            if (schema.TryGetProperty(keyword, out var alternatives) && alternatives.ValueKind == JsonValueKind.Array)
            {
                var possible = alternatives.EnumerateArray().Select(a => Resolve(a, check.Root)).Where(a => MayDescribe(a, value, check)).Take(2).ToList();
                if (possible is [var only])
                {
                    Compare(value, only, check, path, depth + 1);
                }
            }
        }
    }

    private static void CompareFields(JsonElement value, JsonElement schema, Check check, string path, int depth)
    {
        var prefix = path.Length == 0 ? "" : path + ".";
        var hasProperties = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object;
        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in required.EnumerateArray())
            {
                // A missing field that may be null is read as null, which says the same.
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name && !TryGet(value, name, check, out _)
                    && !(hasProperties && properties.TryGetProperty(name, out var declared) && AllowsNull(Resolve(declared, check.Root), check.Root, explicitly: true)))
                {
                    check.Found.Add(prefix + name + " is missing");
                }
            }
        }

        if (hasProperties)
        {
            foreach (var property in properties.EnumerateObject())
            {
                if (TryGet(value, property.Name, check, out var field))
                {
                    Compare(field, property.Value, check, prefix + property.Name, depth + 1);
                }
            }
        }
        else if (schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in value.EnumerateObject())
            {
                Compare(field.Value, additional, check, prefix + field.Name, depth + 1);
            }
        }
    }

    /// <summary>
    /// The field as the reader sees it: of repeated names the last one wins, also when they differ only in letter case. The „case” of a union is
    /// the first one, because the type is chosen before the rest is read.
    /// </summary>
    private static bool TryGet(JsonElement value, string name, Check check, out JsonElement field)
    {
        if (!check.IgnoreCase && !check.IsUnionCase(name))
        {
            return value.TryGetProperty(name, out field);
        }

        field = default;
        foreach (var property in value.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                field = property.Value;
                if (check.IsUnionCase(name))
                {
                    break;
                }
            }
        }

        return field.ValueKind != JsonValueKind.Undefined;
    }

    /// <summary>Whether a schema allows null; <paramref name="explicitly"/> = only when it says so (a schema without a type allows anything).</summary>
    private static bool AllowsNull(JsonElement schema, JsonElement root, bool explicitly, int hops = 0)
    {
        if (schema.ValueKind != JsonValueKind.Object || hops > 16)
        {
            return !explicitly;
        }

        if (schema.TryGetProperty("type", out var type))
        {
            return Allows(type, "null");
        }

        foreach (var keyword in (ReadOnlySpan<string>)["anyOf", "oneOf"])
        {
            if (schema.TryGetProperty(keyword, out var alternatives) && alternatives.ValueKind == JsonValueKind.Array)
            {
                return alternatives.EnumerateArray().Any(a => AllowsNull(Resolve(a, root), root, explicitly, hops + 1));
            }
        }

        return schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.Null)
            : !explicitly;
    }

    private static bool Allows(JsonElement type, string name) =>
        type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Any(t => t.ValueEquals(name)) : type.ValueKind == JsonValueKind.String && type.ValueEquals(name);

    /// <summary>Whether an alternative may be the one that the value stands for: the same kind of value, and the same constants („case”, a type discriminator).</summary>
    private static bool MayDescribe(JsonElement alternative, JsonElement value, Check check)
    {
        if (alternative.ValueKind != JsonValueKind.Object)
        {
            return alternative.ValueKind != JsonValueKind.False;
        }

        if (alternative.TryGetProperty("type", out var type) && !(value.ValueKind switch
            {
                JsonValueKind.Object => Allows(type, "object"),
                JsonValueKind.Array => Allows(type, "array"),
                JsonValueKind.String => Allows(type, "string"),
                JsonValueKind.Number => Allows(type, "number") || Allows(type, "integer"),
                _ => Allows(type, "boolean"),
            }))
        {
            return false;
        }

        if (value.ValueKind == JsonValueKind.Object && alternative.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
            {
                var declared = Resolve(property.Value, check.Root);
                if (declared.ValueKind == JsonValueKind.Object && TryGet(value, property.Name, check, out var field)
                    && (declared.TryGetProperty("const", out var constant)
                        || (declared.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array && values.GetArrayLength() == 1
                            && (constant = values[0]).ValueKind != JsonValueKind.Undefined))
                    && !JsonElement.DeepEquals(constant, field)
                    && !(check.IsUnionCase(property.Name) && field.ValueKind == JsonValueKind.String && constant.ValueKind == JsonValueKind.String
                        && string.Equals(constant.GetString(), field.GetString(), StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>The target of a local <c>$ref</c> („#/$defs/Line”, „#/properties/items/items”).</summary>
    private static JsonElement Resolve(JsonElement schema, JsonElement root)
    {
        for (var hops = 0; hops < 16 && schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("$ref", out var reference)
            && reference.ValueKind == JsonValueKind.String && reference.GetString() is ['#', ..] pointer; hops++)
        {
            var target = root;
            foreach (var part in pointer.Split('/').Skip(1).Select(p => Uri.UnescapeDataString(p).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)))
            {
                if (!(target.ValueKind == JsonValueKind.Object ? target.TryGetProperty(part, out var next)
                    : target.ValueKind == JsonValueKind.Array & int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                        && index < target.GetArrayLength() && (next = target[index]).ValueKind != JsonValueKind.Undefined))
                {
                    return schema;
                }

                target = next;
            }

            schema = target;
        }

        return schema;
    }

    /// <summary>The response was truncated by the output token limit.</summary>
    public static bool IsTruncated(ChatResponse response) => response.FinishReason == ChatFinishReason.Length;

    /// <summary>Output limit of the call: from chat options, or otherwise from the task route (the model that answered, or the primary one).</summary>
    public static int? OutputLimit(IZiarno ai, string task, ChatOptions? options, string? modelAlias)
    {
        if (options?.MaxOutputTokens is { } explicitLimit)
        {
            return explicitLimit;
        }

        try
        {
            if (!ai.TryRoute(task, out var route))
            {
                return null;
            }

            var model = (modelAlias is null
                ? null
                : route.Candidates.FirstOrDefault(c => string.Equals(c.ModelAlias, modelAlias, StringComparison.OrdinalIgnoreCase)))
                ?? route.Candidates.FirstOrDefault();
            return model?.MaxOutputTokens;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Truncation message: the limit, output and reasoning tokens, and whether there was any text.</summary>
    public static string TruncatedMessage(ChatResponse response, int? limit)
    {
        var usage = response.Usage;
        var text = string.IsNullOrWhiteSpace(response.Text)
            ? "no response text"
            : $"{response.Text.Length.ToString(CultureInfo.InvariantCulture)} characters of the beginning of the JSON";
        var details = string.Join(", ", new[]
        {
            limit is { } l ? $"limit {l.ToString(CultureInfo.InvariantCulture)}" : null,
            usage?.OutputTokenCount is { } o ? $"output {o.ToString(CultureInfo.InvariantCulture)} tokens" : null,
            usage?.ReasoningTokenCount is { } r ? $"including reasoning {r.ToString(CultureInfo.InvariantCulture)}" : null,
            text,
        }.OfType<string>());
        return $"the response was truncated by the output token limit ({details}); raise MaxOutputTokens, because a retry with the same limit does not help";
    }
}

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Ziarno.Tools;

/// <summary>
/// C# 15 unions in tools from the generator. JSON format: an object case is an object with a <c>"case"</c> field (the name of the case type)
/// next to the fields of the case; a simple case (text, number, true/false) and an array are the value itself, recognized by value kind.
/// The helpers do not use union types (these exist only in an application on .NET 11); the generator writes the branching over cases.
/// </summary>
public abstract partial class GeneratedAIFunction
{
    /// <summary>Name of the field with the union case name in the JSON of tools and structured extraction.</summary>
    internal const string UnionCaseProperty = "case";

    /// <summary>
    /// Union argument: selects a case from <paramref name="cases"/> (a description from the generator: <c>o:Name</c> is an object with the "case" field,
    /// <c>a</c> an array, <c>s</c> text, <c>n</c> a number, <c>b</c> true/false; separated by <c>|</c>) and passes its value
    /// (an object without the "case" field) to the reader <paramref name="read"/>. When the "case" field is missing and there is one object case, that case is used.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static T ReadUnion<T>(JsonElement value, string name, string cases, Func<int, JsonElement, string, T> read)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(read);
        var leaves = cases.Split('|');

        // An object sent as JSON text, only when the union has no text case (otherwise "{…}" is an ordinary string).
        if (value.ValueKind == JsonValueKind.String && Single(leaves, 's') < 0 && TryParseText(value, out var parsed)
            && parsed.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            value = parsed;
        }

        int index;
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                index = ObjectCase(value, name, leaves);
                value = WithoutCaseProperty(value);
                break;
            case JsonValueKind.Array:
                index = Single(leaves, 'a');
                break;
            case JsonValueKind.String:
                index = Scalar(leaves, 's');
                break;
            case JsonValueKind.Number:
                index = Scalar(leaves, 'n');
                break;
            case JsonValueKind.True or JsonValueKind.False:
                index = Scalar(leaves, 'b');
                break;
            default:
                throw NullArgument(name);
        }

        return index >= 0
            ? read(index, value, name)
            : throw new ArgumentException($"Argument \"{name}\": value {value.ValueKind} does not match any case ({Describe(leaves)}).", name);
    }

    /// <summary>A union case result for the model: the object gets a "case" field at the start (an existing "Case" of the case is replaced).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static object? UnionCase(string caseName, object? value)
    {
        ArgumentNullException.ThrowIfNull(caseName);
        if (value is not JsonElement { ValueKind: JsonValueKind.Object } element)
        {
            return value;
        }

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString(UnionCaseProperty, caseName);
            foreach (var property in element.EnumerateObject())
            {
                if (!IsCaseProperty(property.Name))
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Complex type with a union inside (a record field, a list item) through <see cref="JsonTypeInfo{T}"/> from the application context. A union without
    /// its own classifier gets <c>UnionCaseClassifier</c> (the "case" field, .NET 11); a union with an application classifier keeps it.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static T ReadJsonWithUnions<T>(JsonElement value, string name, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
#if NET11_0_OR_GREATER
        typeInfo = UnionJson.WithCaseClassifier(typeInfo);
#endif
        return ReadJson(value, name, typeInfo);
    }

    private static int ObjectCase(JsonElement value, string name, string[] leaves)
    {
        string? caseName = null;
        foreach (var property in value.EnumerateObject())
        {
            if (IsCaseProperty(property.Name))
            {
                caseName = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : throw new ArgumentException($"Argument \"{name}\": the \"case\" field must be text, one of: {Describe(leaves)}.", name);
                break;
            }
        }

        if (caseName is null)
        {
            var single = Single(leaves, 'o');
            return single >= 0
                ? single
                : throw new ArgumentException($"Argument \"{name}\": the \"case\" field is missing; pass one of the cases: {Describe(leaves)}.", name);
        }

        for (var i = 0; i < leaves.Length; i++)
        {
            if (leaves[i].Length > 2 && leaves[i][0] == 'o' && string.Equals(leaves[i].AsSpan(2).ToString(), caseName, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        throw new ArgumentException($"Argument \"{name}\": the \"case\" field names none of the cases; allowed: {Describe(leaves)}.", name);
    }

    /// <summary>The only case of the given kind, or -1 (the generator rejects two cases of the same kind: ZTG011).</summary>
    private static int Single(string[] leaves, char kind)
    {
        var found = -1;
        for (var i = 0; i < leaves.Length; i++)
        {
            if (leaves[i].Length > 0 && leaves[i][0] == kind)
            {
                if (found >= 0)
                {
                    return -1;
                }

                found = i;
            }
        }

        return found;
    }

    /// <summary>Simple case: exactly of this kind or, when there is none, the only simple case (e.g. a number sent as text).</summary>
    private static int Scalar(string[] leaves, char kind)
    {
        var exact = Single(leaves, kind);
        if (exact >= 0)
        {
            return exact;
        }

        var found = -1;
        for (var i = 0; i < leaves.Length; i++)
        {
            if (leaves[i].Length > 0 && leaves[i][0] is 's' or 'n' or 'b')
            {
                if (found >= 0)
                {
                    return -1;
                }

                found = i;
            }
        }

        return found;
    }

    private static string Describe(string[] leaves) => string.Join(", ", leaves.Select(l => l[0] switch
    {
        'o' => l.Length > 2 ? l[2..] : "object",
        'a' => "array",
        's' => "text",
        'n' => "number",
        _ => "true/false",
    }));

    private static bool IsCaseProperty(string name) => string.Equals(name, UnionCaseProperty, StringComparison.OrdinalIgnoreCase);

    private static JsonElement WithoutCaseProperty(JsonElement value)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject())
            {
                if (!IsCaseProperty(property.Name))
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

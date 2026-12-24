using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Tools;

/// <summary>
/// Structured response with a C# 15 union in the result type: a schema with a "case" field in object cases, and reading with options
/// that have a case classifier. Types without a union have no plan; <c>ExtractAsync</c> and <c>GenerateAsync</c> then use
/// the MEAI <c>GetResponseAsync&lt;T&gt;</c> path.
/// </summary>
internal sealed class StructuredUnionOutput(ChatResponseFormatJson format, JsonSerializerOptions serializerOptions)
{
    /// <summary>Response format whose schema has a case discriminator.</summary>
    public ChatResponseFormatJson Format { get; } = format;

    /// <summary>Read options: the application's contract, with <c>UnionCaseClassifier</c> for unions that have no classifier of their own.</summary>
    public JsonSerializerOptions SerializerOptions { get; } = serializerOptions;

    /// <summary>A call like the MEAI <c>GetResponseAsync&lt;T&gt;</c> (structured output), but with the schema and reading of this plan.</summary>
    public async Task<ChatResponse<T>> GetResponseAsync<T>(IChatClient client, IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
    {
        options = options?.Clone() ?? new ChatOptions();
        options.ResponseFormat = Format;
        var response = await client.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        return new ChatResponse<T>(response, SerializerOptions);
    }
}

/// <summary>C# 15 unions in Ziarno's System.Text.Json handling, .NET 11 only; .NET 10 has no unions, so there are no plans either.</summary>
internal static class UnionJson
{
    /// <summary>Structured response plan for a type with a union; null means a type without a union (always on .NET 10).</summary>
    public static StructuredUnionOutput? ForStructuredOutput<T>(JsonSerializerOptions serializerOptions)
    {
        ArgumentNullException.ThrowIfNull(serializerOptions);
#if NET11_0_OR_GREATER
        var plans = Plans.GetValue(serializerOptions, static _ => new ConcurrentDictionary<Type, StructuredUnionOutput?>());
        return plans.GetOrAdd(typeof(T), static (_, options) => CreatePlan<T>(options), serializerOptions);
#else
        return null;
#endif
    }

#if NET11_0_OR_GREATER
    private const string Marker = "x-ziarno-union";

    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Derived = new();

    private static readonly ConditionalWeakTable<JsonSerializerOptions, ConcurrentDictionary<Type, StructuredUnionOutput?>> Plans = new();

    /// <summary>
    /// Options in which every union without its own classifier reads the case from the "case" field (<see cref="UnionCaseClassifier"/>);
    /// a union with the application's <c>[JsonUnion(TypeClassifier = …)]</c> keeps it. Without a resolver (reflection options without types) nothing changes.
    /// </summary>
    public static JsonSerializerOptions WithCaseClassifier(JsonSerializerOptions options)
    {
        if (options.TypeInfoResolver is not { } resolver)
        {
            return options;
        }

        return Derived.GetValue(options, source =>
        {
            var copy = new JsonSerializerOptions(source) { TypeInfoResolver = resolver.WithAddedModifier(AddClassifier) };
            copy.MakeReadOnly();
            return copy;
        });
    }

    public static JsonTypeInfo<T> WithCaseClassifier<T>(JsonTypeInfo<T> typeInfo)
    {
        var options = WithCaseClassifier(typeInfo.Options);
        return ReferenceEquals(options, typeInfo.Options) ? typeInfo : (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
    }

    private static void AddClassifier(JsonTypeInfo info)
    {
        if (info.Kind == JsonTypeInfoKind.Union && info.TypeClassifier is null)
        {
            info.TypeClassifier = UnionCaseClassifier.Create([.. info.UnionCases.Select(c => c.CaseType)], info.Options);
        }

        // Strict options refuse unknown fields, and "case" is one for the type of the case: the schema requires it, so reading ignores it.
        if (info.Kind == JsonTypeInfoKind.Object
            && (info.UnmappedMemberHandling ?? info.Options.UnmappedMemberHandling) == JsonUnmappedMemberHandling.Disallow
            && !info.Properties.Any(p => string.Equals(p.Name, GeneratedAIFunction.UnionCaseProperty, StringComparison.OrdinalIgnoreCase)))
        {
            info.Properties.Add(JsonMetadataServices.CreatePropertyInfo(info.Options, new JsonPropertyInfoValues<string>
            {
                IsProperty = true,
                IsPublic = true,
                DeclaringType = info.Type,
                PropertyName = "ZiarnoUnionCase",
                JsonPropertyName = GeneratedAIFunction.UnionCaseProperty,
                PropertyTypeInfo = JsonMetadataServices.CreateValueInfo<string>(info.Options, JsonMetadataServices.StringConverter),
                Setter = static (_, _) => { },
            }));
        }
    }

    private static StructuredUnionOutput? CreatePlan<T>(JsonSerializerOptions serializerOptions)
    {
        // Schema from the application's options (the classifier does not affect it); options with the classifier are created only for types with a union.
        serializerOptions.MakeReadOnly();
        if (CreateSchema(typeof(T), serializerOptions) is not { } schema)
        {
            return null;
        }

        var options = WithCaseClassifier(serializerOptions);

        // Name and description as in ChatResponseFormat.ForJsonSchema<T> (the same as what the MEAI GetResponseAsync<T> sends).
        var baseline = ChatResponseFormat.ForJsonSchema<T>(serializerOptions);
        return new StructuredUnionOutput(ChatResponseFormat.ForJsonSchema(schema, baseline.SchemaName, baseline.SchemaDescription), options);
    }

    /// <summary>
    /// Schema of a type with a union. MEAI produces <c>anyOf</c> of the cases without a discriminator; here an object case gets a "case" field with a constant name
    /// (an <c>enum</c> with one value, which OpenAI/Azure, Anthropic and Gemini accept in strict mode). Null means the type has no union.
    /// A union that cannot be written unambiguously (also in a recursive type or under a root other than an object) causes
    /// <see cref="NotSupportedException"/> with a description, before the model is called.
    /// </summary>
    internal static JsonElement? CreateSchema(Type type, JsonSerializerOptions options)
    {
        var marked = false;
        var create = new AIJsonSchemaCreateOptions
        {
            IncludeSchemaKeyword = true,
            TransformSchemaNode = (context, node) =>
            {
                // A union directly or in Nullable<U> (a "U?" field: STJ then has a Nullable type of kind None, and the schema is the union schema with null).
                var info = context.TypeInfo.Kind == JsonTypeInfoKind.Union ? context.TypeInfo
                    : Nullable.GetUnderlyingType(context.TypeInfo.Type) is { } underlying && options.GetTypeInfo(underlying) is { Kind: JsonTypeInfoKind.Union } inner ? inner
                    : null;
                if (info is not null && node is JsonObject union && union["anyOf"] is JsonArray)
                {
                    marked = true;
                    union[Marker] = Cases(info, options);
                }

                return node;
            },
        };

        var element = AIJsonUtilities.CreateJsonSchema(type, serializerOptions: options, inferenceOptions: create);
        if (!marked || JsonNode.Parse(element.GetRawText()) is not JsonObject root)
        {
            return null;
        }

        if (!IsObjectSchema(root))
        {
            // MEAI wraps a root other than an object in "data" and reads it its own way; a union there could not be read.
            throw new NotSupportedException($"The type {type.Name} with a C# 15 union is not a JSON object (list, array). Wrap it in a record with a field.");
        }

        Apply(root);
        using var document = JsonDocument.Parse(root.ToJsonString());
        return document.RootElement.Clone();
    }

    private static bool IsObjectSchema(JsonObject root) => root["type"] switch
    {
        JsonValue value => value.TryGetValue<string>(out var single) && single == "object",
        JsonArray list => list.Any(t => t is JsonValue v && v.TryGetValue<string>(out var s) && s == "object"),
        _ => false,
    };

    /// <summary>Union cases with their value kinds; two cases that cannot be told apart cause an exception with a description.</summary>
    private static JsonArray Cases(JsonTypeInfo union, JsonSerializerOptions options)
    {
        var cases = new JsonArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<char, Type>();
        foreach (var unionCase in union.UnionCases)
        {
            var kind = UnionCaseClassifier.KindOf(unionCase.CaseType, options);
            var name = UnionCaseClassifier.CaseName(unionCase.CaseType);
            switch (kind)
            {
                case 'd':
                    throw Unsupported(union.Type, $"the case {unionCase.CaseType.Name} is a dictionary, which in JSON is an object without room for the \"case\" field; wrap it in a record");
                case 'o' when options.GetTypeInfo(unionCase.CaseType).PolymorphismOptions is { } polymorphism && IsCase(polymorphism.TypeDiscriminatorPropertyName)
                    && polymorphism.DerivedTypes.Any(d => d.TypeDiscriminator is not null):
                    throw Unsupported(union.Type, $"the discriminator of the case {unionCase.CaseType.Name} has the name of the \"case\" field; change its TypeDiscriminatorPropertyName");
                case 'o' when !names.Add(name):
                    throw Unsupported(union.Type, $"two cases are named '{name}', so the \"case\" field cannot tell them apart");
                case 's' or 'n' or 'b' or 'a' or 'e':
                    // An enum (string or number) yields to a string case and a number case; it collides only with another enum.
                    if (!values.TryAdd(kind, unionCase.CaseType))
                    {
                        throw Unsupported(union.Type, $"the cases {values[kind].Name} and {unionCase.CaseType.Name} have the same JSON value kind and cannot be told apart; wrap one of them in a record");
                    }

                    break;
            }

            cases.AddNode(new JsonObject { ["name"] = name, ["kind"] = kind.ToString() });
        }

        return cases;
    }

    private static NotSupportedException Unsupported(Type union, string reason) =>
        new($"Union {union.Name}: {reason}. Use a DTO (a record with fields) at the structured output boundary.");

    /// <summary>Adds the discriminator to every union marked while the schema was built (children first, so nested unions are already done).</summary>
    private static void Apply(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj.ToList())
                {
                    if (key is not ("enum" or "const" or "default" or "examples" or "required" or Marker))
                    {
                        Apply(child);
                    }
                }

                if (obj[Marker] is JsonArray cases)
                {
                    Rewrite(obj, cases);
                }

                break;
            case JsonArray array:
                foreach (var item in array.ToList())
                {
                    Apply(item);
                }

                break;
        }
    }

    private static void Rewrite(JsonObject union, JsonArray cases)
    {
        union.Remove(Marker);
        var nullBranch = false;
        if (union["anyOf"] is JsonArray withNull && withNull.Count == cases.Count + 1 && withNull[^1] is JsonObject last
            && last.Count == 1 && last["type"] is JsonValue lastType && lastType.TryGetValue<string>(out var lastName) && lastName == "null")
        {
            withNull.RemoveAt(withNull.Count - 1);   // a nullable union, as a null case at the end of the list
            nullBranch = true;
        }

        if (union["anyOf"] is not JsonArray alternatives || alternatives.Count != cases.Count)
        {
            throw new NotSupportedException("The union schema from MEAI does not have a separate \"anyOf\" branch for each case. Use a DTO at the structured output boundary.");
        }

        var nullable = nullBranch || union["type"] switch
        {
            JsonValue value => value.TryGetValue<string>(out var single) && single == "null",
            JsonArray list => list.Any(t => t is JsonValue v && v.TryGetValue<string>(out var s) && s == "null"),
            _ => false,
        };
        union.Remove("type");
        for (var i = 0; i < alternatives.Count; i++)
        {
            if (alternatives[i] is JsonObject reference && reference.ContainsKey("$ref"))
            {
                // A reference instead of a case means a recursive type (a union inside its own case); the discriminator cannot be added at every level.
                throw new NotSupportedException("C# 15 union in a recursive type (a case as a $ref reference). Use a DTO at the structured output boundary.");
            }

            if (cases[i]?["kind"]?.GetValue<string>() == "o" && alternatives[i] is JsonObject branch)
            {
                Discriminate(branch, cases[i]!["name"]!.GetValue<string>());
            }
        }

        if (nullable)
        {
            alternatives.AddNode(new JsonObject { ["type"] = "null" });
        }
    }

    /// <summary>Object case: <c>"case": {"type": "string", "enum": ["Name"]}</c> at the start of the fields and in the required list.</summary>
    private static void Discriminate(JsonObject branch, string name)
    {
        var entries = branch.ToList();
        branch.Clear();
        var properties = new JsonObject
        {
            [GeneratedAIFunction.UnionCaseProperty] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray((JsonNode)name) },
        };
        var required = new JsonArray((JsonNode)GeneratedAIFunction.UnionCaseProperty);
        branch["type"] = "object";
        foreach (var (key, value) in entries)
        {
            switch (key)
            {
                case "type":
                    break;
                case "properties" when value is JsonObject existing:
                    foreach (var (property, schema) in existing.ToList())
                    {
                        existing.Remove(property);
                        if (!IsCase(property))
                        {
                            properties[property] = schema;
                        }
                    }

                    break;
                case "required" when value is JsonArray names:
                    foreach (var item in names)
                    {
                        if (!(item is JsonValue text && text.TryGetValue<string>(out var s) && IsCase(s)))
                        {
                            required.AddNode(item?.DeepClone());
                        }
                    }

                    break;
                default:
                    branch[key] = value;
                    break;
            }
        }

        branch["properties"] = properties;
        branch["required"] = required;
    }

    private static bool IsCase(string name) => string.Equals(name, GeneratedAIFunction.UnionCaseProperty, StringComparison.OrdinalIgnoreCase);
#endif
}

using Microsoft.CodeAnalysis;

namespace Ziarno.Generators;

/// <summary>Property naming policy from the context's <c>[JsonSourceGenerationOptions]</c> (values as in <c>JsonKnownNamingPolicy</c>).</summary>
internal enum NamingPolicy
{
    None = 0,
    CamelCase = 1,
    SnakeCaseLower = 2,
    SnakeCaseUpper = 3,
    KebabCaseLower = 4,
    KebabCaseUpper = 5,
    PascalCase = 6,
}

/// <summary>
/// The application's <c>JsonSerializerContext</c> as seen from its attributes: the list of <c>[JsonSerializable]</c> types, the naming
/// policy and enumerations as text. The generator does not see code produced by the JSON generator (generators do not compose), but the
/// attributes are written by hand, so a type missing from the context is reported at compile time.
/// </summary>
internal sealed class JsonContextInfo
{
    private readonly HashSet<ITypeSymbol> _types = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _stringEnums = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _converted = new(SymbolEqualityComparer.Default);
    private bool _allEnumsAsStrings;

    private JsonContextInfo(INamedTypeSymbol symbol) => Symbol = symbol;

    public INamedTypeSymbol Symbol { get; }

    public string Display => Symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    public NamingPolicy Naming { get; private set; }

    /// <summary>The context adds to the object or collection that a property already holds (<c>PreferredObjectCreationHandling = Populate</c>).</summary>
    public bool PopulatesProperties { get; private set; }

    /// <summary><c>IgnoreReadOnlyProperties</c>: the setting above does not reach properties without a setter.</summary>
    public bool IgnoresReadOnlyProperties { get; private set; }

    /// <summary><c>IgnoreReadOnlyFields</c>: the same for read-only fields.</summary>
    public bool IgnoresReadOnlyFields { get; private set; }

    /// <summary><c>IncludeFields</c>: public fields are read without <c>[JsonInclude]</c>.</summary>
    public bool IncludesFields { get; private set; }

    /// <summary><c>InferClosedTypePolymorphism</c>: the JSON generator finds the derived types of closed classes and names them itself.</summary>
    public bool InfersDerivedTypes { get; private set; }

    /// <summary><c>TypeClassifiers</c>: code of the application chooses derived types.</summary>
    public bool HasTypeClassifiers { get; private set; }

    /// <summary>The context reads the enumeration by name: a setting for all of them, or a <c>JsonStringEnumConverter&lt;TEnum&gt;</c> for this one.</summary>
    public bool ReadsAsString(ITypeSymbol enumType) => _allEnumsAsStrings || _stringEnums.Contains(enumType);

    /// <summary>The context has the application's own converter for the type.</summary>
    public bool HasConverter(ITypeSymbol type) => _converted.Contains(type);

    public bool Contains(ITypeSymbol type) => _types.Contains(type);

    public static bool IsContext(INamedTypeSymbol symbol)
    {
        for (var type = symbol.BaseType; type is not null; type = type.BaseType)
        {
            if (type.ToDisplayString() == "System.Text.Json.Serialization.JsonSerializerContext")
            {
                return true;
            }
        }

        return false;
    }

    public static JsonContextInfo From(INamedTypeSymbol symbol)
    {
        var info = new JsonContextInfo(symbol);
        foreach (var attribute in symbol.GetAttributes())
        {
            switch (attribute.AttributeClass?.ToDisplayString())
            {
                case "System.Text.Json.Serialization.JsonSerializableAttribute":
                    if (attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is ITypeSymbol type)
                    {
                        info._types.Add(type);
                    }

                    break;
                case "System.Text.Json.Serialization.JsonSourceGenerationOptionsAttribute":
                    if (attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is int defaults && defaults == 1)
                    {
                        info.Naming = NamingPolicy.CamelCase;   // JsonSerializerDefaults.Web
                    }

                    foreach (var named in attribute.NamedArguments)
                    {
                        if (named.Key == "PropertyNamingPolicy" && named.Value.Value is int policy)
                        {
                            info.Naming = (NamingPolicy)policy;
                        }
                        else if (named.Key == "UseStringEnumConverter" && named.Value.Value is bool flag)
                        {
                            info._allEnumsAsStrings |= flag;
                        }
                        else if (named.Key == "PreferredObjectCreationHandling")
                        {
                            info.PopulatesProperties = named.Value.Value is 1;   // JsonObjectCreationHandling.Populate
                        }
                        else if (named.Key == "IgnoreReadOnlyProperties")
                        {
                            info.IgnoresReadOnlyProperties = named.Value.Value is true;
                        }
                        else if (named.Key == "IgnoreReadOnlyFields")
                        {
                            info.IgnoresReadOnlyFields = named.Value.Value is true;
                        }
                        else if (named.Key == "IncludeFields")
                        {
                            info.IncludesFields = named.Value.Value is true;
                        }
                        else if (named.Key == "InferClosedTypePolymorphism")
                        {
                            info.InfersDerivedTypes = named.Value.Value is true;
                        }
                        else if (named.Key == "TypeClassifiers")
                        {
                            info.HasTypeClassifiers = !named.Value.IsNull && named.Value.Values.Length > 0;
                        }
                        else if (named.Key == "Converters" && !named.Value.IsNull)
                        {
                            foreach (var converter in named.Value.Values.Select(v => v.Value).OfType<INamedTypeSymbol>())
                            {
                                info.AddConverter(converter);
                            }
                        }
                    }

                    break;
            }
        }

        return info;
    }

    private void AddConverter(INamedTypeSymbol converter)
    {
        if (IsStringEnumConverter(converter))
        {
            if (converter.IsGenericType)
            {
                _stringEnums.Add(converter.TypeArguments[0]);
            }
            else
            {
                _allEnumsAsStrings = true;
            }

            return;
        }

        for (var type = converter.BaseType; type is not null; type = type.BaseType)
        {
            // A class derived from JsonStringEnumConverter<TEnum> usually passes a naming policy, which the generator cannot read from its code.
            if (type.OriginalDefinition.ToDisplayString() is "System.Text.Json.Serialization.JsonConverter<T>"
                or "System.Text.Json.Serialization.JsonStringEnumConverter<TEnum>")
            {
                _converted.Add(type.TypeArguments[0]);
                return;
            }
        }
    }

    public static bool IsStringEnumConverter(ITypeSymbol converter) =>
        converter.OriginalDefinition.ToDisplayString() is "System.Text.Json.Serialization.JsonStringEnumConverter"
            or "System.Text.Json.Serialization.JsonStringEnumConverter<TEnum>";

    /// <summary>Property name after applying the policy, with the same algorithm as <c>JsonNamingPolicy</c> in System.Text.Json.</summary>
    public string ConvertName(string name) => ConvertName(name, Naming);

    public static string ConvertName(string name, NamingPolicy naming) => naming switch
    {
        NamingPolicy.CamelCase => CamelCase(name),
        NamingPolicy.SnakeCaseLower => Separated(name, '_', lowercase: true),
        NamingPolicy.SnakeCaseUpper => Separated(name, '_', lowercase: false),
        NamingPolicy.KebabCaseLower => Separated(name, '-', lowercase: true),
        NamingPolicy.KebabCaseUpper => Separated(name, '-', lowercase: false),
        NamingPolicy.PascalCase => PascalCase(name),
        _ => name,
    };

    /// <summary>The words are found as in <see cref="Separated"/>; each starts with a capital letter and nothing is put between them.</summary>
    internal static string PascalCase(string name)
    {
        var result = new System.Text.StringBuilder(name.Length);
        var state = 0;   // as in Separated
        for (var i = 0; i < name.Length; i++)
        {
            var current = name[i];
            switch (char.GetUnicodeCategory(current))
            {
                case System.Globalization.UnicodeCategory.UppercaseLetter:
                    var starts = state != 1 || (i + 1 < name.Length && char.IsLower(name[i + 1]));
                    result.Append(starts ? current : char.ToLowerInvariant(current));
                    state = 1;
                    break;
                case System.Globalization.UnicodeCategory.LowercaseLetter:
                case System.Globalization.UnicodeCategory.DecimalDigitNumber:
                    result.Append(state is 0 or 3 ? char.ToUpperInvariant(current) : current);
                    state = 2;
                    break;
                case System.Globalization.UnicodeCategory.SpaceSeparator:
                    if (state != 0)
                    {
                        state = 3;
                    }

                    break;
                default:
                    result.Append(current);
                    state = 0;
                    break;
            }
        }

        return result.ToString();
    }

    internal static string CamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
        {
            return name;
        }

        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
            {
                break;
            }

            var hasNext = i + 1 < chars.Length;
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                if (chars[i + 1] == ' ')
                {
                    chars[i] = char.ToLowerInvariant(chars[i]);
                }

                break;
            }

            chars[i] = char.ToLowerInvariant(chars[i]);
        }

        return new string(chars);
    }

    internal static string Separated(string name, char separator, bool lowercase)
    {
        var result = new System.Text.StringBuilder(name.Length + 4);
        var state = 0;   // 0: start, 1: upper-case letter, 2: lower-case letter or digit, 3: space
        for (var i = 0; i < name.Length; i++)
        {
            var current = name[i];
            switch (char.GetUnicodeCategory(current))
            {
                case System.Globalization.UnicodeCategory.UppercaseLetter:
                    if (state is 2 or 3)
                    {
                        result.Append(separator);
                    }
                    else if (state == 1 && i + 1 < name.Length && char.IsLower(name[i + 1]))
                    {
                        result.Append(separator);   // "XMLReader" → "xml_reader"
                    }

                    result.Append(lowercase ? char.ToLowerInvariant(current) : current);
                    state = 1;
                    break;
                case System.Globalization.UnicodeCategory.LowercaseLetter:
                case System.Globalization.UnicodeCategory.DecimalDigitNumber:
                    if (state == 3)
                    {
                        result.Append(separator);
                    }

                    result.Append(!lowercase && char.IsLower(current) ? char.ToUpperInvariant(current) : current);
                    state = 2;
                    break;
                case System.Globalization.UnicodeCategory.SpaceSeparator:
                    if (state != 0)
                    {
                        state = 3;
                    }

                    break;
                default:
                    result.Append(current);
                    state = 0;
                    break;
            }
        }

        return result.ToString();
    }
}

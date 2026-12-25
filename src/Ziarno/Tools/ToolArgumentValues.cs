using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;

namespace Ziarno.Tools;

/// <summary>
/// Numbers that System.Text.Json reads without an error although they are not the value the model wrote: a number without a member becomes an
/// undefined enum value, and a number too large for its floating-point type becomes infinity. For functions whose method is known
/// (<c>AIFunctionFactory</c>); a <see cref="GeneratedAIFunction"/> checks the same in its own readers. The arguments are compared with the
/// JSON contracts of the function's options, so converters and constructors of the application do not run, and what its converter reads is not judged.
/// </summary>
internal static class ToolArgumentValues
{
    /// <summary>The first such value: its position and whether it is an enum; null when there is none.</summary>
    public static (string Path, bool IsEnum)? Find(AIFunctionDeclaration declaration, IDictionary<string, object?> arguments)
    {
        if (declaration is not AIFunction { UnderlyingMethod: { } method, JsonSchema.ValueKind: JsonValueKind.Object } function
            || !function.JsonSchema.TryGetProperty("properties", out var declared) || declared.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var parameter in method.GetParameters())
        {
            var name = parameter.GetCustomAttribute<AIParameterNameAttribute>()?.Name ?? parameter.Name;
            if (name is not null && declared.TryGetProperty(name, out _) && arguments.TryGetValue(name, out var value)
                && !parameter.ParameterType.IsInstanceOfType(value) && Element(value, function.JsonSerializerOptions) is { } element
                && function.JsonSerializerOptions.TryGetTypeInfo(parameter.ParameterType, out var type)
                && Find(ParsedText(element, type), type, name) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Check JSON numbers against the parameter contract used by AIFunctionFactory. Leave custom converters
    /// and non-JSON arguments to the function, so no application converter runs twice.
    /// </summary>
    internal static bool HasUnreadableNumber(AIFunction function, IDictionary<string, object?>? arguments)
    {
        if (arguments is not { Count: > 0 } || function.UnderlyingMethod is not { } method
            || function.JsonSchema is not { ValueKind: JsonValueKind.Object } schema
            || !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return false;

        foreach (var parameter in method.GetParameters())
        {
            var name = parameter.GetCustomAttribute<AIParameterNameAttribute>()?.Name ?? parameter.Name;
            if (name is null || !properties.TryGetProperty(name, out _) || !arguments.TryGetValue(name, out var value)
                || value is not JsonElement element)
                continue;

            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            if (type.IsEnum || Type.GetTypeCode(type) is not (TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16
                or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double or TypeCode.Decimal))
                continue;

            var options = function.JsonSerializerOptions;
            if (!options.TryGetTypeInfo(parameter.ParameterType, out var contract) || !IsStandard(contract.Converter.GetType())
                || (type != parameter.ParameterType && (!options.TryGetTypeInfo(type, out var inner) || !IsStandard(inner.Converter.GetType()))))
                continue;

            try { _ = element.Deserialize(contract); }
            catch (JsonException) { return true; }
        }

        return false;
    }

    private static JsonElement? Element(object? value, JsonSerializerOptions options) => value switch
    {
        null => null,
        JsonElement element => element,
        JsonDocument document => document.RootElement,
        JsonNode node => JsonElement.Parse(node.ToJsonString()),
        string or int or long or short or byte or sbyte or uint or ulong or ushort or double or float or decimal
            when options.TryGetTypeInfo(value.GetType(), out var type) => SerializeNumberOrText(value, type),
        _ => null,
    };

    private static JsonElement? SerializeNumberOrText(object value, JsonTypeInfo type) =>
        value is double.NaN or double.PositiveInfinity or double.NegativeInfinity or float.NaN or float.PositiveInfinity or float.NegativeInfinity
            ? null
            : JsonSerializer.SerializeToElement(value, type);

    /// <summary>An object or an array sent as JSON text, which the binder reads too.</summary>
    private static JsonElement ParsedText(JsonElement value, JsonTypeInfo type)
    {
        if (type.Kind != JsonTypeInfoKind.None && value.ValueKind == JsonValueKind.String && value.GetString()!.TrimStart() is ['{' or '[', ..] text)
        {
            try
            {
                return JsonElement.Parse(text);
            }
            catch (JsonException)
            {
            }
        }

        return value;
    }

    private static (string Path, bool IsEnum)? Find(JsonElement value, JsonTypeInfo type, string path, bool namedEnum = false)
    {
        var options = type.Options;
        if (Nullable.GetUnderlyingType(type.Type) is { } underlying)
        {
            return options.TryGetTypeInfo(underlying, out var inner) ? Find(value, inner, path, namedEnum) : null;
        }

        if (value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
        {
            return IsWrong(value, type, namedEnum) ? (path, type.Type.IsEnum) : null;
        }

        if (!IsStandard(type.Converter.GetType()))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            if (type.Kind == JsonTypeInfoKind.Enumerable && type.ElementType is { } item && options.TryGetTypeInfo(item, out var itemType))
            {
                var index = 0;
                foreach (var element in value.EnumerateArray())
                {
                    if (Find(element, itemType, $"{path}[{index++}]") is { } found)
                    {
                        return found;
                    }
                }
            }

            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (type.Kind == JsonTypeInfoKind.Dictionary)
        {
            var keyType = type.KeyType is { } key && options.TryGetTypeInfo(key, out var keyInfo) ? keyInfo : null;
            var valueType = type.ElementType is { } element && options.TryGetTypeInfo(element, out var valueInfo) ? valueInfo : null;
            foreach (var entry in value.EnumerateObject())
            {
                // Keys are read by name also when the values of the enum are numbers.
                if (keyType is not null && IsStandard(keyType.Converter.GetType())
                    && IsWrong(JsonElement.Parse($"\"{JsonEncodedText.Encode(entry.Name)}\""), keyType, namedEnum: true))
                {
                    return (path, keyType.Type.IsEnum);
                }

                if (valueType is not null && Find(entry.Value, valueType, $"{path}.{entry.Name}") is { } found)
                {
                    return found;
                }
            }
        }
        else if (type.Kind == JsonTypeInfoKind.Object)
        {
            if (DerivedType(value, type) is not { } selected)
            {
                return ($"{path}.{type.PolymorphismOptions!.TypeDiscriminatorPropertyName}", IsEnum: true);
            }

            type = selected;
            foreach (var field in value.EnumerateObject())
            {
                var property = type.Properties.FirstOrDefault(p => string.Equals(p.Name, field.Name,
                    options.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                if (property is { IsExtensionData: false } && (property.Set is not null || property.AssociatedParameter is not null || IsPopulated(property, type))
                    && HasStandardConverter(property, out var enumByName) && options.TryGetTypeInfo(property.PropertyType, out var propertyType)
                    && Find(field.Value, propertyType, $"{path}.{property.Name}", enumByName) is { } found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    /// <summary>The property has no setter, but the serializer adds to the object or collection that it holds (<see cref="JsonObjectCreationHandling.Populate"/>).</summary>
    private static bool IsPopulated(JsonPropertyInfo property, JsonTypeInfo owner)
    {
        var type = property.PropertyType;
        if (property.Get is null || type.IsValueType || type.IsArray || type.Namespace == "System.Collections.Immutable"
            || (type.IsInterface && (type.Name.StartsWith("IEnumerable", StringComparison.Ordinal) || type.Name.StartsWith("IAsyncEnumerable", StringComparison.Ordinal)
                || type.Name.StartsWith("IReadOnly", StringComparison.Ordinal))))
        {
            return false;
        }

        // The setting of the options does not apply to a type created by a constructor with parameters.
        return (property.ObjectCreationHandling ?? (owner.Options.IgnoreReadOnlyProperties ? JsonObjectCreationHandling.Replace
            : owner.PreferredPropertyObjectCreationHandling
                ?? (owner.Properties.Any(p => p.AssociatedParameter is not null) ? JsonObjectCreationHandling.Replace : owner.Options.PreferredObjectCreationHandling)))
            == JsonObjectCreationHandling.Populate;
    }

    /// <summary>The derived type selected by the discriminator, or the declared type; null when the discriminator is neither text nor an integer.</summary>
    private static JsonTypeInfo? DerivedType(JsonElement value, JsonTypeInfo type)
    {
        if (type.PolymorphismOptions is not { } polymorphism || polymorphism.DerivedTypes.All(d => d.TypeDiscriminator is null)
            || !value.TryGetProperty(polymorphism.TypeDiscriminatorPropertyName, out var discriminator))
        {
            return type;
        }

        object? name = discriminator.ValueKind == JsonValueKind.String ? discriminator.GetString()
            : discriminator.ValueKind == JsonValueKind.Number && discriminator.TryGetInt32(out var number) ? number : null;
        if (name is null)
        {
            return null;
        }

        var derived = polymorphism.DerivedTypes.FirstOrDefault(d => Equals(d.TypeDiscriminator, name)).DerivedType;
        return derived is not null && type.Options.TryGetTypeInfo(derived, out var info) ? info : type;
    }

    private static bool IsWrong(JsonElement value, JsonTypeInfo type, bool namedEnum)
    {
        if (!namedEnum && !IsStandard(type.Converter.GetType()))
        {
            return false;
        }

        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        if (!type.Type.IsEnum)
        {
            return (type.Type == typeof(float) && GeneratedAIFunction.IsInfinity(text, "float"))
                || (type.Type == typeof(double) && GeneratedAIFunction.IsInfinity(text, "double"))
                || (type.Type == typeof(Half) && GeneratedAIFunction.IsInfinity(text, "Half"));
        }

        // Names of the enum, also those with digits, and the settings of the converter are known to the serializer.
        object? member = null;
        try
        {
            member = !namedEnum && value.Deserialize(type) is { } read ? read
                : (value.ValueKind == JsonValueKind.Number || !HasJsonName(type.Type, text)) && Enum.TryParse(type.Type, text, ignoreCase: true, out var parsed) ? parsed
                : null;
        }
        catch (JsonException)
        {
            // Not a value of this enum; the binder reports it.
        }

        // ToString gives a number when the value has no member and is no combination of flags. No flags at all is a combination too.
        return member is not null && IsNumber(member.ToString()!)
            && !(type.Type.IsDefined(typeof(FlagsAttribute), inherit: false) && Convert.ToDecimal(member, CultureInfo.InvariantCulture) == 0);
    }

    // The sign of a number depends on the culture (U+2212, an invisible mark), a name always starts with a letter or an underscore.
    private static bool IsNumber(string text) => text.AsSpan().TrimStart() is [var first, ..] && !char.IsLetter(first) && first != '_';

    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Trimming keeps the fields of an enum that is in use.")]
    private static bool HasJsonName(Type type, string text) => type.GetFields(BindingFlags.Public | BindingFlags.Static)
        .Any(f => string.Equals(f.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name, text.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The property has no converter of its own, or the standard one that reads an enum by name.</summary>
    private static bool HasStandardConverter(JsonPropertyInfo property, out bool enumByName)
    {
        enumByName = property.AttributeProvider?.GetCustomAttributes(typeof(JsonConverterAttribute), inherit: false)
            is [JsonConverterAttribute { ConverterType: { } converter }, ..] && IsStandard(converter)
            && (Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType).IsEnum;
        return enumByName || property.CustomConverter is null;
    }

    private static bool IsStandard(Type converter) => converter.Assembly == typeof(JsonSerializer).Assembly;
}

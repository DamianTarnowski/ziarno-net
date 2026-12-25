using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Ziarno.Tools;

/// <summary>
/// A method exposed as a tool for the model, with code generated at compile time by the <c>Ziarno.Generators</c> package: the JSON
/// schema as constant text, arguments read through <see cref="System.Text.Json"/> without reflection, the method called directly, also
/// in a Native AOT application. The description of the tool and its parameters comes from <see cref="DescriptionAttribute"/> on the method and parameters.
/// <para>A class with such methods must be <c>partial</c>; the generator adds <c>{Method}Tool()</c> (one tool)
/// and <c>ZiarnoTools()</c> (all tools declared in this class, without those of a base class), static for static methods. Each tool
/// method needs its own name, because the name of <c>{Method}Tool()</c> comes from it. A <see cref="ToolContext"/> parameter receives the context
/// from <see cref="Toolbox.For"/> and does not go into the schema; <see cref="CancellationToken"/>, <see cref="AIFunctionArguments"/>
/// and <see cref="IServiceProvider"/> are outside the schema too. The tool of a base class calls the override of a virtual method: an
/// override without this attribute must keep to the <see cref="Writes"/> and <see cref="Trusted"/> of the overridden tool method, and one
/// with the attribute must repeat them (otherwise a compile error, ZTG016). Records, classes and collections of complex types are read by
/// <see cref="JsonContext"/> (or <see cref="ZiarnoToolJsonAttribute"/> on the class). The type must have
/// <c>[JsonSerializable(typeof(T))]</c> there; otherwise there is a compile error rather than a run-time exception.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ZiarnoToolAttribute(string? name = null) : Attribute
{
    /// <summary>Tool name for the model (letters, digits, <c>_</c>, <c>-</c>, up to 64 characters); by default the method name without <c>Async</c>.</summary>
    public string? Name { get; } = name;

    /// <summary>Description for the model when the method has no <see cref="DescriptionAttribute"/> (which takes precedence).</summary>
    public string? Description { get; set; }

    /// <summary>A writing tool: <see cref="Toolbox.Add(GeneratedAIFunction)"/> registers it like <see cref="Toolbox.Write"/>.</summary>
    public bool Writes { get; set; }

    /// <summary>The result comes only from application data (no third-party content), like <c>trusted: true</c> in <see cref="Toolbox.Read"/>.</summary>
    public bool Trusted { get; set; }

    /// <summary>The application's <c>JsonSerializerContext</c> for the complex types of this method (takes precedence over the class).</summary>
    public Type? JsonContext { get; set; }
}

/// <summary><c>JsonSerializerContext</c> for the complex types of all <see cref="ZiarnoToolAttribute"/> tools of this class.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class ZiarnoToolJsonAttribute(Type context) : Attribute
{
    /// <summary>Context type (a class derived from <c>JsonSerializerContext</c>).</summary>
    public Type Context { get; } = context;
}

/// <summary>
/// Base of tools generated from <see cref="ZiarnoToolAttribute"/>. It is an ordinary <see cref="AIFunction"/> and works with
/// <see cref="Toolbox"/> (write modes, audit, data guard), the tool loop and argument checks against the schema in
/// the same way as a tool from <c>AIFunctionFactory</c>. The protected methods read arguments and write the result for generator code, without
/// reflection and without reflection-based JSON options (safe in Native AOT).
/// </summary>
public abstract partial class GeneratedAIFunction : AIFunction
{
    private static readonly JsonElement NullElement = JsonDocument.Parse("null").RootElement.Clone();

    /// <summary>Constructor for generator code.</summary>
    protected GeneratedAIFunction(string name, string description, JsonElement schema, bool writes, bool trusted)
    {
        Name = name;
        Description = description;
        JsonSchema = schema;
        Writes = writes;
        Trusted = trusted;
    }

    /// <inheritdoc />
    public sealed override string Name { get; }

    /// <inheritdoc />
    public sealed override string Description { get; }

    /// <inheritdoc />
    public sealed override JsonElement JsonSchema { get; }

    /// <summary>A writing tool (<see cref="ZiarnoToolAttribute.Writes"/>).</summary>
    public bool Writes { get; }

    /// <summary>A result from application data (<see cref="ZiarnoToolAttribute.Trusted"/>).</summary>
    public bool Trusted { get; }

    /// <summary>Schema from text generated at compile time (once per tool type).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static JsonElement ParseSchema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// The argument as a <see cref="JsonElement"/>; false when the argument is missing. Ziarno providers pass JSON elements, while an application
    /// calling the tool directly may also pass text, numbers or a <see cref="JsonNode"/>. Text stays text (reading a number or a complex type
    /// from text is done in the read methods).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static bool TryGetArgument(AIFunctionArguments arguments, string name, out JsonElement value)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (!arguments.TryGetValue(name, out var raw))
        {
            value = default;
            return false;
        }

        value = raw switch
        {
            null => NullElement,
            JsonElement element => element,
            JsonDocument document => document.RootElement,
            JsonNode node => Parse(node.ToJsonString()),
            _ => Write(raw, name),
        };
        return true;
    }

    /// <summary>A required argument is missing.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static ArgumentException MissingArgument(string tool, string name) =>
        new($"Tool {tool}: required argument \"{name}\" is missing.", name);

    /// <summary>Call context from <see cref="Toolbox.For"/> (tenant, user, mode); never from the model.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static ToolContext GetToolContext(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(ToolContext.Key, out var value) == true && value is ToolContext context
            ? context
            : throw new InvalidOperationException("The tool was called without a context; give the model the tools from Toolbox.For(...).");

    /// <summary>Call context or null (a <c>ToolContext?</c> parameter: the tool also works without <see cref="Toolbox"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static ToolContext? FindToolContext(AIFunctionArguments arguments) =>
        arguments.Context?.TryGetValue(ToolContext.Key, out var value) == true ? value as ToolContext : null;

    /// <summary>Services from the tool loop (<see cref="AIFunctionArguments.Services"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static IServiceProvider GetServices(AIFunctionArguments arguments, string tool) =>
        arguments.Services ?? throw new InvalidOperationException(
            $"Tool {tool} needs an IServiceProvider, but the call has none; build the chat client with services (Build(serviceProvider)).");

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static string ReadString(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => throw Invalid(name, "text", value),
    };

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static bool ReadBoolean(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String when bool.TryParse(value.GetString(), out var flag) => flag,
        _ => throw Invalid(name, "true/false", value),
    };

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static long ReadInt64(JsonElement value, string name, long min, long max)
    {
        var number = TryInt64(value) ?? throw Invalid(name, "an integer", value);
        return number >= min && number <= max ? number : throw new ArgumentOutOfRangeException(name, $"Argument \"{name}\" is outside the range {min}–{max}.");
    }

    private static long? TryInt64(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.TryGetInt64(out var number) || long.TryParse(IntegerText(value.GetRawText()), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)
                ? number
                : null;
        }

        return value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// Digits of a JSON number that has a fraction or an exponent ("5.0", "9.007e15") when its value is an integer of up to 20 digits, otherwise null.
    /// On the text, because double and decimal round, and a neighbouring identifier would reach the method without an error.
    /// </summary>
    private static string? IntegerText(string json)
    {
        var sign = json.StartsWith('-') ? "-" : "";
        var number = json.AsSpan(sign.Length);
        var exponent = 0L;
        var mark = number.IndexOfAny('e', 'E');
        if (mark >= 0 && !long.TryParse(number[(mark + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
        {
            return null;
        }

        var mantissa = (mark >= 0 ? number[..mark] : number).ToString();
        var point = mantissa.IndexOf('.', StringComparison.Ordinal);
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal).TrimStart('0');
        if (digits.Length == 0)
        {
            return "0";
        }

        var significant = digits.TrimEnd('0');
        var zeros = (Int128)exponent - (point < 0 ? 0 : mantissa.Length - point - 1) + (digits.Length - significant.Length);
        return zeros >= 0 && significant.Length + zeros <= 20 ? sign + significant + new string('0', (int)zeros) : null;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static ulong ReadUInt64(JsonElement value, string name, ulong max)
    {
        var number = TryUInt64(value) ?? throw Invalid(name, "a non-negative integer", value);
        return number <= max ? number : throw new ArgumentOutOfRangeException(name, $"Argument \"{name}\" is outside the range 0–{max}.");
    }

    private static ulong? TryUInt64(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.TryGetUInt64(out var number) || ulong.TryParse(IntegerText(value.GetRawText()), NumberStyles.None, CultureInfo.InvariantCulture, out number)
                ? number
                : null;
        }

        return value.ValueKind == JsonValueKind.String
            && ulong.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static double ReadDouble(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? number
        : value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            && double.IsFinite(number) ? number   // "NaN"/"Infinity" as text, or a JSON overflow, is outside the "number" schema
        : throw Invalid(name, "a number", value);

    // No thousands separator: in the invariant culture it is a comma, so "12,50" written with a decimal comma would become 1250.
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static decimal ReadDecimal(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number
        : value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) ? number
        : throw Invalid(name, "a number", value);

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static Guid ReadGuid(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var guid) ? guid : throw Invalid(name, "a GUID identifier", value);

    /// <summary>
    /// The text starts with a full date, year first. The .NET parser accepts more: it reads "05.12.2026" the American way (12 May), and
    /// a time alone as today's date. Such an argument must be an error for the model to correct, not a different date.
    /// </summary>
    private static bool StartsWithYear(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && YearFirstDate().IsMatch(value.GetString()!);

    [GeneratedRegex(@"^\s*[0-9]{4}([-/.])[0-9]{1,2}\1[0-9]{1,2}(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex YearFirstDate();

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static DateTime ReadDateTime(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.String && value.TryGetDateTime(out var date) ? date
        : StartsWithYear(value) && DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out date) ? date
        : throw Invalid(name, "a date and time (ISO 8601)", value);

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static DateTimeOffset ReadDateTimeOffset(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var date) ? date
        : StartsWithYear(value) && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out date) ? date
        : throw Invalid(name, "a date and time (ISO 8601)", value);

    // Timestamp: the day as it was written. DateTime would convert the moment to the time zone of the server, sometimes to a neighbouring day.
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static DateOnly ReadDateOnly(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date
        : StartsWithYear(value) && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var full) ? DateOnly.FromDateTime(full.DateTime)
        : throw Invalid(name, "a date YYYY-MM-DD", value);

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static TimeOnly ReadTimeOnly(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.String && TimeOnly.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time
        : throw Invalid(name, "a time HH:MM[:SS]", value);

    /// <summary>Enum member from its name or its number. The name may differ in case when that leaves one value to choose.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static TEnum ReadEnum<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] TEnum>(JsonElement value, string name)
        where TEnum : struct, Enum
    {
        // Compared with the members, because Enum.TryParse also accepts "999" and "Red, Green", and Enum.ToObject cuts a number to the size of the enum.
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!.Trim();
            var names = Enum.GetNames<TEnum>();
            var matching = Array.IndexOf(names, text) >= 0 ? [text] : Array.FindAll(names, n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
            var members = matching.Select(Enum.Parse<TEnum>).Distinct().ToArray();
            if (members.Length == 1)
            {
                return members[0];
            }

            // The name that the model saw in a result or in a field of a record.
            var written = Array.ConvertAll(names, static n => typeof(TEnum).GetField(n)?.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name);
            var exact = Array.IndexOf(written, text);
            members = [.. names.Where((_, i) => exact >= 0 ? i == exact : string.Equals(written[i], text, StringComparison.OrdinalIgnoreCase)).Select(Enum.Parse<TEnum>).Distinct()];
            if (members.Length == 1)
            {
                return members[0];
            }
        }
        else if (value.ValueKind == JsonValueKind.Number)
        {
            decimal? number = TryInt64(value) is { } signed ? signed : TryUInt64(value);
            foreach (var defined in Enum.GetValues<TEnum>())
            {
                if (((IConvertible)defined).ToDecimal(CultureInfo.InvariantCulture) == number)
                {
                    return defined;
                }
            }
        }

        throw Invalid(name, $"one of the values: {string.Join(", ", Enum.GetNames<TEnum>())}", value);
    }

    /// <summary>Array of items read with the given method (a list of simple types without a JSON context).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static T[] ReadArray<T>(JsonElement value, string name, Func<JsonElement, string, T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        value = ArrayValue(value, name);

        var items = new T[value.GetArrayLength()];
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            items[index] = read(item, $"{name}[{index}]");
            index++;
        }

        return items;
    }

    private static JsonElement ArrayValue(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.String && TryParseText(value, out var parsed) && parsed.ValueKind == JsonValueKind.Array)
        {
            value = parsed;   // an array sent as JSON text
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Invalid(name, "an array", value);
        }

        return value;
    }

    /// <summary>Complex type through <see cref="JsonTypeInfo{T}"/> from the application context (safe in AOT); also an object sent as JSON text.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static T ReadJson<T>(JsonElement value, string name, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        if (value.ValueKind == JsonValueKind.String && TryParseText(value, out var parsed) && parsed.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            value = parsed;
        }

        T? result;
        try
        {
            result = value.Deserialize(Providers.ModelJson.InAnyOrder(typeInfo));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or OverflowException or NotSupportedException)
        {
            throw new ArgumentException($"Argument \"{name}\": invalid JSON for type {typeof(T).Name} ({Reason(ex, typeInfo)}).", name, LoggedException.From(ex));
        }

        // Generator code checks for null before the call only for nullable parameters; here null is an argument error, not
        // a NullReferenceException in the tool method.
        return result ?? throw NullArgument(name);
    }

    /// <summary>
    /// What the model needs from an error of reading JSON, without values: the message of System.Text.Json about a value that does not convert
    /// (type and position), otherwise only the position, because a converter or a constructor of the application may quote the value in its message.
    /// </summary>
    private static string Reason(Exception exception, JsonTypeInfo type)
    {
        if (exception is NotSupportedException)
        {
            return "the value does not say which derived type it is";
        }

        if (exception is not JsonException error)
        {
            return "the value does not match the type";
        }

        var path = DeclaredPath(error.Path, type);
        var position = $" | LineNumber: {error.LineNumber} | BytePositionInLine: {error.BytePositionInLine}.";
        var end = $". Path: {error.Path}{position}";
        return error.Message.StartsWith("The JSON value could not be converted to ", StringComparison.Ordinal) && error.Message.EndsWith(end, StringComparison.Ordinal)
            ? $"{error.Message[..^end.Length]}. Path: {path}{position}"
            : $"the value does not match the type. Path: {path}";
    }

    /// <summary>
    /// The path of System.Text.Json up to the first name that no type declares. That name is text of the model (a dictionary key, an extra field), and it
    /// may look like the rest of a path, so nothing after it is kept.
    /// </summary>
    private static string DeclaredPath(string? path, JsonTypeInfo type)
    {
        if (path is not ['$', ..])
        {
            return "$";
        }

        var position = 1;
        JsonTypeInfo? current = type;
        while (position < path.Length)
        {
            var rest = path.AsSpan(position);
            if (current?.Kind == JsonTypeInfoKind.Enumerable && rest[0] == '[' && rest.IndexOf(']') is > 1 and var end && !rest[1..end].ContainsAnyExceptInRange('0', '9'))
            {
                position += end + 1;
                current = Contract(current.ElementType);
                continue;
            }

            Type? declared = null;
            var length = 0;
            foreach (var (name, propertyType) in current is { Kind: JsonTypeInfoKind.Object } ? Names(current) : [])
            {
                foreach (var segment in new[] { $".{name}", $"['{name}']" })
                {
                    if (rest.StartsWith(segment, StringComparison.OrdinalIgnoreCase) && (rest.Length == segment.Length || rest[segment.Length] is '.' or '['))
                    {
                        (declared, length) = (propertyType, segment.Length);
                    }
                }
            }

            if (length == 0)
            {
                return path[..position] + (current?.Kind == JsonTypeInfoKind.Object ? "[undeclared field]" : "[...]");
            }

            position += length;
            current = Contract(declared);
        }

        return path;

        JsonTypeInfo? Contract(Type? next) =>
            next is not null && type.Options.TryGetTypeInfo(Nullable.GetUnderlyingType(next) ?? next, out var info) ? info : null;

        IEnumerable<(string Name, Type? Type)> Names(JsonTypeInfo owner)
        {
            var names = owner.Properties.Select(p => (p.Name, (Type?)p.PropertyType));
            return owner.PolymorphismOptions is not { } polymorphism ? names
                : names.Append((polymorphism.TypeDiscriminatorPropertyName, null))
                    .Concat(polymorphism.DerivedTypes.SelectMany(d => Contract(d.DerivedType)?.Properties.Select(p => (p.Name, (Type?)p.PropertyType)) ?? []));
        }
    }

    /// <summary>
    /// Checks a value before <see cref="ReadJson"/> for what System.Text.Json accepts by default, although the tool would get a value that the
    /// model did not choose: a missing required field, a null where the type does not allow it, a number that is not a member of an enum, a number
    /// that is infinity in its floating-point type, a discriminator that selects no derived type. Nothing else is judged here. <paramref name="shapes"/> is the table
    /// of types from the generator, <paramref name="type"/> the position of the checked one. Returns the value (parsed when it came as JSON text).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static JsonElement CheckJson(JsonElement value, string name, JsonSerializerOptions options, JsonElement shapes, int type)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (value.ValueKind == JsonValueKind.String && TryParseText(value, out var parsed))
        {
            value = parsed;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw NullArgument(name);
        }

        CheckShape(value, name, shapes, type, options.PropertyNameCaseInsensitive);
        return value;
    }

    private static void CheckShape(JsonElement value, string path, JsonElement shapes, int type, bool ignoreCase, bool isDerived = false)
    {
        var shape = shapes[type];
        var hasDerived = shape.TryGetProperty("discriminator", out var discriminator) && !isDerived;
        if (hasDerived && value.ValueKind != JsonValueKind.Object)
        {
            throw Invalid(path, "an object", value);
        }

        if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
            CheckScalar(text, value.ValueKind == JsonValueKind.Number, path, shape);
            if (shape.TryGetProperty(value.ValueKind == JsonValueKind.Number ? "number" : "text", out var simple))
            {
                CheckScalar(text, value.ValueKind == JsonValueKind.Number, path, shapes[simple.GetInt32()]);
            }

            return;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            if (shape.TryGetProperty("items", out var item))
            {
                var index = 0;
                foreach (var element in value.EnumerateArray())
                {
                    CheckSlot(element, $"{path}[{index++}]", shapes, item, ignoreCase);
                }
            }
            else if (shape.TryGetProperty("array", out var array))
            {
                CheckShape(value, path, shapes, array.GetInt32(), ignoreCase);
            }

            return;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (hasDerived && SelectDerived(value, path, discriminator.GetString()!, shape) is { } derived)
        {
            if (derived.TryGetProperty("type", out var derivedType))
            {
                CheckShape(value, path, shapes, derivedType.GetInt32(), ignoreCase, isDerived: true);
            }

            return;
        }

        var fields = value.EnumerateObject().ToList();
        if (shape.TryGetProperty("properties", out var properties))
        {
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var names = fields.ConvertAll(f => f.Name);
            foreach (var property in properties.EnumerateObject())
            {
                var found = false;
                for (var i = 0; i < names.Count; i++)
                {
                    if (string.Equals(names[i], property.Name, comparison))
                    {
                        found = true;
                        CheckSlot(fields[i].Value, $"{path}.{property.Name}", shapes, property.Value, ignoreCase);
                    }
                }

                if (!found && property.Value.TryGetProperty("required", out _))
                {
                    throw new ArgumentException($"Argument \"{path}\": the required field \"{property.Name}\" is missing.", path);
                }
            }
        }
        else if (shape.TryGetProperty("values", out var values))
        {
            // The key is text of the model, and the path goes into an exception, so an entry is named by its position.
            var entry = 0;
            foreach (var field in fields)
            {
                if (shape.TryGetProperty("keys", out var keys))
                {
                    CheckScalar(field.Name, isNumber: false, path + " (key)", shapes[keys.GetInt32()]);
                }

                CheckSlot(field.Value, $"{path}[entry {++entry}]", shapes, values, ignoreCase);
            }
        }
        else if (shape.TryGetProperty("cases", out var cases))
        {
            // Without a usable "case" field only a single object case is certain; the reader reports the rest.
            var named = fields.Where(f => IsCaseProperty(f.Name)).Select(f => f.Value).FirstOrDefault();
            var candidates = cases.EnumerateObject().Where(c => named.ValueKind == JsonValueKind.Undefined
                || (named.ValueKind == JsonValueKind.String && string.Equals(c.Name, named.GetString(), StringComparison.OrdinalIgnoreCase))).ToList();
            if (candidates.Count == 1)
            {
                CheckShape(value, path, shapes, candidates[0].Value.GetInt32(), ignoreCase);
            }
        }
    }

    /// <summary>The derived type that System.Text.Json will read; null = the declared type. A discriminator that selects nothing is an error.</summary>
    private static JsonElement? SelectDerived(JsonElement value, string path, string discriminator, JsonElement shape)
    {
        if (!value.TryGetProperty(discriminator, out var selected))
        {
            return shape.TryGetProperty("abstract", out _)
                ? throw new ArgumentException($"Argument \"{path}\": the required field \"{discriminator}\" is missing; allowed: {Allowed()}.", path)
                : null;
        }

        var number = 0;
        var isNumber = selected.ValueKind == JsonValueKind.Number && selected.TryGetInt32(out number);
        foreach (var candidate in shape.GetProperty("derived").EnumerateArray())
        {
            var name = candidate.GetProperty("is");
            if (name.ValueKind == JsonValueKind.Number ? isNumber && name.GetInt32() == number
                : selected.ValueKind == JsonValueKind.String && selected.ValueEquals(name.GetString()))
            {
                return candidate;
            }
        }

        return (isNumber || selected.ValueKind == JsonValueKind.String) && shape.TryGetProperty("ignoreUnknown", out _)
            ? null
            : throw new ArgumentException($"Argument \"{path}.{discriminator}\": the value is not one of the allowed ones: {Allowed()}.", path);

        string Allowed() => string.Join(", ", shape.GetProperty("derived").EnumerateArray().Select(d => d.GetProperty("is").GetRawText()));
    }

    /// <summary>A number of an enum or of a floating-point type, also written as text. Unknown names and other text are left to the serializer.</summary>
    private static void CheckScalar(string text, bool isNumber, string path, JsonElement shape)
    {
        if (shape.TryGetProperty("enum", out var members))
        {
            if (!isNumber && members.EnumerateObject().Any(m => string.Equals(m.Name, text.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            var flags = shape.TryGetProperty("flags", out _);
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed) ? !IsMember(unchecked((ulong)signed))
                : ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsigned) ? !IsMember(unsigned)
                : !isNumber && !flags && text.Contains(',', StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Argument \"{path}\": the value is not one of the allowed ones: {string.Join(", ", members.EnumerateObject().Select(m => $"{m.Name} ({m.Value.GetRawText()})"))}.", path);
            }

            bool IsMember(ulong number)
            {
                var values = members.EnumerateObject().Select(m => m.Value.TryGetInt64(out var value) ? unchecked((ulong)value) : m.Value.GetUInt64());
                return flags
                    ? values.Where(value => (number & value) == value).Aggregate(0UL, (all, value) => all | value) == number   // also 0: no flags
                    : values.Contains(number);
            }
        }
        else if (shape.TryGetProperty("float", out var type) && IsInfinity(text, type.GetString()!))
        {
            throw new ArgumentOutOfRangeException(path, $"Argument \"{path}\" is outside the range of {type.GetString()}.");
        }
    }

    /// <summary>The number is too large for the type. The words "Infinity" and "NaN" are not numbers: an application allows them with its own setting.</summary>
    internal static bool IsInfinity(string number, string type) => number.Any(char.IsAsciiDigit) && type switch
    {
        "float" => float.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsInfinity(value),
        "Half" => Half.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && Half.IsInfinity(value),
        _ => double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsInfinity(value),
    };

    private static void CheckSlot(JsonElement value, string path, JsonElement shapes, JsonElement slot, bool ignoreCase)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            if (slot.TryGetProperty("notNull", out _))
            {
                throw NullArgument(path);
            }
        }
        else if (slot.TryGetProperty("type", out var type))
        {
            CheckShape(value, path, shapes, type.GetInt32(), ignoreCase);
        }
    }

    private static ArgumentException NullArgument(string name) => new($"Argument \"{name}\" must not be null.", name);

    /// <summary>JSON type info from the application context; throws when the type is not there (the generator already checks this at compile time).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static JsonTypeInfo<T> TypeInfo<T>(System.Text.Json.Serialization.JsonSerializerContext context) =>
        context.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>
            ?? throw new InvalidOperationException($"JSON context {context.GetType().Name} has no type {typeof(T).Name}; add [JsonSerializable(typeof({typeof(T).Name}))].");

    /// <summary>Result of a complex type as a JSON element (through the application context, without reflection-based options).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static object? JsonResult<T>(T? value, JsonTypeInfo<T> typeInfo) =>
        value is null ? null : JsonSerializer.SerializeToElement(value, typeInfo);

    /// <summary>A number or a Boolean value as a JSON element (the tool result does not pass through reflection-based options).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static object NumberResult(long value) => Write(value, "result");

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static object NumberResult(ulong value) => Write(value, "result");

    /// <summary>Preserve single precision. Widening 19.99f to <c>double</c> would send 19.989999771118164.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static object NumberResult(float value) =>
        float.IsFinite(value) ? Write(value, "result") : value.ToString(CultureInfo.InvariantCulture);

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static object NumberResult(double value) =>
        double.IsFinite(value) ? Write(value, "result") : value.ToString(CultureInfo.InvariantCulture);   // JSON has no NaN/Infinity

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static object NumberResult(decimal value) => Write(value, "result");

    [EditorBrowsable(EditorBrowsableState.Never)]
    protected static object BooleanResult(bool value) => Write(value, "result");

    private static bool TryParseText(JsonElement value, out JsonElement parsed)
    {
        var text = value.GetString();
        if (text is { Length: > 1 } && text.TrimStart() is ['{', ..] or ['[', ..])
        {
            try
            {
                parsed = Parse(text);
                return true;
            }
            catch (JsonException)
            {
            }
        }

        parsed = default;
        return false;
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>A simple value (from an application calling the tool directly) as a JSON element.</summary>
    private static JsonElement Write(object value, string name)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            switch (value)
            {
                case string text: writer.WriteStringValue(text); break;
                case bool flag: writer.WriteBooleanValue(flag); break;
                case int number: writer.WriteNumberValue(number); break;
                case long number: writer.WriteNumberValue(number); break;
                case short number: writer.WriteNumberValue(number); break;
                case byte number: writer.WriteNumberValue(number); break;
                case sbyte number: writer.WriteNumberValue(number); break;
                case ushort number: writer.WriteNumberValue(number); break;
                case uint number: writer.WriteNumberValue(number); break;
                case ulong number: writer.WriteNumberValue(number); break;
                case double number: writer.WriteNumberValue(number); break;
                case float number: writer.WriteNumberValue(number); break;
                case decimal number: writer.WriteNumberValue(number); break;
                case Guid guid: writer.WriteStringValue(guid); break;
                case DateTime date: writer.WriteStringValue(date); break;
                case DateTimeOffset date: writer.WriteStringValue(date); break;
                case DateOnly date: writer.WriteStringValue(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); break;
                case TimeOnly time: writer.WriteStringValue(time.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)); break;
                case Enum member: writer.WriteStringValue(member.ToString()); break;
                default:
                    throw new ArgumentException(
                        $"Argument \"{name}\": value of type {value.GetType().Name}; pass JSON (JsonElement, JsonNode or JSON text) or a simple type.", name);
            }
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static ArgumentException Invalid(string name, string expected, JsonElement value) =>
        new($"Argument '{name}': expected {expected}, got {value.ValueKind}.", name);
}

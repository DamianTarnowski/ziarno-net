using System.Collections;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Ziarno.Generators;

/// <summary>
/// Model of one tool method after symbol analysis. Holds only texts and values (no Roslyn symbols), so the incremental pipeline can
/// compare the result with the previous one and does not regenerate the code on every change in the file.
/// </summary>
internal sealed record ToolMethod(
    string TypeKey,
    string? Namespace,
    EquatableArray<string> TypeHeaders,
    string TypeDisplay,
    bool TypeIsPartial,
    string MethodName,
    bool IsStatic,
    string FactoryModifiers,
    string ClassName,
    string FactoryName,
    string ToolName,
    string Description,
    bool Writes,
    bool Trusted,
    string Schema,
    EquatableArray<TypeInfoField> InfoFields,
    string Body,
    string PreflightBody,
    bool PreflightReadsArguments,
    string Shapes,
    bool IsAsync,
    EquatableArray<DiagnosticInfo> Diagnostics,
    LocationInfo? Location)
{
    public bool HasErrors => Diagnostics.Any(d => d.IsError);
}

/// <summary>Tool methods of one class: the unit of generated code, compared by value.</summary>
internal sealed record ToolType(string Key, EquatableArray<ToolMethod> Methods);

/// <summary>Field with a <c>JsonTypeInfo&lt;T&gt;</c> from the application's context in the generated tool class.</summary>
internal sealed record TypeInfoField(string Name, string Type, string Context);

/// <summary>Diagnostic stored as values (a place in a file instead of a <see cref="Location"/>).</summary>
internal sealed record DiagnosticInfo(string Id, bool IsError, EquatableArray<string> Arguments, LocationInfo? Location)
{
    public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, Location? location, params object[] arguments) =>
        new(descriptor.Id, descriptor.DefaultSeverity == DiagnosticSeverity.Error,
            arguments.Select(a => Convert.ToString(a, System.Globalization.CultureInfo.InvariantCulture) ?? "").ToImmutableArray(), LocationInfo.From(location));
}

internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
{
    public static LocationInfo? From(Location? location) =>
        location is null || location.SourceTree is null ? null : new(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);

    public Location ToLocation() => Location.Create(Path, Span, Lines);
}

/// <summary>Array compared element by element (ImmutableArray compares references).</summary>
internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    private readonly ImmutableArray<T> _items;

    public EquatableArray(ImmutableArray<T> items) => _items = items;

    public ImmutableArray<T> Items => _items.IsDefault ? ImmutableArray<T>.Empty : _items;

    public int Length => Items.Length;

    public bool Equals(EquatableArray<T> other) => Items.SequenceEqual(other.Items);

    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        var hash = 17;
        foreach (var item in Items)
        {
            hash = unchecked((hash * 31) + (item?.GetHashCode() ?? 0));
        }

        return hash;
    }

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public static implicit operator EquatableArray<T>(ImmutableArray<T> items) => new(items);
}

/// <summary>Generator diagnostics (ZTG = Ziarno Tool Generator).</summary>
internal static class ToolDiagnostics
{
    private const string Category = "Ziarno.Generators";

    public static readonly DiagnosticDescriptor NotPartial = new(
        "ZTG001", "The tool class must be partial", "Class {0} with [ZiarnoTool] methods must be a partial class (not a struct), and so must the classes it is nested in; the generator adds tool methods to it",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedParameter = new(
        "ZTG002", "Unsupported tool parameter", "Tool {0}: parameter {1}: {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NeedsJsonContext = new(
        "ZTG003", "Complex type without a JSON context", "Tool {0}: type {1} requires a JSON context; set [ZiarnoTool(JsonContext = typeof(...))] or [ZiarnoToolJson(typeof(...))] on the class (a JsonSerializerContext with [JsonSerializable(typeof({1}))])",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NotInJsonContext = new(
        "ZTG004", "Type missing from the JSON context", "Tool {0}: context {1} does not include type {2}; add [JsonSerializable(typeof({2}))] (in Native AOT a missing type is an exception only at run time)",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor BadJsonContext = new(
        "ZTG005", "Invalid JSON context", "Tool {0}: {1} does not derive from System.Text.Json.Serialization.JsonSerializerContext",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor Generic = new(
        "ZTG006", "Generic tool", "Tool {0}: the method is generic or is in a generic class; the schema must be known at compile time, so declare a version with concrete types",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateName = new(
        "ZTG007", "Duplicate tool name", "Tool {0} appears more than once in class {1}; tool names must be unique (set [ZiarnoTool(\"name\")])",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedReturn = new(
        "ZTG008", "Unsupported result type", "Tool {0}: result of type {1}: {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NoDescription = new(
        "ZTG009", "Tool without a description", "Tool {0} has no description; add [Description(\"...\")] to the method, because the model chooses tools by their description",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor BadName = new(
        "ZTG010", "Invalid tool name", "Tool name \"{0}\": letters, digits, _ and - are allowed, from 1 to 64 characters (a provider requirement)",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>
    /// A C# 15 union in an argument or result that cannot be written unambiguously in JSON with the "case" discriminator field; reported
    /// instead of a silently wrong schema or an exception on the first call.
    /// </summary>
    public static readonly DiagnosticDescriptor UnsupportedUnion = new(
        "ZTG011", "Unsupported union in a tool", "Tool {0}: union {1}: {2}. At the tool boundary use a DTO (a record with fields, or separate tools).",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor FileLocal = new(
        "ZTG012", "A file-local class cannot have tools", "Class {0} with [ZiarnoTool] methods is file-local or nested in a file-local class; the generator adds tool methods in another file, so remove the file modifier",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor AsyncVoid = new(
        "ZTG013", "An async void tool", "Tool {0}: the method is async void, so its end and its exceptions are not visible to the caller; return Task or ValueTask",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>The name of a generated member must follow from one method only; a numbered suffix would change its meaning with the order of declarations.</summary>
    public static readonly DiagnosticDescriptor MemberNameTaken = new(
        "ZTG014", "Name of a generated tool member is taken", "Tool {0}: the generator cannot add {1} to class {2}: {3}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>For example an override next to an overload declared in the same class: C# prefers the overload even when the override matches exactly.</summary>
    public static readonly DiagnosticDescriptor OtherOverload = new(
        "ZTG015", "A call of the tool method selects another overload", "Tool {0}: with arguments of exactly the declared types C# calls {1} instead of {2}; give the tool method its own name",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>The factory of the base class calls the override, so the flags of the base tool would describe a method that does not run.</summary>
    public static readonly DiagnosticDescriptor OverrideFlags = new(
        "ZTG016", "Override of a tool method with other flags", "Tool {0}: {1} overrides the tool method {2}, but the two tools differ in {3}; the tool of the base class calls the override, so give both the same values",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly ImmutableArray<DiagnosticDescriptor> All =
        [NotPartial, UnsupportedParameter, NeedsJsonContext, NotInJsonContext, BadJsonContext, Generic, DuplicateName, UnsupportedReturn, NoDescription, BadName,
            UnsupportedUnion, FileLocal, AsyncVoid, MemberNameTaken, OtherOverload, OverrideFlags];

    public static DiagnosticDescriptor ById(string id) => All.First(d => d.Id == id);
}

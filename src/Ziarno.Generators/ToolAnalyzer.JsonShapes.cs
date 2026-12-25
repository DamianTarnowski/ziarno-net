using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ziarno.Generators;

/// <summary>
/// What System.Text.Json by default accepts in the types that it reads, although the tool method would get a value that the model never sent: a
/// missing constructor parameter, a null in a non-nullable field, an enum number without a member, a number that becomes infinity.
/// <para>The check runs on the JSON (<c>GeneratedAIFunction.CheckJson</c>) before the call and in the preflight, so it does not run
/// converters or constructors of the application. The types are a table of nodes, which also covers recursive types. A node is
/// <c>{"properties": {name: slot}}</c>, <c>{"items": slot}</c>, <c>{"values": slot, "keys": node}</c> (a dictionary),
/// <c>{"cases": {name: node}, "array": node, "number": node, "text": node}</c> (a union), <c>{"enum": {name: number}, "flags": true}</c>
/// or <c>{"float": "float"}</c> (also <c>double</c> and <c>Half</c>). An object with derived types also has
/// <c>{"discriminator": name, "derived": [{"is": value, "type": node}], "abstract": true, "ignoreUnknown": true}</c>. A slot has <c>required</c>, <c>notNull</c> and <c>type</c> (a node), each only
/// when it applies.</para>
/// </summary>
internal sealed partial class ToolAnalyzer
{
    private readonly List<JNode> _shapes = [];
    private readonly Dictionary<ITypeSymbol, int> _shapeIndexes = new(SymbolEqualityComparer.IncludeNullability);

    /// <summary>Whether the referenced Ziarno has <c>CheckJson</c>.</summary>
    private bool _jsonChecks = true;

    /// <summary>The argument whose type is analyzed, for diagnostics.</summary>
    private string _checkedArgument = "";

    private string ShapesJson
    {
        get
        {
            var table = new JArr();
            table.Items.AddRange(_shapes);
            return _shapes.Count == 0 ? "" : table.ToString();
        }
    }

    /// <summary>The checked element as an expression; null when the type has nothing to check.</summary>
    private string? JsonCheckCall(ITypeSymbol type, string element, string name)
    {
        // A type with an error is not generated, and its shape could be endless (a recursive union).
        _checkedArgument = name.Trim('"');
        if (!_jsonChecks || _context is null || _diagnostics.Any(d => d.IsError) || Shape(type) is not { } shape)
        {
            return null;
        }

        return $"CheckJson({element}, {name}, {_context.Display}.Default.Options, s_shapes, {shape.ToString(CultureInfo.InvariantCulture)})";
    }

    private string? JsonCheck(ITypeSymbol type, string element, string name) =>
        JsonCheckCall(type, element, name) is { } call ? "_ = " + call + ";" : null;

    /// <summary>
    /// Node of the type in the table; null for a value with nothing to check, and for a type whose JSON only a converter knows.
    /// <paramref name="namedEnum"/>: the property has the standard converter of enum names, which takes precedence over a converter of the type.
    /// </summary>
    private int? Shape(ITypeSymbol type, bool namedEnum = false)
    {
        var plain = (NullableUnderlying(type) ?? type).WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        if (!namedEnum && ScalarShape(plain) is not null && IsConverted(plain))
        {
            return null;
        }

        if (_shapeIndexes.TryGetValue(plain, out var known))
        {
            return known;
        }

        if (ScalarShape(plain) is { } scalar)
        {
            _shapes.Add(scalar);
            _shapeIndexes.Add(plain, _shapes.Count - 1);
            return _shapes.Count - 1;
        }

        var union = UnionOf(plain);
        if (Primitive(plain, "e", "n") is not null || (union is null && (StjScalar(plain) is not null || IsConverted(plain))))
        {
            return null;
        }

        var index = _shapes.Count;
        var node = new JObj();
        _shapes.Add(node);   // before its fields, which may lead back to this type
        _shapeIndexes.Add(plain, index);
        if (union is not null)
        {
            var cases = new JObj();
            AddCases(union, node, cases);
            node.Set("cases", cases);
            // A simple case is checked when it is the only one of its kind: only then is it certain that the reader selects it.
            var kinds = SimpleCases(union).ToLookup(c => LeafKind(c, stj: true, out _));
            SetSimpleCase("text", kinds['s'].ToList());
            SetSimpleCase("number", (kinds.Contains('n') ? kinds['n'] : kinds['s']).ToList());   // the reader gives a number to an enum read by name

            void SetSimpleCase(string key, List<ITypeSymbol> types)
            {
                if (types.Count == 1 && ScalarShape(types[0]) is not null && Shape(types[0]) is { } simple)
                {
                    node.Set(key, Index(simple));
                }
            }
        }
        else if (DictionaryTypes(plain) is var (key, value))
        {
            node.Set("values", Slot(value, MustNotBeNull(value), required: false));
            if (ScalarShape(key) is not null && Shape(key) is { } keys)
            {
                node.Set("keys", Index(keys));
            }
        }
        else if ((CollectionElement(plain, out _) ?? EnumerableElement(plain)) is { } item)
        {
            node.Set("items", Slot(item, MustNotBeNull(item), required: false));
        }
        else
        {
            var properties = new JObj();
            foreach (var (property, parameter, jsonName, required, _) in JsonMembers(plain))
            {
                if (PropertyName(property.Symbol) is null && (OwnNaming(property.Symbol) ?? OwnNaming(plain)) == UnknownNaming)
                {
                    Error(ToolDiagnostics.UnsupportedParameter, _checkedArgument,
                        $"the JSON name of {property.Symbol.ToDisplayString()} is not known at compile time, so its value cannot be checked; give it with [JsonPropertyName(\"name\")]");
                    break;
                }

                if (IsLostInStruct(property, plain))
                {
                    Error(ToolDiagnostics.UnsupportedParameter, _checkedArgument,
                        $"{property.Symbol.ToDisplayString()} would keep its default value because System.Text.Json skips the struct constructor. Use [JsonConstructor] or an init accessor");
                    break;
                }

                // STJ skips a property that it cannot set, whatever its value, unless it adds to the object or collection that the property holds.
                var populated = parameter is null && !property.Settable;
                if (populated && !IsPopulated(property, plain))
                {
                    continue;
                }

                var converted = IsConverted(property.Symbol, property.Type);
                var notNull = populated || (!converted && MustNotBeNull(property.Type) && !AllowsNull(property.Symbol)
                    && (parameter is null || (MustNotBeNull(parameter.Type) && !AllowsNull(parameter))));
                // System.Text.Json gives an omitted "string? Notes" parameter as null, and the type allows it. The schema still requires it.
                var omitted = parameter is { HasExplicitDefaultValue: false } && !IsRequiredMember(property.Symbol)
                    && (AllowsNull(parameter) || NullableUnderlying(parameter.Type) is not null
                        || (parameter.Type.IsReferenceType && !MustNotBeNull(parameter.Type)));
                var slot = Slot(converted ? null : property.Type, notNull, required && !omitted, HasStringEnumConverter(property.Symbol));
                if (slot.Entries.Count > 0)
                {
                    properties.Set(jsonName, slot);
                }
            }

            node.Set("properties", properties);
            AddDerivedTypes(plain, node);
        }

        return index;
    }

    /// <summary>A get-only struct member set solely by a constructor that System.Text.Json does not invoke.</summary>
    private bool IsLostInStruct(JsonMember property, ITypeSymbol owner)
    {
        if (property.Settable || owner is not INamedTypeSymbol { IsValueType: true } named
            || named.InstanceConstructors.Any(IsMarkedConstructor) || IsPopulated(property, owner))
            return false;

        // A computed getter has no storage. A constructor parameter can have the same name without setting it.
        var storage = property.Symbol;
        if (storage is IPropertySymbol { SetMethod: null } && storage.DeclaringSyntaxReferences.Length > 0
            && !named.GetMembers().OfType<IFieldSymbol>().Any(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, storage)))
        {
            // A getter that simply returns an explicitly declared field still exposes stored data.
            if (storage.DeclaringSyntaxReferences[0].GetSyntax() is not PropertyDeclarationSyntax declaration
                || !_compilation.ContainsSyntaxTree(declaration.SyntaxTree))
                return false;
            var getter = declaration.AccessorList?.Accessors.FirstOrDefault();
            var value = declaration.ExpressionBody?.Expression ?? getter?.ExpressionBody?.Expression
                ?? (getter?.Body is { Statements.Count: 1 } body && body.Statements[0] is ReturnStatementSyntax statement ? statement.Expression : null);
            if (value is not (IdentifierNameSyntax or MemberAccessExpressionSyntax)
                || _compilation.GetSemanticModel(declaration.SyntaxTree).GetSymbolInfo(value).Symbol is not IFieldSymbol { IsReadOnly: true, IsStatic: false } field
                || !SymbolEqualityComparer.Default.Equals(field.ContainingType.OriginalDefinition, named.OriginalDefinition))
                return false;
            storage = field;
        }

        foreach (var constructor in named.InstanceConstructors)
        {
            if (constructor.Parameters.IsEmpty) continue;
            if (constructor.Parameters.Any(p => string.Equals(p.Name, property.Symbol.Name, StringComparison.OrdinalIgnoreCase)
                && IsSameAtRunTime(p.Type, property.Type)))
                return true;

            // A direct assignment may use a different name, e.g. Amount(decimal raw) => Value = raw.
            foreach (var reference in constructor.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax() is not ConstructorDeclarationSyntax syntax || !_compilation.ContainsSyntaxTree(syntax.SyntaxTree)) continue;
                foreach (var assignment in syntax.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                {
                    if (assignment.Right is not IdentifierNameSyntax input
                        || !constructor.Parameters.Any(p => p.Name == input.Identifier.ValueText))
                        continue;
                    var model = _compilation.GetSemanticModel(syntax.SyntaxTree);
                    if (SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(assignment.Left).Symbol?.OriginalDefinition, storage.OriginalDefinition)
                        && model.GetSymbolInfo(input).Symbol is IParameterSymbol parameter
                        && SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol.OriginalDefinition, constructor.OriginalDefinition))
                        return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// System.Text.Json fills the property without a setter in place: the property, its type or the context asks for
    /// <c>JsonObjectCreationHandling.Populate</c>, and the value is an object or a collection that can grow.
    /// </summary>
    private bool IsPopulated(JsonMember property, ITypeSymbol owner)
    {
        var type = property.Type;
        if (type.IsValueType || type is IArrayTypeSymbol || IsConverted(property.Symbol, type) || UnionOf(type) is not null
            || (type.TypeKind == TypeKind.Interface
                && (type.Name is "IEnumerable" or "IAsyncEnumerable" || type.Name.StartsWith("IReadOnly", StringComparison.Ordinal)))
            || type.ContainingNamespace?.ToDisplayString() == "System.Collections.Immutable" || Shape(type) is null)
        {
            return false;
        }

        // The setting of the context does not apply to a type created by a constructor with parameters.
        return Populates(property.Symbol) ?? (!(property.Symbol is IFieldSymbol ? _context!.IgnoresReadOnlyFields : _context!.IgnoresReadOnlyProperties)
            && (Populates(owner) ?? (_context.PopulatesProperties && JsonConstructor(owner) is not { Parameters.Length: > 0 })));

        static bool? Populates(ISymbol symbol) =>
            symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonObjectCreationHandlingAttribute")
                is { } attribute ? attribute.ConstructorArguments.FirstOrDefault().Value is 1 : null;
    }

    private static Dictionary<string, object?> PolymorphicSettings(ITypeSymbol type) => type.GetAttributes()
        .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonPolymorphicAttribute")?.NamedArguments
        .ToDictionary(n => n.Key, n => n.Value.Value) ?? [];

    private static bool IsDerivedType(AttributeData attribute) =>
        attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonDerivedTypeAttribute" && attribute.ConstructorArguments.Length > 0;

    /// <summary>
    /// The discriminator and the derived types that it selects, as declared by the attributes. Null when there is no discriminator: System.Text.Json then
    /// writes derived types, but always reads the declared one.
    /// </summary>
    private static (string Discriminator, List<(ITypeSymbol Type, object Name)> Derived)? PolymorphismOf(ITypeSymbol type)
    {
        var derived = new List<(ITypeSymbol, object)>();
        foreach (var attribute in type.GetAttributes().Where(IsDerivedType))
        {
            if (attribute.ConstructorArguments[0].Value is ITypeSymbol derivedType && attribute.ConstructorArguments.Length > 1
                && attribute.ConstructorArguments[1].Value is { } name)
            {
                derived.Add((derivedType, name));
            }
        }

        return derived.Count == 0 ? null
            : (PolymorphicSettings(type).TryGetValue("TypeDiscriminatorPropertyName", out var property) && property is string custom ? custom : "$type", derived);
    }

    /// <summary>A discriminator (text or an integer) as JSON.</summary>
    private static JNode Constant(object name) => name is string text ? JNode.Str(text) : JNode.Raw(Convert.ToString(name, CultureInfo.InvariantCulture)!);

    /// <summary>The derived types that the discriminator selects. An error when only the application or the JSON generator knows them.</summary>
    private void AddDerivedTypes(ITypeSymbol type, JObj node)
    {
        var settings = PolymorphicSettings(type);
        var declared = type.GetAttributes().Where(IsDerivedType).ToList();
        var inferred = settings.TryGetValue("InferClosedTypePolymorphism", out var infers) ? infers is true : _context!.InfersDerivedTypes && type.IsAbstract;
        var classified = settings.TryGetValue("TypeClassifier", out var classifier) && classifier is not null;
        if ((inferred && declared.Count == 0) || classified || (declared.Count > 0 && _context!.HasTypeClassifiers))
        {
            Error(ToolDiagnostics.UnsupportedParameter, _checkedArgument,
                $"the derived types of {type.ToDisplayString()} are not known at compile time, so their values cannot be checked; list them with [JsonDerivedType(typeof(...), \"name\")] and without a type classifier");
            return;
        }

        if (PolymorphismOf(type) is not { } polymorphism)
        {
            return;
        }

        var derived = new JArr();
        foreach (var (derivedType, name) in polymorphism.Derived)
        {
            var entry = new JObj().Set("is", Constant(name));
            derived.Add(Shape(derivedType) is { } shape ? entry.Set("type", Index(shape)) : entry);
        }

        node.Set("discriminator", JNode.Str(polymorphism.Discriminator));
        node.Set("derived", derived);
        if (type.IsAbstract)
        {
            node.Set("abstract", JNode.Raw("true"));
        }
        else if (settings.TryGetValue("IgnoreUnrecognizedTypeDiscriminators", out var ignored) && ignored is true)
        {
            node.Set("ignoreUnknown", JNode.Raw("true"));
        }
    }

    /// <summary>Node of an enum or a floating-point type; null for other types.</summary>
    private static JObj? ScalarShape(ITypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Enum)
        {
            var name = type.SpecialType switch
            {
                SpecialType.System_Single => "float",
                SpecialType.System_Double => "double",
                _ => type.ToDisplayString() == "System.Half" ? "Half" : null,
            };
            return name is null ? null : new JObj().Set("float", JNode.Str(name));
        }

        var members = new JObj();
        foreach (var member in EnumMembers(type))
        {
            members.Set(JsonMemberName(member), JNode.Raw(Convert.ToString(member.ConstantValue, CultureInfo.InvariantCulture)!));
        }

        var node = new JObj().Set("enum", members);
        return HasAttribute(type, "System.FlagsAttribute") ? node.Set("flags", JNode.Raw("true")) : node;
    }

    /// <summary>Cases of a union and of the unions among its cases.</summary>
    private static IEnumerable<ITypeSymbol> SimpleCases(INamedTypeSymbol union) =>
        UnionCaseTypes(union).Select(c => NullableUnderlying(c) ?? c).SelectMany(c => UnionOf(c) is { } nested ? SimpleCases(nested) : [c]);

    private void AddCases(INamedTypeSymbol union, JObj node, JObj cases)
    {
        foreach (var caseType in UnionCaseTypes(union))
        {
            var plain = NullableUnderlying(caseType) ?? caseType;
            if (UnionOf(plain) is { } nested)
            {
                AddCases(nested, node, cases);
            }
            else if (LeafKind(plain, stj: true, out _) is ('o' or 'a') and var kind && Shape(plain) is { } shape)
            {
                (kind == 'o' ? cases : node).Set(kind == 'o' ? CaseName(plain) : "array", Index(shape));
            }
        }
    }

    private JObj Slot(ITypeSymbol? type, bool notNull, bool required, bool namedEnum = false)
    {
        var slot = new JObj();
        if (required)
        {
            slot.Set("required", JNode.Raw("true"));
        }

        if (notNull)
        {
            slot.Set("notNull", JNode.Raw("true"));
        }

        return type is not null && Shape(type, namedEnum) is { } shape ? slot.Set("type", Index(shape)) : slot;
    }

    private static JNode Index(int shape) => JNode.Raw(shape.ToString(CultureInfo.InvariantCulture));

    /// <summary>A reference type declared without <c>?</c>. Code without nullable annotations says nothing about null, so null is allowed there.</summary>
    private static bool MustNotBeNull(ITypeSymbol type) => type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.NotAnnotated;

    // The attribute on a type parameter does not make a value type accept null.
    private static bool AllowsNull(ISymbol symbol) => HasAttribute(symbol, "System.Diagnostics.CodeAnalysis.AllowNullAttribute")
        && symbol is not (IParameterSymbol { Type.IsValueType: true } or IPropertySymbol { Type.IsValueType: true } or IFieldSymbol { Type.IsValueType: true });
}

using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Ziarno.Generators;

/// <summary>
/// C# 15 unions in tools. The compiler emits <c>union U(A, B)</c> as a struct with the interface
/// <c>System.Runtime.CompilerServices.IUnion</c>, a public constructor per case and an <c>object? Value</c> property
/// (the <c>[Union]</c> attribute is visible only in metadata, not in a symbol from source). The generator's Roslyn 4.14 sees it the same way
/// when it runs in the compiler from SDK 11. Custom types that follow the union pattern (<c>[Union]</c> + constructors + <c>Value</c>) are
/// handled the same way.
/// <para>JSON format: an object case is an object with a <c>"case"</c> field (name of the case type, e.g. <c>"Refused"</c>) next to the
/// case's fields; a simple case (text, number, true/false) and an array are the value itself, recognized by the kind of JSON value.
/// <c>Ziarno.Tools.UnionCaseClassifier</c> reads the same format. A union that cannot be written unambiguously this way (two number
/// cases, a dictionary as a case, cases that derive from one another) gets ZTG011 instead of a silently wrong schema.</para>
/// </summary>
internal sealed partial class ToolAnalyzer
{
    private const string UnionCaseProperty = "case";
    private const string Hole = "@@";

    private int _unionVariables;

    /// <summary>Unions being expanded: a recursive union (through a list or a field) is ZTG011, not a compiler stack overflow.</summary>
    private readonly HashSet<ITypeSymbol> _unionsInProgress = new(SymbolEqualityComparer.Default);

    /// <summary>Whether the referenced Ziarno has the union helpers in <c>GeneratedAIFunction</c> (a generator newer than the library gives ZTG011).</summary>
    private bool _unionHelpers = true;

    private sealed class UnionLeaf(char kind, string name, ITypeSymbol type, string wrap)
    {
        /// <summary><c>o</c> object with a "case" field, <c>a</c> array, <c>s</c> text, <c>n</c> number, <c>b</c> true/false.</summary>
        public char Kind { get; } = kind;

        public string Name { get; } = name;

        public ITypeSymbol Type { get; } = type;

        /// <summary>Builds the union from the value read for the case; <c>@@</c> is the place for the expression (nested unions: several levels).</summary>
        public string Wrap { get; } = wrap;
    }

    /// <summary>A C# 15 union or a custom type that follows the union pattern (<c>IUnion</c> or <c>[Union]</c>); null means an ordinary type.</summary>
    internal static INamedTypeSymbol? UnionOf(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Struct or TypeKind.Class } named
        && (named.AllInterfaces.Any(i => i.ToDisplayString() == "System.Runtime.CompilerServices.IUnion")
            || named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.UnionAttribute"))
            ? named
            : null;

    /// <summary>Case types in declaration order: the parameters of public constructors with one parameter.</summary>
    private static List<ITypeSymbol> UnionCaseTypes(INamedTypeSymbol union) =>
        union.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public && c.Parameters.Length == 1
                && c.Parameters[0].RefKind is RefKind.None or RefKind.In && !IsCopyConstructor(c, union))
            .Select(c => c.Parameters[0].Type)
            .ToList();

    private static bool HasValueProperty(INamedTypeSymbol union) =>
        union.GetMembers("Value").OfType<IPropertySymbol>().Any(p => !p.IsStatic && p.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public
            && p.GetMethod is not null && p.Type.SpecialType == SpecialType.System_Object);

    /// <summary>Case name in the "case" field: the type name without namespace and generic arguments (like <c>Type.Name</c> without <c>`1</c>).</summary>
    private static string CaseName(ITypeSymbol type) => type.Name;

    /// <summary>
    /// Union cases with nested unions expanded, checked for ambiguity; null means ZTG011 was added.
    /// <paramref name="stj"/>: true when values are read by the context's System.Text.Json (enumerations by its settings), false when Ziarno reads them.
    /// </summary>
    private List<UnionLeaf>? UnionLeaves(INamedTypeSymbol union, bool stj)
    {
        if (!_unionHelpers)
        {
            UnionError(union, "this version of the Ziarno package does not support unions; update Ziarno to the version of the Ziarno.Generators generator");
            return null;
        }

        var leaves = new List<UnionLeaf>();
        if (!CollectLeaves(union, stj, Hole, leaves, 0))
        {
            return null;
        }

        foreach (var group in leaves.Where(l => l.Kind != 'o').GroupBy(l => l.Kind))
        {
            var same = group.ToList();
            if (same.Count > 1)
            {
                UnionError(union, $"cases {same[0].Type.ToDisplayString()} and {same[1].Type.ToDisplayString()} are the same kind of value in JSON ({KindName(group.Key)}) and cannot be told apart; wrap one of them in a record");
                return null;
            }
        }

        for (var i = 0; i < leaves.Count; i++)
        {
            for (var j = i + 1; j < leaves.Count; j++)
            {
                if (leaves[i].Kind == 'o' && leaves[j].Kind == 'o' && string.Equals(leaves[i].Name, leaves[j].Name, StringComparison.OrdinalIgnoreCase))
                {
                    UnionError(union, $"two cases are named \"{leaves[i].Name}\" ({leaves[i].Type.ToDisplayString()}, {leaves[j].Type.ToDisplayString()}); the \"case\" field cannot tell them apart");
                    return null;
                }

                // Also an object and a collection (a class with IEnumerable derived from a case); otherwise a branch of the result switch would be unreachable.
                if (DerivesFrom(leaves[i].Type, leaves[j].Type) || DerivesFrom(leaves[j].Type, leaves[i].Type))
                {
                    UnionError(union, $"cases {leaves[i].Type.ToDisplayString()} and {leaves[j].Type.ToDisplayString()} derive from one another, so a value matches both");
                    return null;
                }
            }
        }

        return leaves;
    }

    private bool CollectLeaves(INamedTypeSymbol union, bool stj, string wrap, List<UnionLeaf> leaves, int depth)
    {
        if (depth > 8)
        {
            UnionError(union, "unions are nested too deeply");
            return false;
        }

        var cases = UnionCaseTypes(union);
        if (cases.Count == 0)
        {
            UnionError(union, "no public case constructors (the IUnionMembers pattern with Create methods is not supported)");
            return false;
        }

        if (!HasValueProperty(union))
        {
            UnionError(union, "no public object? Value property");
            return false;
        }

        var unionType = union.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(TypeFormat);
        foreach (var caseType in cases)
        {
            var type = caseType.IsReferenceType ? caseType.WithNullableAnnotation(NullableAnnotation.NotAnnotated) : caseType;
            var plain = NullableUnderlying(type) ?? type;
            var caseWrap = wrap.Replace(Hole, $"new {unionType}(({type.ToDisplayString(TypeFormat)})({Hole}))");
            if (UnionOf(plain) is { } nested)
            {
                if (!CollectLeaves(nested, stj, caseWrap, leaves, depth + 1))
                {
                    return false;
                }

                continue;
            }

            if (LeafKind(plain, stj, out var reason) is not { } kind)
            {
                UnionError(union, $"case {plain.ToDisplayString()}: {reason}");
                return false;
            }

            leaves.Add(new UnionLeaf(kind, CaseName(plain), plain, caseWrap));
        }

        return true;
    }

    /// <summary>JSON value kind of a case; null with a reason when the case cannot be written unambiguously.</summary>
    private char? LeafKind(ITypeSymbol type, bool stj, out string reason)
    {
        reason = "";
        var display = type.ToDisplayString();
        if (display == "System.Text.Json.JsonElement" || display == "System.Text.Json.Nodes.JsonNode")
        {
            reason = "JsonElement/JsonNode matches every JSON value";
            return null;
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            return !stj || _context?.ReadsAsString(type) == true || HasStringEnumConverter(type) ? 's' : 'n';
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                return 's';
            case SpecialType.System_Boolean:
                return 'b';
            case SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal:
                return 'n';
            case SpecialType.System_DateTime:
                return 's';
        }

        if (display is "System.Guid" or "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly")
        {
            return 's';
        }

        if (stj && display is "System.TimeSpan" or "System.Uri" || stj && type.SpecialType == SpecialType.System_Char)
        {
            return 's';   // STJ writes them as text; Ziarno itself does not read them (ZTG002), so in a top-level argument they are rejected below
        }

        if (Unsupported(type) is { } unsupported)
        {
            reason = unsupported;
            return null;
        }

        if (DictionaryValue(type) is not null || type.AllInterfaces.Any(i => i.OriginalDefinition.ToDisplayString()
                is "System.Collections.Generic.IDictionary<TKey, TValue>" or "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>"))
        {
            reason = "a dictionary is a JSON object with no place for the \"case\" field; wrap it in a record";
            return null;
        }

        if (CollectionElement(type, out _) is not null || EnumerableElement(type) is not null)
        {
            return 'a';
        }

        var polymorphism = PolymorphismOf(type);
        if (string.Equals(polymorphism?.Discriminator, UnionCaseProperty, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"the discriminator of {type.ToDisplayString()} has the name of the \"case\" discriminator; change its TypeDiscriminatorPropertyName";
            return null;
        }

        // A data field named "Case" in a case would collide with the discriminator; a computed read-only property (such as
        // public string Case => nameof(SomeType)) is allowed, because the discriminator replaces it.
        if ((polymorphism?.Derived.Select(d => d.Type) ?? []).Prepend(type).Select(CaseDataProperty).FirstOrDefault(p => p is not null) is { } collision)
        {
            reason = $"data field {collision} has the name of the \"case\" discriminator; rename it or change its JSON name ([JsonPropertyName])";
            return null;
        }

        return 'o';
    }

    private string? CaseDataProperty(ITypeSymbol type)
    {
        foreach (var (property, parameter, jsonName, _, _) in JsonMembers(type))
        {
            if ((property.Settable || parameter is not null) && string.Equals(jsonName, UnionCaseProperty, StringComparison.OrdinalIgnoreCase))
            {
                return property.Symbol.ToDisplayString();
            }
        }

        return null;
    }

    private static string KindName(char kind) => kind switch
    {
        's' => "text",
        'n' => "number",
        'b' => "true/false",
        _ => "array",
    };

    private static bool DerivesFrom(ITypeSymbol type, ITypeSymbol candidateBase)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, candidateBase))
            {
                return true;
            }
        }

        return type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, candidateBase));
    }

    private void UnionError(INamedTypeSymbol union, string reason) => Error(ToolDiagnostics.UnsupportedUnion, union.ToDisplayString(), reason);

    /// <summary>
    /// A union argument read by Ziarno: the "case" field selects an object case, the kind of value selects a simple case or an array.
    /// Schema: <c>anyOf</c> of the cases, an object case with <c>"case": {"type": "string", "enum": ["Name"]}</c> in the required list.
    /// </summary>
    private (string Expression, JObj Schema, string? Preflight, bool JsonOnly)? UnionValue(INamedTypeSymbol union, string element, string name, int depth)
    {
        if (!_unionsInProgress.Add(union))
        {
            UnionError(union, "recursive union (it contains itself through a list or a field); a schema without $ref references cannot express it");
            return null;
        }

        try
        {
            return UnionValueCore(union, element, name, depth);
        }
        finally
        {
            _unionsInProgress.Remove(union);
        }
    }

    private (string Expression, JObj Schema, string? Preflight, bool JsonOnly)? UnionValueCore(INamedTypeSymbol union, string element, string name, int depth)
    {
        var leaves = UnionLeaves(union, stj: false);
        if (leaves is null)
        {
            return null;
        }

        var suffix = depth.ToString(CultureInfo.InvariantCulture);
        var index = "i" + suffix;
        var x = "u" + suffix;
        var m = "n" + suffix;
        var anyOf = new JArr();
        var descriptor = new StringBuilder();
        var arms = new StringBuilder();
        for (var k = 0; k < leaves.Count; k++)
        {
            var leaf = leaves[k];
            var value = Value(leaf.Type, x, m, depth + 1, union);
            if (value is null)
            {
                return null;
            }

            anyOf.Add(leaf.Kind == 'o' ? WithCase(value.Value.Schema, leaf.Name) : value.Value.Schema);
            descriptor.Append(k > 0 ? "|" : "").Append(leaf.Kind);
            if (leaf.Kind == 'o')
            {
                descriptor.Append(':').Append(leaf.Name);
            }

            arms.Append(k.ToString(CultureInfo.InvariantCulture)).Append(" => ").Append(leaf.Wrap.Replace(Hole, value.Value.Expression)).Append(", ");
        }

        arms.Append("_ => throw new global::System.ArgumentException(\"Unknown union case.\", ").Append(m).Append(')');
        var unionType = union.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(TypeFormat);
        var expression = $"ReadUnion<{unionType}>({element}, {name}, {Literal(descriptor.ToString())}, static ({index}, {x}, {m}) => {index} switch {{ {arms} }})";
        var check = JsonCheck(union, element, name);
        if (check is not null && leaves.Any(l => l.Kind == 's'))
        {
            check = $"if ({element}.ValueKind != {JsonValueKind}.String) {{ {check} }}";   // text is the text case, also when it looks like JSON
        }

        return (expression, new JObj().Set("anyOf", anyOf), check, JsonOnly: true);
    }

    /// <summary>Schema of a union inside a type read by System.Text.Json (a record field, a list item), in the same format as an argument.</summary>
    private JObj StjUnionSchema(INamedTypeSymbol union, HashSet<ITypeSymbol> visiting)
    {
        if (!visiting.Add(union))
        {
            UnionError(union, "recursive union (it contains itself through a list or a field); a schema without $ref references cannot express it");
            return new JObj();
        }

        try
        {
            var leaves = UnionLeaves(union, stj: true);
            if (leaves is null)
            {
                return new JObj();
            }

            var anyOf = new JArr();
            foreach (var leaf in leaves)
            {
                var schema = StjSchema(leaf.Type, nullable: false, visiting, propertyStringEnum: false);
                anyOf.Add(leaf.Kind == 'o' ? WithCase(schema, leaf.Name) : schema);
            }

            return new JObj().Set("anyOf", anyOf);
        }
        finally
        {
            visiting.Remove(union);
        }
    }

    /// <summary>Schema of an object case with the "case" field, the constant case name; in every alternative of a case with derived types, after its own discriminator.</summary>
    private static JObj WithCase(JObj schema, string caseName)
    {
        if (schema.Get("anyOf") is not JArr alternatives)
        {
            return WithConstant(schema, UnionCaseProperty, Name());
        }

        var anyOf = new JArr();
        foreach (var alternative in alternatives.Items.OfType<JObj>())
        {
            anyOf.Add(WithConstant(alternative, UnionCaseProperty, Name(), last: true));
        }

        return new JObj().Set("anyOf", anyOf);

        JObj Name() => new JObj().Set("type", JNode.Str("string")).Set("enum", new JArr().Add(JNode.Str(caseName)));
    }

    /// <summary>Schema of an object with a required field that has one value, the first or the last one; it replaces a field of that name.</summary>
    private static JObj WithConstant(JObj schema, string name, JObj constant, bool last = false)
    {
        var properties = new JObj();
        var required = new JArr();
        if (!last)
        {
            properties.Set(name, constant);
            required.Add(JNode.Str(name));
        }

        if (schema.Get("properties") is JObj existing)
        {
            foreach (var entry in existing.Entries.Where(e => !string.Equals(e.Key, name, StringComparison.OrdinalIgnoreCase)))
            {
                properties.Set(entry.Key, entry.Value);
            }
        }

        if (schema.Get("required") is JArr names)
        {
            foreach (var item in names.Items.Where(i => !(i is JRaw raw && string.Equals(raw.Json, JNode.Quote(name), StringComparison.OrdinalIgnoreCase))))
            {
                required.Add(item);
            }
        }

        if (last)
        {
            properties.Set(name, constant);
            required.Add(JNode.Str(name));
        }

        var result = new JObj().Set("type", JNode.Str("object"));
        foreach (var entry in schema.Entries.Where(e => e.Key is not ("type" or "properties" or "required")))
        {
            result.Set(entry.Key, entry.Value);
        }

        return result.Set("properties", properties).Set("required", required);
    }

    /// <summary>
    /// A union result for the model: an object case with the "case" field first, a simple case as a value, an empty union as null
    /// (a switch over <c>Value</c> without reflection; the cases are types known at compile time).
    /// </summary>
    private string? UnionResult(INamedTypeSymbol union, string variable) =>
        UnionLeaves(union, stj: false) is null ? null : UnionResultArms(union, variable, union);

    private string? UnionResultArms(INamedTypeSymbol union, string variable, INamedTypeSymbol top)
    {
        var name = "r" + (_unionVariables++).ToString(CultureInfo.InvariantCulture);
        var arms = new StringBuilder();
        foreach (var caseType in UnionCaseTypes(union))
        {
            var type = caseType.IsReferenceType ? caseType.WithNullableAnnotation(NullableAnnotation.NotAnnotated) : caseType;
            var plain = NullableUnderlying(type) ?? type;
            string? result;
            if (UnionOf(plain) is { } nested)
            {
                result = UnionResultArms(nested, name, top);
            }
            else
            {
                result = Result(plain, name, top);
                if (result is not null && LeafKind(plain, stj: false, out _) == 'o')
                {
                    result = $"UnionCase({Literal(CaseName(plain))}, {result})";
                }
            }

            if (result is null)
            {
                return null;
            }

            arms.Append(plain.ToDisplayString(TypeFormat)).Append(' ').Append(name).Append(" => (object?)(").Append(result).Append("), ");
        }

        arms.Append("null => null, _ => throw new global::System.InvalidOperationException(\"The union holds a value outside its cases.\")");
        return $"{variable}.Value switch {{ {arms} }}";
    }

    /// <summary>Whether a type read by STJ (fields, items, dictionary values) contains a union; it is then read with Ziarno's classifier.</summary>
    private bool ContainsUnion(ITypeSymbol type, HashSet<ITypeSymbol> visited)
    {
        type = NullableUnderlying(type) ?? type;
        if (UnionOf(type) is not null)
        {
            return true;
        }

        if (type.SpecialType != SpecialType.None || type.TypeKind == TypeKind.Enum || !visited.Add(type))
        {
            return false;
        }

        if (type is IArrayTypeSymbol array)
        {
            return ContainsUnion(array.ElementType, visited);
        }

        if (DictionaryValue(type) is { } value)
        {
            return ContainsUnion(value, visited);
        }

        if ((CollectionElement(type, out _) ?? EnumerableElement(type)) is { } item)
        {
            return ContainsUnion(item, visited);
        }

        // Framework types contain no application unions, so their graphs (Type, Assembly…) are not walked.
        var ns = type.ContainingNamespace?.ToDisplayString() ?? "";
        if (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) || ns.StartsWith("Microsoft.", StringComparison.Ordinal))
        {
            return false;
        }

        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            if (current.GetMembers().Select(MemberOf).OfType<JsonMember>().Any(m => ContainsUnion(m.Type, visited)))
            {
                return true;
            }
        }

        return PolymorphismOf(type) is { } polymorphism && polymorphism.Derived.Any(d => ContainsUnion(d.Type, visited));
    }
}

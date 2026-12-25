using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ziarno.Generators;

/// <summary>
/// Analysis of a <c>[ZiarnoTool]</c> method: the JSON schema, argument reading and the preflight are produced in one recursion over the type.
/// The same reader is chosen for execution and preflight; readers allow their own conversions. Simple types, enumerations and arrays of
/// them are read by <c>GeneratedAIFunction</c> (enumerations always as names); complex types are read by System.Text.Json through the
/// application's context, and the schema then follows its settings (naming policy, enumerations as text or numbers).
/// </summary>
internal sealed partial class ToolAnalyzer
{
    private const string Base = "global::Ziarno.Tools.GeneratedAIFunction";
    private const string JsonValueKind = "global::System.Text.Json.JsonValueKind";
    private static readonly Regex ValidName = new(@"\A[a-zA-Z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat;

    private static readonly SymbolDisplayFormat AnnotatedFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private readonly IMethodSymbol _method;
    private readonly string _toolName;
    private readonly JsonContextInfo? _context;
    private readonly Compilation _compilation;
    private readonly List<DiagnosticInfo> _diagnostics = [];
    private readonly List<TypeInfoField> _infoFields = [];
    private Location? _location;

    private ToolAnalyzer(IMethodSymbol method, string toolName, JsonContextInfo? context, Compilation compilation)
    {
        _method = method;
        _toolName = toolName;
        _context = context;
        _compilation = compilation;
    }

    public static ToolMethod? Analyze(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method || method.ContainingType is not { } type)
        {
            return null;
        }

        var attribute = context.Attributes[0];
        var named = new Dictionary<string, TypedConstant>(StringComparer.Ordinal);
        foreach (var arg in attribute.NamedArguments)
        {
            named[arg.Key] = arg.Value;
        }
        var explicitName = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
        var toolName = explicitName ?? NameWithoutAsync(method);
        var location = method.Locations.FirstOrDefault();
        var diagnostics = new List<DiagnosticInfo>();

        // JSON context: from the method, then from the class ([ZiarnoToolJson]).
        JsonContextInfo? jsonContext = null;
        var contextType = named.TryGetValue("JsonContext", out var c) ? c.Value as INamedTypeSymbol : null;
        if (contextType is null)
        {
            var classAttribute = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Ziarno.Tools.ZiarnoToolJsonAttribute");
            contextType = classAttribute?.ConstructorArguments.FirstOrDefault().Value as INamedTypeSymbol;
        }

        if (contextType is not null)
        {
            if (JsonContextInfo.IsContext(contextType))
            {
                jsonContext = JsonContextInfo.From(contextType);
            }
            else
            {
                diagnostics.Add(DiagnosticInfo.Create(ToolDiagnostics.BadJsonContext, location, toolName, contextType.ToDisplayString()));
            }
        }

        if (!ValidName.IsMatch(toolName))
        {
            diagnostics.Add(DiagnosticInfo.Create(ToolDiagnostics.BadName, location, toolName));
        }

        if (method.IsGenericMethod || AnyGeneric(type))
        {
            diagnostics.Add(DiagnosticInfo.Create(ToolDiagnostics.Generic, location, toolName));
        }

        var description = DescriptionOf(method) ?? (named.TryGetValue("Description", out var d) ? d.Value as string : null);
        if (string.IsNullOrWhiteSpace(description))
        {
            diagnostics.Add(DiagnosticInfo.Create(ToolDiagnostics.NoDescription, location, toolName));
        }

        var fileLocal = IsFileLocal(type);
        var partial = !fileLocal && IsPartialChain(type, cancellationToken);
        if (!partial)
        {
            diagnostics.Add(DiagnosticInfo.Create(fileLocal ? ToolDiagnostics.FileLocal : ToolDiagnostics.NotPartial, location, type.ToDisplayString()));
        }

        if (method.ReturnsVoid && (method.IsAsync || method.PartialImplementationPart?.IsAsync == true))
        {
            diagnostics.Add(DiagnosticInfo.Create(ToolDiagnostics.AsyncVoid, location, toolName));
        }

        if (TakenMember(method) is { } taken)
        {
            diagnostics.Add(DiagnosticInfo.Create(ToolDiagnostics.MemberNameTaken, location, toolName, taken.Member, type.ToDisplayString(), taken.Reason));
        }

        if (OtherOverload(method, context) is { } other)
        {
            diagnostics.Add(DiagnosticInfo.Create(ToolDiagnostics.OtherOverload, location, toolName, other.ToDisplayString(), method.ToDisplayString()));
        }

        if (OverriddenToolWithOtherFlags(method, attribute) is { } overridden)
        {
            diagnostics.Add(DiagnosticInfo.Create(ToolDiagnostics.OverrideFlags, location, toolName, method.ToDisplayString(), overridden.Method.ToDisplayString(), overridden.Flags));
        }

        var baseClass = context.SemanticModel.Compilation.GetTypeByMetadataName("Ziarno.Tools.GeneratedAIFunction");
        var analyzer = new ToolAnalyzer(method, toolName, jsonContext, context.SemanticModel.Compilation)
        {
            _location = location,
            _unionHelpers = baseClass?.GetMembers("ReadUnion").Length is null or > 0,
            _jsonChecks = baseClass?.GetMembers("CheckJson").Length is null or > 0,
        };
        analyzer._diagnostics.AddRange(diagnostics);
        var (schema, body, preflight, preflightReads, isAsync) = diagnostics.Any(x => x.IsError && x.Id is "ZTG006" or "ZTG005")
            ? ("{}", "", "", false, false)
            : analyzer.Build(cancellationToken);

        return new ToolMethod(
            TypeKey: type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            Namespace: type.ContainingNamespace is { IsGlobalNamespace: false } ns
                ? ns.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted))
                : null,
            TypeHeaders: TypeHeaders(type),
            TypeDisplay: type.ToDisplayString(TypeFormat),
            TypeIsPartial: partial,
            MethodName: method.Name,
            IsStatic: method.IsStatic,
            FactoryModifiers: Accessibility(method.DeclaredAccessibility) + (method.IsStatic ? " static" : ""),
            ClassName: "__ZiarnoTool_" + method.Name,
            FactoryName: FactoryName(method),
            ToolName: toolName,
            Description: description ?? "",
            Writes: Flag(attribute, "Writes"),
            Trusted: Flag(attribute, "Trusted"),
            Schema: schema,
            InfoFields: analyzer._infoFields.ToImmutableArray(),
            Body: body,
            PreflightBody: baseClass?.GetMembers("PreflightArgumentsCore").OfType<IMethodSymbol>().Any(m => m.IsVirtual && m.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Protected) == true
                ? preflight : "",
            PreflightReadsArguments: preflightReads,
            Shapes: analyzer.ShapesJson,
            IsAsync: isAsync,
            Diagnostics: analyzer._diagnostics.ToImmutableArray(),
            Location: LocationInfo.From(location));
    }

    private static string NameWithoutAsync(IMethodSymbol method) =>
        IsAwaitable(method.ReturnType) && method.Name.Length > 5 && method.Name.EndsWith("Async", StringComparison.Ordinal)
            ? method.Name.Substring(0, method.Name.Length - 5)
            : method.Name;

    private static string FactoryName(IMethodSymbol method) => NameWithoutAsync(method) + "Tool";

    /// <summary>A generated member that cannot be added to the class, because something else there has its name.</summary>
    private static (string Member, string Reason)? TakenMember(IMethodSymbol method)
    {
        var type = method.ContainingType;
        var factory = FactoryName(method);
        foreach (var name in new[] { factory, "ZiarnoTools" })
        {
            if (type.Name == name)
            {
                return (name + "()", "a member cannot have the name of its class; rename the class");
            }

            // A method with parameters or type parameters is only an overload.
            if (type.GetMembers(name).Any(m => m is not IMethodSymbol { Parameters.Length: > 0 } and not IMethodSymbol { Arity: > 0 }))
            {
                return (name + "()", "the class already has a member with this name; rename one of them");
            }
        }

        var other = type.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(m => !SameMethod(m, method)
            && ToolAttribute(m) is not null && FactoryName(m) == factory);
        return other is null ? null : (factory + "()", $"the tool method {other.ToDisplayString()} would get the same one; give each tool method its own name");
    }

    /// <summary>
    /// The method that C# selects for a call with arguments of exactly the declared types, when it is not the tool method. Checked with the
    /// compiler itself, because exact types are not always enough: an override yields to an overload declared in the same class.
    /// </summary>
    private static IMethodSymbol? OtherOverload(IMethodSymbol method, GeneratorAttributeSyntaxContext context)
    {
        var hasOverloads = false;
        for (var type = method.ContainingType; type is not null && !hasOverloads; type = type.BaseType)
        {
            hasOverloads = type.GetMembers(method.Name).OfType<IMethodSymbol>().Any(m => !SameMethod(m, method));
        }

        if (!hasOverloads || method.IsGenericMethod || AnyGeneric(method.ContainingType) || method.Parameters.Any(p => p.RefKind != RefKind.None))
        {
            return null;
        }

        var target = method.ContainingType.ToDisplayString(TypeFormat);
        // Values from a delegate call: default(int) would be a constant, which converts to other types too.
        var call = SyntaxFactory.ParseExpression(
            $"{(method.IsStatic ? target : $"default({target})")}.{Escape(method.Name)}({string.Join(", ", method.Parameters.Select(p => $"default(global::System.Func<{p.Type.ToDisplayString(TypeFormat)}>)()"))})");
        var position = ((MethodDeclarationSyntax)context.TargetNode).Identifier.SpanStart;
        return context.SemanticModel.GetSpeculativeSymbolInfo(position, call, SpeculativeBindingOption.BindAsExpression).Symbol is IMethodSymbol selected
            && !SameMethod(selected, method) ? selected : null;
    }

    /// <summary>The nearest tool method that this one overrides, also through overrides without the attribute, when its flags differ.</summary>
    private static (IMethodSymbol Method, string Flags)? OverriddenToolWithOtherFlags(IMethodSymbol method, AttributeData attribute)
    {
        for (var overridden = method.OverriddenMethod; overridden is not null; overridden = overridden.OverriddenMethod)
        {
            if (ToolAttribute(overridden) is { } other)
            {
                var different = new[] { "Writes", "Trusted" }.Where(flag => Flag(attribute, flag) != Flag(other, flag)).ToArray();
                if (different.Length > 0)
                {
                    return (overridden, string.Join(" and ", different));
                }
            }
        }

        return null;
    }

    private static AttributeData? ToolAttribute(IMethodSymbol method) =>
        method.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "Ziarno.Tools.ZiarnoToolAttribute");

    private static bool Flag(AttributeData attribute, string name) => attribute.NamedArguments.Any(a => a.Key == name && a.Value.Value is true);

    private static bool SameMethod(IMethodSymbol first, IMethodSymbol second)
    {
        return SymbolEqualityComparer.Default.Equals(Root(first), Root(second));

        static IMethodSymbol Root(IMethodSymbol method)
        {
            method = method.PartialDefinitionPart ?? method;
            while (method.OverriddenMethod is { } overridden)
            {
                method = overridden;
            }

            return method;
        }
    }

    private (string Schema, string Body, string Preflight, bool PreflightReads, bool IsAsync) Build(CancellationToken cancellationToken)
    {
        var properties = new JObj();
        var required = new JArr();
        var body = new StringBuilder();
        var preflight = new StringBuilder();
        var preflightReads = false;
        var arguments = new List<string>();
        for (var i = 0; i < _method.Parameters.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parameter = _method.Parameters[i];
            var local = "p" + i.ToString(CultureInfo.InvariantCulture);
            _location = parameter.Locations.FirstOrDefault() ?? _location;
            if (parameter.RefKind != RefKind.None)
            {
                Error(ToolDiagnostics.UnsupportedParameter, parameter.Name, "ref/out/in parameters make no sense for arguments from JSON");
                continue;
            }

            // A null default in nullable-oblivious code also permits an explicit null argument.
            var explicitNull = parameter.Type.IsReferenceType && parameter.HasExplicitDefaultValue && parameter.ExplicitDefaultValue is null;
            var nullByDefault = explicitNull && parameter.Type.NullableAnnotation == NullableAnnotation.None;
            var parameterType = nullByDefault ? parameter.Type.WithNullableAnnotation(NullableAnnotation.Annotated) : parameter.Type;
            arguments.Add(nullByDefault ? local + "!" : local);
            var special = SpecialArgument(parameterType);
            if (special is not null)
            {
                body.Append(parameterType.ToDisplayString(AnnotatedFormat)).Append(' ').Append(local).Append(" = ").Append(special).AppendLine(";");
                continue;
            }

            var nameLiteral = Literal(parameter.Name);
            var element = "a" + i.ToString(CultureInfo.InvariantCulture);
            var value = Value(parameterType, element, nameLiteral, 0);
            if (value is null)
            {
                continue;
            }

            var schema = new JObj();
            if (DescriptionOf(parameter) is { } description)
            {
                schema.Set("description", JNode.Str(description));
            }

            Merge(schema, value.Value.Schema);
            string fallback;
            if (parameter.HasExplicitDefaultValue)
            {
                var suppressedNull = explicitNull && parameterType.NullableAnnotation == NullableAnnotation.NotAnnotated;
                if (!suppressedNull && DefaultJson(parameter.Type, parameter.ExplicitDefaultValue) is { } json)
                {
                    schema.Set("default", json);
                }

                fallback = DefaultLiteral(parameter.Type, parameter.ExplicitDefaultValue) + (suppressedNull ? "!" : "");
            }
            else
            {
                required.Add(JNode.Str(parameter.Name));
                fallback = $"throw MissingArgument(Name, {nameLiteral})";
            }

            properties.Set(parameter.Name, schema);
            // The declared type, not var: a reader returns an array for IReadOnlyList<T>, and the call would then prefer an overload with T[].
            body.Append(parameterType.ToDisplayString(AnnotatedFormat)).Append(' ').Append(local).Append(" = TryGetArgument(arguments, ").Append(nameLiteral).Append(", out var ").Append(element)
                .Append(") ? ").Append(value.Value.Expression).Append(" : ").Append(fallback).AppendLine(";");
            if (value.Value is { Preflight: { } jsonCheck, JsonOnly: true })
            {
                preflight.Append("if (TryGetJsonArgument(arguments, ").Append(nameLiteral).Append(", out var ").Append(element)
                    .Append(")) { ").Append(jsonCheck).AppendLine(" }");
            }
            else if (value.Value.Preflight is { } check)
            {
                preflightReads = true;
                preflight.Append("if (TryGetPreflightArgument(arguments, ").Append(nameLiteral).Append(", v0, out var ").Append(element)
                    .Append(")) { ").Append(check).Append(" }");
                if (!parameter.HasExplicitDefaultValue)
                    preflight.Append(" else { throw MissingArgument(Name, ").Append(nameLiteral).Append("); }");
                preflight.AppendLine();
            }
        }

        _location = _method.Locations.FirstOrDefault();
        var root = new JObj().Set("type", JNode.Str("object")).Set("properties", properties);
        if (required.Items.Count > 0)
        {
            root.Set("required", required);
        }

        var target = _method.IsStatic ? _method.ContainingType.ToDisplayString(TypeFormat) : "_target";
        var call = $"{target}.{Escape(_method.Name)}({string.Join(", ", arguments)})";
        var isAsync = AppendCall(body, call);
        return (root.ToString(), body.ToString(), preflight.ToString(), preflightReads, isAsync);
    }

    /// <summary>Calls the method and converts the result to a value for the model; true for an <c>async</c> method (the result must be awaited).</summary>
    private bool AppendCall(StringBuilder body, string call)
    {
        var returnType = _method.ReturnType;
        var awaited = AwaitedType(returnType, out var isAwaitable);
        if (isAwaitable)
        {
            if (awaited is null)
            {
                body.Append("await ").Append(call).AppendLine(".ConfigureAwait(false);").AppendLine("return null;");
                return true;
            }

            var result = Result(awaited, "result");
            if (result is not null)
            {
                body.Append("var result = await ").Append(call).AppendLine(".ConfigureAwait(false);").Append("return ").Append(result).AppendLine(";");
            }

            return true;
        }

        if (returnType.SpecialType == SpecialType.System_Void)
        {
            body.Append(call).AppendLine(";").AppendLine("return new global::System.Threading.Tasks.ValueTask<object?>((object?)null);");
            return false;
        }

        var plain = Result(returnType, "result");
        if (plain is not null)
        {
            body.Append("var result = ").Append(call).AppendLine(";")
                .Append("return new global::System.Threading.Tasks.ValueTask<object?>(").Append(plain).AppendLine(");");
        }

        return false;
    }

    /// <summary>Expression with the result for the model (text, a JSON element or MEAI content), without reflection-based JSON options.</summary>
    private string? Result(ITypeSymbol type, string variable, ITypeSymbol? via = null)
    {
        if (type.SpecialType == SpecialType.System_String)
        {
            return variable;
        }

        if (IsPassThrough(type))
        {
            return variable;
        }

        if (NullableUnderlying(type) is { } inner)
        {
            // T? of a struct: a simple type, JsonElement or a struct from the context, unwrapped with .Value.
            var innerResult = IsPassThrough(inner) ? $"{variable}.Value" : PrimitiveResult(inner, variable + ".Value");
            if (innerResult is null && UnionOf(inner) is { } innerUnion)
            {
                innerResult = UnionResult(innerUnion, $"({variable}.Value)");
                if (innerResult is null)
                {
                    return null;
                }
            }
            else if (innerResult is null)
            {
                if (Unsupported(inner) is { } unsupportedInner)
                {
                    Error(ToolDiagnostics.UnsupportedReturn, type.ToDisplayString(), unsupportedInner);
                    return null;
                }

                if (inner.SpecialType == SpecialType.None && InfoField(inner, via) is { } innerField)
                {
                    innerResult = $"JsonResult({variable}.Value, {innerField})";
                }
                else if (inner.SpecialType != SpecialType.None)
                {
                    Error(ToolDiagnostics.UnsupportedReturn, type.ToDisplayString(), "return string, a simple type, AIContent, JsonElement or a type from the JSON context");
                    return null;
                }
            }

            return innerResult is null ? null : $"{variable} is null ? null : (object?){innerResult}";
        }

        if (PrimitiveResult(type, variable) is { } primitive)
        {
            return primitive;
        }

        if (UnionOf(type) is { } union)
        {
            return UnionResult(union, variable);
        }

        if (type.SpecialType == SpecialType.System_Object || type.TypeKind is TypeKind.Dynamic or TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.TypeParameter or TypeKind.Delegate)
        {
            Error(ToolDiagnostics.UnsupportedReturn, type.ToDisplayString(), "return string, a simple type, AIContent, JsonElement or a type from the JSON context");
            return null;
        }

        if (IsAsyncEnumerable(type))
        {
            Error(ToolDiagnostics.UnsupportedReturn, type.ToDisplayString(), "IAsyncEnumerable is not supported; collect the result into a list or an array");
            return null;
        }

        var field = InfoField(type, via);
        return field is null ? null : $"JsonResult({variable}, {field})";
    }

    private static string? PrimitiveResult(ITypeSymbol type, string variable)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            return $"{variable}.ToString()";
        }

        return type.SpecialType switch
        {
            SpecialType.System_Boolean => $"BooleanResult({variable})",
            SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_Int32 or SpecialType.System_Int64 => $"NumberResult((long){variable})",
            SpecialType.System_Byte or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64 => $"NumberResult((ulong){variable})",
            SpecialType.System_Single => $"NumberResult((float){variable})",
            SpecialType.System_Double => $"NumberResult((double){variable})",
            SpecialType.System_Decimal => $"NumberResult({variable})",
            SpecialType.System_DateTime => $"{variable}.ToString(\"O\", global::System.Globalization.CultureInfo.InvariantCulture)",
            _ => type.ToDisplayString() switch
            {
                "System.Guid" => $"{variable}.ToString()",
                "System.DateTimeOffset" => $"{variable}.ToString(\"O\", global::System.Globalization.CultureInfo.InvariantCulture)",
                "System.DateOnly" => $"{variable}.ToString(\"yyyy-MM-dd\", global::System.Globalization.CultureInfo.InvariantCulture)",
                "System.TimeOnly" => $"{variable}.ToString(\"HH:mm:ss.FFFFFFF\", global::System.Globalization.CultureInfo.InvariantCulture)",
                _ => null,
            },
        };
    }

    private static string? SpecialArgument(ITypeSymbol parameterType)
    {
        // Keep context, service and cancellation parameters out of the model schema.
        var type = NullableUnderlying(parameterType) ?? parameterType;
        var optional = parameterType.NullableAnnotation == NullableAnnotation.Annotated;
        return type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None)) switch
        {
            "Ziarno.Tools.ToolContext" => optional ? "FindToolContext(arguments)" : "GetToolContext(arguments)",
            "System.Threading.CancellationToken" => "cancellationToken",
            "Microsoft.Extensions.AI.AIFunctionArguments" => "arguments",
            "System.IServiceProvider" => optional ? "arguments.Services" : "GetServices(arguments, Name)",
            _ => null,
        };
    }

    /// <summary>
    /// Code that reads a value of the type from a JSON element, the schema of that value and the code that checks it before the call; null for
    /// an unsupported type (diagnostic added). <c>JsonOnly</c>: System.Text.Json reads the value, so the check covers only what <c>CheckJson</c> judges.
    /// </summary>
    private (string Expression, JObj Schema, string? Preflight, bool JsonOnly)? Value(ITypeSymbol type, string element, string name, int depth, ITypeSymbol? via = null)
    {
        if (NullableUnderlying(type) is { } inner)
        {
            var value = Value(inner, element, name, depth, via);
            if (value is null)
            {
                return null;
            }

            return ($"({element}.ValueKind == {JsonValueKind}.Null ? ({inner.ToDisplayString(TypeFormat)}?)null : {value.Value.Expression})", Nullable(value.Value.Schema),
                value.Value.Preflight is { } check ? $"if ({element}.ValueKind != {JsonValueKind}.Null) {{ {check} }}" : null, value.Value.JsonOnly);
        }

        if (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            var value = Value(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), element, name, depth, via);
            if (value is null)
            {
                return null;
            }

            return ($"({element}.ValueKind == {JsonValueKind}.Null ? null : {value.Value.Expression})", Nullable(value.Value.Schema),
                value.Value.Preflight is { } check ? $"if ({element}.ValueKind != {JsonValueKind}.Null) {{ {check} }}" : null, value.Value.JsonOnly);
        }

        if (Primitive(type, element, name) is { } primitive)
        {
            return (primitive.Expression, primitive.Schema, type.ToDisplayString() == "System.Text.Json.JsonElement" ? null : "_ = " + primitive.Expression + ";", JsonOnly: false);
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            var read = $"ReadEnum<{type.ToDisplayString(TypeFormat)}>({element}, {name})";
            return (read, EnumSchema(type, asStrings: true, memberNames: false), "_ = " + read + ";", JsonOnly: false);
        }

        if (UnionOf(type) is { } union)
        {
            return UnionValue(union, element, name, depth);
        }

        if (Unsupported(type) is { } reason)
        {
            Error(ToolDiagnostics.UnsupportedParameter, name.Trim('"'), reason);
            return null;
        }

        // Collection: Ziarno reads the items when they are simple types or types from the context; the context reads the whole collection if it has it.
        if (CollectionElement(type, out var collection) is { } item)
        {
            var itemIsSimple = IsSimple(item);
            if (itemIsSimple || _context?.Contains(type) != true)
            {
                var x = "x" + depth.ToString(CultureInfo.InvariantCulture);
                var m = "m" + depth.ToString(CultureInfo.InvariantCulture);
                var itemValue = Value(item, x, m, depth + 1, via);
                if (itemValue is null)
                {
                    return null;
                }

                var itemType = item.ToDisplayString(AnnotatedFormat);
                var read = $"ReadArray<{itemType}>({element}, {name}, static ({x}, {m}) => {itemValue.Value.Expression})";
                var expression = collection == CollectionKind.List ? $"new global::System.Collections.Generic.List<{itemType}>({read})" : read;
                var scope = "v" + depth.ToString(CultureInfo.InvariantCulture);
                var childScope = "v" + (depth + 1).ToString(CultureInfo.InvariantCulture);
                var check = $"PreflightArray({element}, {name}, {scope}, static ({x}, {m}, {childScope}) => {{ {itemValue.Value.Preflight ?? ""} }});";
                return (expression, new JObj().Set("type", JNode.Str("array")).Set("items", itemValue.Value.Schema), check, JsonOnly: false);
            }
        }

        var field = InfoField(type, via);
        if (field is null)
        {
            return null;
        }

        // A type with a union inside (a record field, a list item): STJ reads it with a classifier that selects the case by the "case" field.
        var reader = _unionHelpers && ContainsUnion(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default)) ? "ReadJsonWithUnions" : "ReadJson";
        var schema = StjSchema(type, nullable: false, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default), propertyStringEnum: false);
        var jsonCheck = JsonCheck(type, element, name);
        return jsonCheck is null
            ? ($"{reader}({element}, {name}, {field})", schema, null, JsonOnly: true)
            : ($"{reader}({JsonCheckCall(type, element, name)}, {name}, {field})", schema, jsonCheck, JsonOnly: true);
    }

    private static (string Expression, JObj Schema)? Primitive(ITypeSymbol type, string element, string name)
    {
        JObj Type(string json, string? format = null)
        {
            var schema = new JObj().Set("type", JNode.Str(json));
            return format is null ? schema : schema.Set("format", JNode.Str(format));
        }

        string Int(string type) => $"({type})ReadInt64({element}, {name}, {type}.MinValue, {type}.MaxValue)";

        return type.SpecialType switch
        {
            SpecialType.System_String => ($"ReadString({element}, {name})", Type("string")),
            SpecialType.System_Boolean => ($"ReadBoolean({element}, {name})", Type("boolean")),
            SpecialType.System_SByte => (Int("sbyte"), Type("integer")),
            SpecialType.System_Byte => (Int("byte"), Type("integer")),
            SpecialType.System_Int16 => (Int("short"), Type("integer")),
            SpecialType.System_UInt16 => (Int("ushort"), Type("integer")),
            SpecialType.System_Int32 => (Int("int"), Type("integer")),
            SpecialType.System_UInt32 => (Int("uint"), Type("integer")),
            SpecialType.System_Int64 => ($"ReadInt64({element}, {name}, long.MinValue, long.MaxValue)", Type("integer")),
            SpecialType.System_UInt64 => ($"ReadUInt64({element}, {name}, ulong.MaxValue)", Type("integer")),
            // Casting 1e39 to float gives infinity without an exception. The check is in the generated code, because an older Ziarno has no separate reader.
            SpecialType.System_Single => ($"(ReadDouble({element}, {name}) is var {element}f && float.IsFinite((float){element}f) ? (float){element}f : throw new global::System.ArgumentOutOfRangeException({name}, \"The argument is outside the range of float.\"))", Type("number")),
            SpecialType.System_Double => ($"ReadDouble({element}, {name})", Type("number")),
            SpecialType.System_Decimal => ($"ReadDecimal({element}, {name})", Type("number")),
            SpecialType.System_DateTime => ($"ReadDateTime({element}, {name})", Type("string", "date-time")),
            _ => type.ToDisplayString() switch
            {
                "System.Guid" => ($"ReadGuid({element}, {name})", Type("string", "uuid")),
                "System.DateTimeOffset" => ($"ReadDateTimeOffset({element}, {name})", Type("string", "date-time")),
                "System.DateOnly" => ($"ReadDateOnly({element}, {name})", Type("string", "date")),
                "System.TimeOnly" => ($"ReadTimeOnly({element}, {name})", Type("string", "time")),
                "System.Text.Json.JsonElement" => ($"{element}.Clone()", new JObj()),
                _ => ((string, JObj)?)null,
            },
        };
    }

    /// <summary>Simple types and enumerations; Ziarno reads them without a JSON context.</summary>
    private static bool IsSimple(ITypeSymbol type)
    {
        var inner = NullableUnderlying(type) ?? type;
        return inner.TypeKind == TypeKind.Enum || Primitive(inner, "e", "n") is not null;
    }

    private static string? Unsupported(ITypeSymbol type) => type switch
    {
        { SpecialType: SpecialType.System_Object } => "type object has no schema; use a concrete type or JsonElement",
        { TypeKind: TypeKind.Dynamic } => "dynamic has no schema",
        { TypeKind: TypeKind.Pointer or TypeKind.FunctionPointer } => "pointers cannot be passed through JSON",
        { TypeKind: TypeKind.Delegate } => "a delegate cannot be passed through JSON",
        { TypeKind: TypeKind.TypeParameter } => "a type parameter; the schema must be known at compile time",
        { IsRefLikeType: true } => "a ref struct type (Span) cannot be passed through JSON",
        { SpecialType: SpecialType.System_Char or SpecialType.System_IntPtr or SpecialType.System_UIntPtr } => "unsupported type; use string or a number",
        _ when type.ToDisplayString() is "System.TimeSpan" or "System.Uri" => "type not supported by Ziarno's reader; use string",
        _ => null,
    };

    /// <summary><c>JsonTypeInfo</c> field from the application's context for a complex type; null when there is no context or the type is not in it (diagnostic added).</summary>
    private string? InfoField(ITypeSymbol type, ITypeSymbol? via = null)
    {
        var display = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(TypeFormat);
        if (_context is null)
        {
            Error(ToolDiagnostics.NeedsJsonContext, type.ToDisplayString());
            return null;
        }

        // A union case: it is enough that the context has the union, because the STJ generator then also creates the types of its cases.
        if (!_context.Contains(type) && (via is null || !_context.Contains(via)))
        {
            Error(ToolDiagnostics.NotInJsonContext, _context.Symbol.ToDisplayString(), type.ToDisplayString());
            return null;
        }

        var existing = _infoFields.FirstOrDefault(f => f.Type == display);
        if (existing is not null)
        {
            return existing.Name;
        }

        var field = new TypeInfoField("Info" + _infoFields.Count.ToString(CultureInfo.InvariantCulture), display, _context.Display);
        _infoFields.Add(field);
        return field.Name;
    }

    /// <summary>Schema of a type read by System.Text.Json with the application's context (properties, required fields, names after the policy).</summary>
    private JObj StjSchema(ITypeSymbol type, bool nullable, HashSet<ITypeSymbol> visiting, bool propertyStringEnum)
    {
        if (NullableUnderlying(type) is { } inner)
        {
            return StjSchema(inner, nullable: true, visiting, propertyStringEnum);
        }

        var plain = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        JObj schema;
        if (plain.TypeKind == TypeKind.Enum && (propertyStringEnum || !IsConverted(plain)))
        {
            var asStrings = propertyStringEnum || _context?.ReadsAsString(plain) == true || HasStringEnumConverter(plain);
            schema = EnumSchema(plain, asStrings, memberNames: true);
        }
        else if (!IsConverted(plain) && Primitive(plain, "e", "n") is { } primitive)
        {
            schema = primitive.Schema;
        }
        else if (UnionOf(plain) is { } union)
        {
            schema = StjUnionSchema(union, visiting);
        }
        else if (IsConverted(plain))
        {
            schema = new JObj();   // only the converter of the application knows the JSON shape: no constraints, as in AIFunctionFactory
        }
        else if (StjScalar(plain) is { } scalar)
        {
            schema = scalar;
        }
        else if (DictionaryValue(plain) is { } value)
        {
            if (!visiting.Add(plain))
            {
                schema = new JObj().Set("type", JNode.Str("object"));
            }
            else
            {
                try
                {
                    schema = new JObj().Set("type", JNode.Str("object"))
                        .Set("additionalProperties", StjSchema(value, value.IsReferenceType && value.NullableAnnotation == NullableAnnotation.Annotated, visiting, false));
                }
                finally
                {
                    visiting.Remove(plain);
                }
            }
        }
        else if ((CollectionElement(plain, out _) ?? EnumerableElement(plain)) is { } item)
        {
            // For STJ every collection (HashSet, ImmutableArray, Queue…) is a JSON array, not an object with Count.
            if (!visiting.Add(plain))
            {
                schema = new JObj().Set("type", JNode.Str("array"));
            }
            else
            {
                try
                {
                    schema = new JObj().Set("type", JNode.Str("array"))
                        .Set("items", StjSchema(item, item.IsReferenceType && item.NullableAnnotation == NullableAnnotation.Annotated, visiting, false));
                }
                finally
                {
                    visiting.Remove(plain);
                }
            }
        }
        else if (!visiting.Add(plain))
        {
            schema = new JObj().Set("type", JNode.Str("object"));   // recursive type; not expanded endlessly
        }
        else
        {
            try
            {
                schema = ObjectSchema(plain, visiting);
            }
            finally
            {
                visiting.Remove(plain);
            }
        }

        return nullable ? Nullable(schema) : schema;
    }

    /// <summary>
    /// An object; with a discriminator <c>anyOf</c> of the derived types, and of the type itself when it can be read without one. Every alternative is
    /// a whole object with the discriminator as its first field: System.Text.Json reads it only there, and strict schemas allow nothing next to <c>anyOf</c>.
    /// </summary>
    private JObj ObjectSchema(ITypeSymbol type, HashSet<ITypeSymbol> visiting)
    {
        if (PolymorphismOf(type) is not { } polymorphism)
        {
            return MembersSchema(type, visiting);
        }

        var anyOf = new JArr();
        foreach (var (derivedType, name) in polymorphism.Derived)
        {
            var constant = new JObj().Set("type", JNode.Str(name is string ? "string" : "integer")).Set("enum", new JArr().Add(Constant(name)));
            anyOf.Add(WithConstant(MembersSchema(derivedType, visiting), polymorphism.Discriminator, constant));
        }

        if (!type.IsAbstract && !polymorphism.Derived.Any(d => SymbolEqualityComparer.Default.Equals(d.Type, type)))
        {
            anyOf.Add(MembersSchema(type, visiting));
        }

        return new JObj().Set("anyOf", anyOf);
    }

    private JObj MembersSchema(ITypeSymbol type, HashSet<ITypeSymbol> visiting)
    {
        var properties = new JObj();
        var required = new JArr();
        foreach (var (property, parameter, jsonName, isRequired, hasDefault) in JsonMembers(type))
        {
            var schema = new JObj();
            if ((DescriptionOf(property.Symbol) ?? (parameter is null ? null : DescriptionOf(parameter))) is { } description)
            {
                schema.Set("description", JNode.Str(description));
            }

            // Allow null in nullable-oblivious code. A default alone does not override an explicit non-nullable annotation.
            var nullByDefault = hasDefault && property.Type.IsReferenceType && parameter!.ExplicitDefaultValue is null;
            // A constructor can accept null and store a non-null fallback in a get-only property.
            var input = parameter is not null && (!type.IsValueType || IsMarkedConstructor((IMethodSymbol)parameter.ContainingSymbol))
                ? parameter.Type : property.Type;
            var nullable = input.IsReferenceType && (input.NullableAnnotation == NullableAnnotation.Annotated
                || (nullByDefault && input.NullableAnnotation == NullableAnnotation.None));
            var custom = IsConverted(property.Symbol, property.Type);
            Merge(schema, custom ? new JObj() : StjSchema(property.Type, nullable, visiting, HasStringEnumConverter(property.Symbol)));
            if (!custom && hasDefault && (nullable || !nullByDefault)
                && DefaultJson(parameter!.Type, parameter.ExplicitDefaultValue, stjEnums: true, propertyStringEnum: HasStringEnumConverter(property.Symbol)) is { } json)
            {
                schema.Set("default", json);
            }

            properties.Set(jsonName, schema);
            if (isRequired)
            {
                required.Add(JNode.Str(jsonName));
            }
        }

        var result = new JObj().Set("type", JNode.Str("object")).Set("properties", properties);
        return required.Items.Count > 0 ? result.Set("required", required) : result;
    }

    /// <summary>A property or a field of an object read by System.Text.Json. <paramref name="settable"/>: the serializer can assign it.</summary>
    private sealed class JsonMember(ISymbol symbol, ITypeSymbol type, bool settable)
    {
        public ISymbol Symbol { get; } = symbol;

        public ITypeSymbol Type { get; } = type;

        public bool Settable { get; } = settable;
    }

    /// <summary>The member as the serializer sees it: public ones (fields only with <c>IncludeFields</c>) and those with <c>[JsonInclude]</c>; null for the rest.</summary>
    private JsonMember? MemberOf(ISymbol symbol)
    {
        var isPublic = symbol.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public;
        var included = HasAttribute(symbol, "System.Text.Json.Serialization.JsonIncludeAttribute");
        return symbol switch
        {
            { IsStatic: true } or IFieldSymbol { AssociatedSymbol: not null } => null,
            IPropertySymbol { IsIndexer: false } property when isPublic || included => new(property, property.Type,
                property.SetMethod is { } setter && (included || setter.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public)),
            IFieldSymbol field when included || (isPublic && _context?.IncludesFields == true) => new(field, field.Type, !field.IsReadOnly),
            _ => null,
        };
    }

    /// <summary>Members of an object read by System.Text.Json, with the constructor parameter that sets them.</summary>
    private IEnumerable<(JsonMember Property, IParameterSymbol? Parameter, string JsonName, bool Required, bool HasDefault)> JsonMembers(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { IsTupleType: true, TupleUnderlyingType: { } tuple })
        {
            type = tuple;   // JSON has Item1, Item2…, not the names from the code
        }

        var constructor = JsonConstructor(type);
        var parameters = constructor?.Parameters ?? ImmutableArray<IParameterSymbol>.Empty;
        // STJ creates a struct without [JsonConstructor] with its default constructor and then sets the properties, so it does not know the
        // default values of the parameters. A parameter whose default is not the zero value is therefore required.
        var ignoresDefaults = type.IsValueType && constructor is not null && !IsMarkedConstructor(constructor);
        // As in System.Text.Json: a JSON name belongs to the most derived member that has it, unless that member is ignored, so a member hidden by
        // "new" is read too when it has a name of its own.
        var jsonNames = new HashSet<string>(StringComparer.Ordinal);
        var seen = new Dictionary<string, JsonMember>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var member in current.GetMembers().Select(MemberOf).OfType<JsonMember>())
            {
                var property = member.Symbol;
                var hidden = seen.TryGetValue(property.Name, out var other);
                if (!hidden)
                {
                    seen.Add(property.Name, member);
                }

                if (IsIgnored(property, always: true)
                    || (hidden && IsVirtual(property) && IsVirtual(other!.Symbol) && IsIgnored(other.Symbol, always: true)
                        && SymbolEqualityComparer.Default.Equals(other.Type, member.Type)))
                {
                    continue;
                }

                var parameter = parameters.FirstOrDefault(p => string.Equals(p.Name, property.Name, StringComparison.OrdinalIgnoreCase)
                    && IsSameAtRunTime(p.Type, member.Type));
                var jsonName = PropertyName(property)
                    ?? ((OwnNaming(property) ?? OwnNaming(type)) is { } naming ? JsonContextInfo.ConvertName(property.Name, naming) : _context?.ConvertName(property.Name))
                    ?? property.Name;
                if (!jsonNames.Add(jsonName) || IsIgnored(property))
                {
                    continue;
                }

                var hasDefault = parameter is { HasExplicitDefaultValue: true } && (!ignoresDefaults || IsZeroValue(parameter));
                yield return (member, parameter, jsonName,
                    (parameter is not null && !hasDefault) || IsRequiredMember(property),
                    hasDefault);
            }
        }
    }

    /// <summary>Whether two types differ at most in what only the compiler sees, such as the names of tuple fields.</summary>
    private bool IsSameAtRunTime(ITypeSymbol first, ITypeSymbol second) => _compilation.ClassifyCommonConversion(first, second).IsIdentity;

    private static bool IsVirtual(ISymbol member) => member.IsVirtual || member.IsAbstract || member.IsOverride;

    private static bool IsZeroValue(IParameterSymbol parameter) =>
        parameter.ExplicitDefaultValue is not { } value
        || (NullableUnderlying(parameter.Type) is null && value.GetType().IsValueType && value.Equals(Activator.CreateInstance(value.GetType())));

    /// <summary>A member without which System.Text.Json itself refuses the object: <c>required</c> or <c>[JsonRequired]</c>.</summary>
    private static bool IsRequiredMember(ISymbol member) =>
        member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }
        || HasAttribute(member, "System.Text.Json.Serialization.JsonRequiredAttribute");

    private static bool HasAttribute(ISymbol symbol, string name) => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == name);

    private static bool IsMarkedConstructor(IMethodSymbol constructor) =>
        HasAttribute(constructor, "System.Text.Json.Serialization.JsonConstructorAttribute");

    /// <summary>Constructor that System.Text.Json will use: the one with <c>[JsonConstructor]</c>, the public parameterless one, or the only public one.</summary>
    private static IMethodSymbol? JsonConstructor(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named)
        {
            return null;
        }

        var constructors = named.InstanceConstructors.Where(c => !c.IsImplicitlyDeclared || c.Parameters.Length == 0).ToList();
        var marked = constructors.FirstOrDefault(IsMarkedConstructor);
        if (marked is not null)
        {
            return marked;
        }

        // The implicit parameterless constructor of a struct (record struct) says nothing about the fields; the one with parameters does.
        var publicOnes = named.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public && !(named.IsValueType && c.IsImplicitlyDeclared))
            .ToList();
        if (publicOnes.Any(c => c.Parameters.Length == 0))
        {
            return null;
        }

        var parameterized = publicOnes.Where(c => !IsCopyConstructor(c, named)).ToList();
        return parameterized.Count == 1 ? parameterized[0] : null;
    }

    private static bool IsCopyConstructor(IMethodSymbol constructor, INamedTypeSymbol type) =>
        constructor.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, type);

    /// <summary>
    /// System.Text.Json does not read the member under its name: <c>[JsonIgnore]</c> (always or when reading) or <c>[JsonExtensionData]</c>.
    /// <paramref name="always"/>: only a member ignored in both directions, which leaves its name to the member that it hides.
    /// </summary>
    private static bool IsIgnored(ISymbol property, bool always = false) =>
        (!always && HasAttribute(property, "System.Text.Json.Serialization.JsonExtensionDataAttribute"))
        || property.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonIgnoreAttribute"
            && (a.NamedArguments.Length == 0 || a.NamedArguments.Any(n => n.Key == "Condition" && (n.Value.Value is 1 || (!always && n.Value.Value is 5)))));   // Always, WhenReading

    /// <summary>
    /// The policy of <c>[JsonNamingPolicy]</c> on a member or a type (.NET 11); null without the attribute, -1 when the policy is code of the application
    /// or one that this generator does not know.
    /// </summary>
    private static NamingPolicy? OwnNaming(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            for (var type = attribute.AttributeClass; type is not null; type = type.BaseType)
            {
                if (type.ToDisplayString() == "System.Text.Json.Serialization.JsonNamingPolicyAttribute")
                {
                    return SymbolEqualityComparer.Default.Equals(type, attribute.AttributeClass)
                        && attribute.ConstructorArguments.FirstOrDefault().Value is int known and >= (int)NamingPolicy.None and <= (int)NamingPolicy.PascalCase
                            ? (NamingPolicy)known
                            : UnknownNaming;
                }
            }
        }

        return null;
    }

    private const NamingPolicy UnknownNaming = (NamingPolicy)(-1);

    private static string? PropertyName(ISymbol symbol) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonPropertyNameAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;

    private static bool HasStringEnumConverter(ISymbol symbol) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonConverterAttribute"
            && a.ConstructorArguments.FirstOrDefault().Value is ITypeSymbol converter && JsonContextInfo.IsStringEnumConverter(converter));

    /// <summary>A converter of the application ([JsonConverter] other than an enum written as text): the type does not show the JSON shape.</summary>
    private static bool HasCustomConverter(ISymbol symbol) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonConverterAttribute")
        && !HasStringEnumConverter(symbol);

    /// <summary>A converter of the application reads the type: from its attribute or from the context.</summary>
    private bool IsConverted(ITypeSymbol type) => HasCustomConverter(type) || _context?.HasConverter(type) == true;

    private bool IsConverted(ISymbol property, ITypeSymbol propertyType) =>
        HasCustomConverter(property)
        || (!HasStringEnumConverter(property) && IsConverted(NullableUnderlying(propertyType) ?? propertyType));

    /// <summary>Types that System.Text.Json reads from text, a number or any JSON, although C# shows an object or an array.</summary>
    private static JObj? StjScalar(ITypeSymbol type)
    {
        static JObj Text(string? hint = null)
        {
            var schema = new JObj().Set("type", JNode.Str("string"));
            return hint is null ? schema : schema.Set("description", JNode.Str(hint));
        }

        if (type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte })
        {
            return Text("bytes in base64");
        }

        if (type.SpecialType == SpecialType.System_Char)
        {
            return Text("one character");
        }

        return type.ToDisplayString() switch
        {
            "System.TimeSpan" => Text("duration [d.]hh:mm:ss, for example 02:30:00"),
            "System.Uri" or "System.Version" => Text(),
            "System.Memory<byte>" or "System.ReadOnlyMemory<byte>" => Text("bytes in base64"),
            "System.Int128" or "System.UInt128" => new JObj().Set("type", JNode.Str("integer")),
            "System.Half" => new JObj().Set("type", JNode.Str("number")),
            "object" or "System.Text.Json.JsonDocument" or "System.Text.Json.Nodes.JsonNode" or "System.Text.Json.Nodes.JsonValue" => new JObj(),
            _ => null,
        };
    }

    private static IEnumerable<IFieldSymbol> EnumMembers(ITypeSymbol type) => type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue);

    /// <summary>Name of an enum member for System.Text.Json.</summary>
    private static string JsonMemberName(IFieldSymbol member) =>
        member.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonStringEnumMemberNameAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string ?? member.Name;

    private static JObj EnumSchema(ITypeSymbol type, bool asStrings, bool memberNames)
    {
        if (!asStrings)
        {
            return new JObj().Set("type", JNode.Str("integer"));
        }

        var names = new JArr();
        foreach (var field in EnumMembers(type))
        {
            names.Add(JNode.Str(memberNames ? JsonMemberName(field) : field.Name));
        }

        return new JObj().Set("type", JNode.Str("string")).Set("enum", names);
    }

    /// <summary>The value may be null: <c>"type": ["x", "null"]</c>, and for an enumeration also null in the list (as in AIFunctionFactory).</summary>
    private static JObj Nullable(JObj schema)
    {
        if (schema.Get("type") is JRaw single)
        {
            schema.Set("type", new JArr().Add(single).Add(JNode.Str("null")));
        }

        if (schema.Get("enum") is JArr values)
        {
            values.Add(JNode.Null);
        }

        // Union: a schema without "type" and with a list of cases, so null is a separate case.
        if (schema.Get("type") is null && schema.Get("anyOf") is JArr alternatives)
        {
            alternatives.Add(new JObj().Set("type", JNode.Str("null")));
        }

        return schema;
    }

    private static void Merge(JObj target, JObj source)
    {
        foreach (var entry in source.Entries)
        {
            if (entry.Key == "description" && target.Get("description") is not null)
            {
                continue;   // a description from [Description] takes precedence over the format hint of the type
            }

            target.Set(entry.Key, entry.Value);
        }
    }

    /// <summary>Default value of a parameter as JSON for the schema (for an enumeration, the member name, as in AIFunctionFactory).</summary>
    private JNode? DefaultJson(ITypeSymbol type, object? value, bool stjEnums = false, bool propertyStringEnum = false)
    {
        var inner = NullableUnderlying(type) ?? type;
        if (value is null)
        {
            return inner.IsValueType && NullableUnderlying(type) is null ? null : JNode.Null;
        }

        if (inner.TypeKind == TypeKind.Enum)
        {
            // The same name as in the "enum" list (also [JsonStringEnumMemberName]); a value that is not a member (flags) gets no "default",
            // so that a number is not written next to "type": "string".
            var asStrings = !stjEnums || propertyStringEnum || _context?.ReadsAsString(inner) == true || HasStringEnumConverter(inner);
            var member = EnumMembers(inner).FirstOrDefault(f => Equals(f.ConstantValue, value));
            if (!asStrings)
            {
                return JNode.Raw(Convert.ToString(value, CultureInfo.InvariantCulture)!);
            }

            if (member is null)
            {
                return null;
            }

            return JNode.Str(stjEnums ? JsonMemberName(member) : member.Name);
        }

        return value switch
        {
            string text => JNode.Str(text),
            bool flag => JNode.Raw(flag ? "true" : "false"),
            double number when double.IsNaN(number) || double.IsInfinity(number) => null,   // JSON has no NaN/Infinity
            float number when float.IsNaN(number) || float.IsInfinity(number) => null,
            double number => JNode.Raw(number.ToString("R", CultureInfo.InvariantCulture)),
            float number => JNode.Raw(number.ToString("R", CultureInfo.InvariantCulture)),
            char letter => JNode.Str(letter.ToString()),
            IFormattable number => JNode.Raw(number.ToString(null, CultureInfo.InvariantCulture)),
            _ => null,
        };
    }

    /// <summary>Default value of a parameter as a C# expression (when the model omitted an optional argument).</summary>
    private static string DefaultLiteral(ITypeSymbol type, object? value)
    {
        var display = type.ToDisplayString(AnnotatedFormat);
        if (value is null)
        {
            return $"default({display})";
        }

        var inner = NullableUnderlying(type) ?? type;
        if (inner.TypeKind == TypeKind.Enum)
        {
            return $"({display})({Convert.ToString(value, CultureInfo.InvariantCulture)})";
        }

        var literal = value switch
        {
            string text => SymbolDisplay.FormatLiteral(text, quote: true),
            bool flag => flag ? "true" : "false",
            double number when double.IsNaN(number) => "double.NaN",
            double number when double.IsPositiveInfinity(number) => "double.PositiveInfinity",
            double number when double.IsNegativeInfinity(number) => "double.NegativeInfinity",
            double number => number.ToString("R", CultureInfo.InvariantCulture) + "d",
            float number when float.IsNaN(number) => "float.NaN",
            float number when float.IsPositiveInfinity(number) => "float.PositiveInfinity",
            float number when float.IsNegativeInfinity(number) => "float.NegativeInfinity",
            float number => number.ToString("R", CultureInfo.InvariantCulture) + "f",
            decimal number => number.ToString(CultureInfo.InvariantCulture) + "m",
            long number => number.ToString(CultureInfo.InvariantCulture) + "L",
            ulong number => number.ToString(CultureInfo.InvariantCulture) + "UL",
            uint number => number.ToString(CultureInfo.InvariantCulture) + "U",
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => null,
        };
        return literal is null ? $"default({display})" : $"({display})({literal})";
    }

    private void Error(DiagnosticDescriptor descriptor, params object[] arguments) =>
        _diagnostics.Add(DiagnosticInfo.Create(descriptor, _location, [_toolName, .. arguments]));

    internal enum CollectionKind
    {
        Array,
        List,
    }

    /// <summary>Item of an array or a list (List, IList, ICollection, IEnumerable, IReadOnlyList, IReadOnlyCollection).</summary>
    internal static ITypeSymbol? CollectionElement(ITypeSymbol type, out CollectionKind kind)
    {
        kind = CollectionKind.Array;
        if (type is IArrayTypeSymbol { Rank: 1 } array)
        {
            return array.ElementType;
        }

        if (type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } named)
        {
            switch (named.OriginalDefinition.ToDisplayString())
            {
                case "System.Collections.Generic.List<T>":
                case "System.Collections.Generic.IList<T>":
                case "System.Collections.Generic.ICollection<T>":
                    kind = CollectionKind.List;
                    return named.TypeArguments[0];
                case "System.Collections.Generic.IEnumerable<T>":
                case "System.Collections.Generic.IReadOnlyList<T>":
                case "System.Collections.Generic.IReadOnlyCollection<T>":
                    return named.TypeArguments[0];
            }
        }

        return null;
    }

    /// <summary>
    /// Element of a collection or memory buffer as read by System.Text.Json.
    /// </summary>
    private static ITypeSymbol? EnumerableElement(ITypeSymbol type) =>
        type.SpecialType == SpecialType.System_String
            ? null
            : type.OriginalDefinition.ToDisplayString() is "System.Memory<T>" or "System.ReadOnlyMemory<T>" ? ((INamedTypeSymbol)type).TypeArguments[0]
            : type.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)?.TypeArguments[0];

    private static ITypeSymbol? DictionaryValue(ITypeSymbol type) => DictionaryTypes(type)?.Value;

    private static (ITypeSymbol Key, ITypeSymbol Value)? DictionaryTypes(ITypeSymbol type)
    {
        if (TryDictionary(type) is { } direct)
        {
            return direct;
        }

        foreach (var iface in type.AllInterfaces)
        {
            if (TryDictionary(iface) is { } types)
            {
                return types;
            }
        }

        return null;

        static (ITypeSymbol, ITypeSymbol)? TryDictionary(ITypeSymbol candidate) =>
            candidate is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 2 } named
                && named.OriginalDefinition.ToDisplayString() is "System.Collections.Generic.Dictionary<TKey, TValue>"
                    or "System.Collections.Generic.IDictionary<TKey, TValue>" or "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>"
                ? (named.TypeArguments[0], named.TypeArguments[1])
                : null;
    }

    internal static ITypeSymbol? NullableUnderlying(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : null;

    private static bool IsPassThrough(ITypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString() is "Microsoft.Extensions.AI.AIContent" or "System.Text.Json.JsonElement" or "System.Text.Json.Nodes.JsonNode")
            {
                return true;
            }
        }

        // A list of contents (text + image): Toolbox and the providers accept it without serialization.
        return CollectionElement(type, out _) is { } item && IsPassThrough(item) && item.ToDisplayString() != "System.Text.Json.JsonElement";
    }

    private static bool IsAsyncEnumerable(ITypeSymbol type) =>
        type.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IAsyncEnumerable<T>";

    private static bool IsAwaitable(ITypeSymbol type)
    {
        AwaitedType(type, out var awaitable);
        return awaitable;
    }

    private static ITypeSymbol? AwaitedType(ITypeSymbol type, out bool isAwaitable)
    {
        isAwaitable = false;
        if (type is not INamedTypeSymbol named)
        {
            return null;
        }

        switch (named.OriginalDefinition.ToDisplayString())
        {
            case "System.Threading.Tasks.Task":
            case "System.Threading.Tasks.ValueTask":
                isAwaitable = true;
                return null;
            case "System.Threading.Tasks.Task<TResult>":
            case "System.Threading.Tasks.ValueTask<TResult>":
                isAwaitable = true;
                return named.TypeArguments[0];
            default:
                return null;
        }
    }

    private static string? DescriptionOf(ISymbol symbol) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.ComponentModel.DescriptionAttribute")
            ?.ConstructorArguments.FirstOrDefault().Value as string;

    private static bool AnyGeneric(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.IsGenericType)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFileLocal(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.IsFileLocal)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPartialChain(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.TypeKind != TypeKind.Class)
            {
                return false;
            }

            var partial = current.DeclaringSyntaxReferences.Any(r =>
                r.GetSyntax(cancellationToken) is TypeDeclarationSyntax declaration && declaration.Modifiers.Any(SyntaxKind.PartialKeyword));
            if (!partial)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Declaration headers from the outermost class to the tool class (<c>static partial class X</c>, <c>partial record Y</c>).</summary>
    private static ImmutableArray<string> TypeHeaders(INamedTypeSymbol type)
    {
        var headers = new List<string>();
        for (var current = type; current is not null; current = current.ContainingType)
        {
            var keyword = current.IsRecord ? "record" : "class";
            headers.Insert(0, (current.IsStatic ? "static " : "") + "partial " + keyword + " " + Escape(current.Name));
        }

        return [.. headers];
    }

    private static string Accessibility(Accessibility accessibility) => accessibility switch
    {
        Microsoft.CodeAnalysis.Accessibility.Public => "public",
        Microsoft.CodeAnalysis.Accessibility.Internal => "internal",
        Microsoft.CodeAnalysis.Accessibility.Protected => "protected",
        Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal => "protected internal",
        Microsoft.CodeAnalysis.Accessibility.ProtectedAndInternal => "private protected",
        _ => "private",
    };

    private static string Escape(string identifier) =>
        SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(identifier) != SyntaxKind.None
            ? "@" + identifier
            : identifier;

    internal static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    internal static string BaseType => Base;
}

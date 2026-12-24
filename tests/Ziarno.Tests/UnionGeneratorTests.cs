using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Ziarno.Generators;

namespace Ziarno.Tests;

/// <summary>
/// The tool generator and unions, run through <see cref="CSharpGeneratorDriver"/> from Roslyn 4.14, the version the generator is built
/// against. Roslyn 4.14 does not know the <c>union</c> syntax, so the unions here follow the union pattern from the C# 15 documentation
/// (<c>[Union]</c>, a public constructor per case, <c>object? Value</c>). The compiler emits <c>union U(A, B)</c> the same way, and that
/// is what the generator sees when it runs in the SDK 11 compiler (<c>TypeKind.Struct</c>, the <c>IUnion</c> interface, case constructors).
/// The tests run on both target frameworks; on net10.0 the <c>UnionAttribute</c> attribute is part of the test code.
/// </summary>
public sealed class UnionGeneratorTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.ComponentModel;
        using System.Text.Json;
        using System.Text.Json.Serialization;
        using System.Threading.Tasks;
        using Microsoft.Extensions.AI;
        using Ziarno.Tools;

        """;

#if NET11_0_OR_GREATER
    private const string UnionAttribute = "";
#else
    private const string UnionAttribute = """
        namespace System.Runtime.CompilerServices
        {
            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
            public sealed class UnionAttribute : Attribute;
        }

        """;
#endif

    private const string Context = """
        public sealed class AppJson() : JsonSerializerContext(null)
        {
            public static AppJson Default { get; } = new();

            protected override JsonSerializerOptions? GeneratedSerializerOptions => null;

            public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
        }
        """;

    private static readonly ImmutableArray<MetadataReference> References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => MetadataReference.CreateFromFile(p))];

    private static readonly ImmutableDictionary<string, ReportDiagnostic> UnifiedReferenceWarnings =
        ImmutableDictionary<string, ReportDiagnostic>.Empty.Add("CS1701", ReportDiagnostic.Suppress).Add("CS1702", ReportDiagnostic.Suppress);

    private static (ImmutableArray<Diagnostic> Generator, ImmutableArray<Diagnostic> Compilation, string Source) Run(string code)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        SyntaxTree[] trees = UnionAttribute.Length == 0
            ? [CSharpSyntaxTree.ParseText(Usings + code, parse, path: "Unie.cs", cancellationToken: TestContext.Current.CancellationToken)]
            : [CSharpSyntaxTree.ParseText(Usings + code, parse, path: "Unie.cs", cancellationToken: TestContext.Current.CancellationToken),
                CSharpSyntaxTree.ParseText("using System;\n" + UnionAttribute, parse, path: "UnionAttribute.cs", cancellationToken: TestContext.Current.CancellationToken)];
        var compilation = CSharpCompilation.Create(
            "ProbaUnii",
            trees,
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
                .WithSpecificDiagnosticOptions(UnifiedReferenceWarnings));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ToolGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, TestContext.Current.CancellationToken);
        var source = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()));
        return (diagnostics, output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity >= DiagnosticSeverity.Warning).ToImmutableArray(), source);
    }

    /// <summary>A union that follows the pattern: a constructor per case and <c>Value</c>.</summary>
    private static string Union(string name, params string[] cases) =>
        $$"""
        [System.Runtime.CompilerServices.Union]
        public readonly struct {{name}}
        {
        {{string.Join("\n", cases.Select(c => $"    public {name}({c} value) => Value = value;"))}}
            public object? Value { get; }
        }

        """;

    private static string Tool(string parameter, string result = "string", string body = "default!") =>
        $$"""
        [ZiarnoToolJson(typeof(AppJson))]
        public static partial class Narzedzia
        {
            [ZiarnoTool("proba"), Description("Próba")]
            public static {{result}} Proba({{parameter}}) => {{body}};
        }
        """;

    private static Diagnostic Ztg011(string code)
    {
        var (generator, _, source) = Run(code);
        var diagnostic = Assert.Single(generator, d => d.Id == "ZTG011");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.DoesNotContain("class __ZiarnoTool_Proba", source, StringComparison.Ordinal);   // a tool with an error is not generated
        return diagnostic;
    }

    [Fact]
    public void Pattern_based_union_in_argument_and_result_compiles_without_warnings_and_the_schema_has_a_case_field()
    {
        var (generator, compilation, source) = Run(
            "namespace Firma;\n" +
            "public sealed record Oferta(string Dostawca, decimal Cena);\n" +
            "public sealed record Odmowa(string Powod) { public string Case => \"Odmowa\"; }\n" +
            Union("Zrodlo", "Oferta", "Odmowa", "int") +
            Union("Wynik", "Zrodlo", "string") +
            """
            [JsonSerializable(typeof(Oferta))]
            [JsonSerializable(typeof(Odmowa))]
            """ + Context + Tool("[Description(\"Źródło\")] Zrodlo zrodlo, Wynik? dodatkowy = null, List<Zrodlo>? lista = null", "Task<Wynik>", "Task.FromResult(new Wynik(zrodlo))"));

        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.Empty(generator);
        Assert.Contains("ReadUnion<global::Firma.Zrodlo>", source, StringComparison.Ordinal);
        Assert.Contains("UnionCase(\"Oferta\"", source, StringComparison.Ordinal);

        // The schema is constant text in the code: anyOf of the cases, an object case with "case" (an enum with one name) in the required list,
        // the record's existing "Case" replaced, a number without a discriminator, a union within a union flattened, null as a case of T?.
        var literal = source[(source.IndexOf("ParseSchema(", StringComparison.Ordinal) + "ParseSchema(".Length)..];
        literal = literal[..literal.IndexOf(");", StringComparison.Ordinal)];
        using var schema = JsonDocument.Parse((string)SyntaxFactory.ParseExpression(literal).GetFirstToken().Value!);
        var zrodlo = schema.RootElement.GetProperty("properties").GetProperty("zrodlo");
        Assert.Equal("Źródło", zrodlo.GetProperty("description").GetString());
        var alternatives = zrodlo.GetProperty("anyOf").EnumerateArray().ToList();
        Assert.Equal(3, alternatives.Count);
        Assert.Equal("""{"type":"object","properties":{"case":{"type":"string","enum":["Oferta"]},"Dostawca":{"type":"string"},"Cena":{"type":"number"}},"required":["case","Dostawca","Cena"]}""",
            alternatives[0].GetRawText());
        Assert.Equal("""{"type":"object","properties":{"case":{"type":"string","enum":["Odmowa"]},"Powod":{"type":"string"}},"required":["case","Powod"]}""",
            alternatives[1].GetRawText());
        Assert.Equal("""{"type":"integer"}""", alternatives[2].GetRawText());

        var dodatkowy = schema.RootElement.GetProperty("properties").GetProperty("dodatkowy").GetProperty("anyOf").EnumerateArray().ToList();
        Assert.Equal(["Oferta", "Odmowa", "integer", "string", "null"], dodatkowy.Select(a =>
            a.TryGetProperty("properties", out var p) ? p.GetProperty("case").GetProperty("enum")[0].GetString()! : a.GetProperty("type").GetString()!));
        var lista = schema.RootElement.GetProperty("properties").GetProperty("lista");
        Assert.Equal(3, lista.GetProperty("items").GetProperty("anyOf").GetArrayLength());
        Assert.Equal(["zrodlo"], schema.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Union_in_a_record_field_from_the_context_has_a_schema_with_a_case_field_and_is_read_with_the_classifier()
    {
        var (generator, compilation, source) = Run(
            "namespace Firma;\n" +
            "public sealed record Oferta(string Dostawca);\n" +
            "public sealed record Cennik(string Nazwa);\n" +
            Union("Zrodlo", "Oferta", "Cennik") +
            "public sealed record Pozycja(string Nazwa, Zrodlo Zrodlo);\n" +
            "public sealed record Zwykla(string Nazwa);\n" +
            """
            [JsonSerializable(typeof(Pozycja))]
            [JsonSerializable(typeof(Zwykla))]
            """ + Context +
            """
            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class Narzedzia
            {
                [ZiarnoTool("pozycja"), Description("Pozycja")]
                public static string Pozycja(Pozycja pozycja) => pozycja.Nazwa;

                [ZiarnoTool("zwykla"), Description("Zwykła")]
                public static string Zwykla(Zwykla zwykla) => zwykla.Nazwa;
            }
            """);

        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.Empty(generator);
        Assert.Contains("ReadJsonWithUnions(CheckJson(a0, \"pozycja\"", source, StringComparison.Ordinal);
        Assert.Contains("ReadJson(CheckJson(a0, \"zwykla\"", source, StringComparison.Ordinal);   // a type without unions is read as before
        Assert.Contains("""\"Zrodlo\":{\"anyOf\":[{\"type\":\"object\",\"properties\":{\"case\":{\"type\":\"string\",\"enum\":[\"Oferta\"]}""", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_numeric_cases_give_ZTG011() =>
        Assert.Contains("the same kind of value in JSON", Ztg011("namespace Firma;\n" + Union("Liczby", "int", "long") + Context + Tool("Liczby wartosc"))
            .GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    [Fact]
    public void Dictionary_as_a_case_gives_ZTG011() =>
        Assert.Contains("dictionary", Ztg011("namespace Firma;\npublic sealed record A(string X);\n" + Union("U", "A", "Dictionary<string, int>")
            + "[JsonSerializable(typeof(A))]\n" + Context + Tool("U wartosc")).GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    [Fact]
    public void JsonElement_as_a_case_gives_ZTG011() =>
        Assert.Contains("JsonElement", Ztg011("namespace Firma;\n" + Union("U", "JsonElement", "string") + Context + Tool("U wartosc"))
            .GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    [Fact]
    public void Cases_that_derive_from_one_another_give_ZTG011() =>
        Assert.Contains("derive from one another", Ztg011("namespace Firma;\npublic record Baza(string X);\npublic sealed record Pochodna(string X, int Y) : Baza(X);\n"
            + Union("U", "Baza", "Pochodna") + "[JsonSerializable(typeof(Baza))]\n[JsonSerializable(typeof(Pochodna))]\n" + Context + Tool("U wartosc"))
            .GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    [Fact]
    public void Union_in_the_result_is_checked_too() =>
        Assert.Contains("array", Ztg011("namespace Firma;\n" + Union("U", "int[]", "List<string>") + Context + Tool("int x", "U", "default"))
            .GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    [Fact]
    public void Union_recursive_through_a_list_gives_ZTG011_instead_of_a_stack_overflow()
    {
        const string Nl = "\n";
        Assert.Contains("recursive", Ztg011("namespace Firma;" + Nl + Union("Wartosc", "string", "int", "List<Wartosc>") + Context + Tool("Wartosc wartosc"))
            .GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("recursive", Ztg011("namespace Firma;" + Nl + Union("Wartosc", "string", "int", "List<Wartosc>")
            + "public sealed record Drzewo(Wartosc Korzen);" + Nl + "[JsonSerializable(typeof(Drzewo))]" + Nl + Context + Tool("Drzewo drzewo"))
            .GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Data_field_named_Case_in_a_case_gives_ZTG011_while_a_computed_Case_is_allowed()
    {
        const string Kontekst = """
            [JsonSerializable(typeof(Sprawa))]
            [JsonSerializable(typeof(Inna))]

            """;
        Assert.Contains("data field", Ztg011("""
            namespace Firma;
            public sealed record Sprawa(int Case, string Sad);
            public sealed record Inna(string X);

            """ + Union("U", "Sprawa", "Inna") + Kontekst + Context + Tool("U wartosc"))
            .GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var (generator, compilation, _) = Run("""
            namespace Firma;
            public sealed record Sprawa(string Sad) { public string Case => "Sprawa"; }
            public sealed record Inna(string X);

            """ + Union("U", "Sprawa", "Inna") + Kontekst + Context + Tool("U wartosc"));
        Assert.Empty(generator);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
    }

    [Fact]
    public void Discriminator_or_derived_field_named_case_gives_ZTG011()
    {
        static string Code(string discriminator, string field) => $$"""
            namespace Firma;
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "{{discriminator}}")]
            [JsonDerivedType(typeof(Pay), "pay")]
            public abstract record Command;
            public sealed record Pay(int {{field}}) : Command;

            """ + Union("U", "Command", "string") + "[JsonSerializable(typeof(Command))]\n" + Context + Tool("U wartosc");

        foreach (var name in new[] { "case", "Case" })
        {
            Assert.Contains("discriminator of Firma.Command", Ztg011(Code(name, "Amount")).GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        Assert.Contains("Firma.Pay.Case", Ztg011(Code("kind", "Case")).GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var (generator, compilation, _) = Run(Code("kind", "Amount"));
        Assert.Empty(generator);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
    }

    [Fact]
    public void Union_without_case_constructors_gives_ZTG011()
    {
        var message = Ztg011("""
            namespace Firma;
            [System.Runtime.CompilerServices.Union]
            public readonly struct U
            {
                private U(object? value) => Value = value;
                public static U Create(string value) => new(value);
                public object? Value { get; }
            }

            """ + Context + Tool("U wartosc")).GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("IUnionMembers", message, StringComparison.Ordinal);
        Assert.Contains("DTO", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Object_case_outside_the_context_gives_ZTG004_while_the_union_in_the_context_is_enough()
    {
        var code = "namespace Firma;\npublic sealed record A(string X);\npublic sealed record B(int Y);\n" + Union("U", "A", "B");
        var (missing, _, _) = Run(code + "[JsonSerializable(typeof(A))]\n" + Context + Tool("U wartosc"));
        Assert.Contains(missing, d => d.Id == "ZTG004" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("Firma.B", StringComparison.Ordinal));

        var (generator, compilation, _) = Run(code + "[JsonSerializable(typeof(U))]\n" + Context + Tool("U wartosc", "U", "wartosc"));
        Assert.Empty(generator);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
    }
}

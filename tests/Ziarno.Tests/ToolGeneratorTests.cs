using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Ziarno.Generators;

namespace Ziarno.Tests;

/// <summary>
/// The tool generator through <see cref="CSharpGeneratorDriver"/>: diagnostics for unsupported signatures (a compile error
/// instead of a runtime exception), generated code compiles without warnings, and a second compilation with no changes to the tools takes
/// the result from the cache of the incremental pipeline.
/// </summary>
public sealed class ToolGeneratorTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.ComponentModel;
        using System.Text.Json.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Extensions.AI;
        using Ziarno.Tools;

        """;

    private static readonly ImmutableArray<MetadataReference> References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => MetadataReference.CreateFromFile(p))];

    // CS1701/CS1702 (assembly version unification) is silenced by default in every SDK project (NoWarn 1701;1702). Here the compilation is
    // in memory: on net11.0 the framework assemblies have version 11.0.0.0, while Microsoft.Extensions.AI references 10.0.0.0.
    private static readonly ImmutableDictionary<string, ReportDiagnostic> UnifiedReferenceWarnings =
        ImmutableDictionary<string, ReportDiagnostic>.Empty.Add("CS1701", ReportDiagnostic.Suppress).Add("CS1702", ReportDiagnostic.Suppress);

    private static (ImmutableArray<Diagnostic> Generator, ImmutableArray<Diagnostic> Compilation, string Source) Run(string code)
    {
        var compilation = CSharpCompilation.Create(
            "Proba",
            [CSharpSyntaxTree.ParseText(Usings + code, new CSharpParseOptions(LanguageVersion.Latest), path: "Narzedzia.cs", cancellationToken: TestContext.Current.CancellationToken)],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
                .WithSpecificDiagnosticOptions(UnifiedReferenceWarnings));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ToolGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, TestContext.Current.CancellationToken);
        var source = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()));
        return (diagnostics, output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity >= DiagnosticSeverity.Warning).ToImmutableArray(), source);
    }

    private static Diagnostic Single(string code, string id)
    {
        var (generator, _, _) = Run(code);
        return Assert.Single(generator, d => d.Id == id);
    }

    [Fact]
    public void Valid_tools_compile_without_warnings()
    {
        var (generator, compilation, source) = Run("""
            namespace Firma.Narzedzia;

            public enum Status { Nowa, Zaplacona }

            public sealed record Linia(string Opis, decimal Kwota);

            // The driver runs only the Ziarno generator (without the JSON generator), so the context is written by hand; the generator reads only its attributes.
            [JsonSerializable(typeof(Linia))]
            [JsonSerializable(typeof(Linia[]))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            public partial class Zewnetrzna
            {
                [ZiarnoToolJson(typeof(AppJson))]
                internal sealed partial record Faktury(string Firma)
                {
                    [ZiarnoTool("lista", Trusted = true), Description("Lista")]
                    public string Lista(ToolContext kontekst, Status? status = null, int strona = 1) => Firma + kontekst.Tenant;

                    [ZiarnoTool(Writes = true), Description("Dodaje")]
                    private async ValueTask<Linia[]> DodajAsync(Linia[] linie, IReadOnlyList<Linia>? dodatkowe, CancellationToken token, IServiceProvider? uslugi)
                    {
                        await Task.Yield();
                        return linie;
                    }

                    [ZiarnoTool, Description("Treść")]
                    public static Task<IList<AIContent>> Tresc(@string @event) => Task.FromResult<IList<AIContent>>([new TextContent(@event.ToString())]);
                }
            }

            public sealed class @string(string value)
            {
                public override string ToString() => value;
            }
            """);

        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.Empty(generator.Where(d => d.Id != "ZTG004"));
        Assert.Single(generator, d => d.Id == "ZTG004");   // class @string is outside the context: the Tresc tool is skipped, the rest is generated
        Assert.Contains("partial class Zewnetrzna", source, StringComparison.Ordinal);
        Assert.Contains("partial record Faktury", source, StringComparison.Ordinal);
        Assert.Contains("private global::Ziarno.Tools.GeneratedAIFunction DodajTool()", source, StringComparison.Ordinal);
        Assert.DoesNotContain("TrescTool", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Class_without_partial_is_an_error()
    {
        var diagnostic = Single("""
            public class Narzedzia
            {
                [ZiarnoTool, Description("x")] public string A() => "";
            }
            """, "ZTG001");

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Narzedzia", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Nested_in_a_class_without_partial_is_an_error() => Single("""
        public class Zewnetrzna
        {
            public partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public string A() => "";
            }
        }
        """, "ZTG001");

    [Fact]
    public void Ref_parameter_and_TimeSpan_are_errors()
    {
        var (generator, _, _) = Run("""
            public partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public string A(ref int a) => "";
                [ZiarnoTool, Description("x")] public string B(TimeSpan czas) => "";
                [ZiarnoTool, Description("x")] public string C(object cokolwiek) => "";
            }
            """);

        Assert.Equal(3, generator.Count(d => d.Id == "ZTG002"));
    }

    [Fact]
    public void Record_without_a_JSON_context_is_a_compile_error() => Single("""
        public sealed record Linia(string Opis);

        public partial class Narzedzia
        {
            [ZiarnoTool, Description("x")] public string A(Linia linia) => "";
        }
        """, "ZTG003");

    [Fact]
    public void Type_missing_from_the_JSON_context()
    {
        var diagnostic = Single("""
            public sealed record Linia(string Opis);
            public sealed record Inna(string Opis);

            [JsonSerializable(typeof(Inna))]
            public sealed partial class AppJson : JsonSerializerContext;

            public partial class Narzedzia
            {
                [ZiarnoTool(JsonContext = typeof(AppJson)), Description("x")] public Inna A(Linia linia) => new(linia.Opis);
            }
            """, "ZTG004");

        Assert.Contains("Linia", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Context_that_is_not_a_JsonSerializerContext() => Single("""
        public sealed class NieKontekst;

        public partial class Narzedzia
        {
            [ZiarnoTool(JsonContext = typeof(NieKontekst)), Description("x")] public string A() => "";
        }
        """, "ZTG005");

    [Fact]
    public void Generic_method_is_an_error() => Single("""
        public partial class Narzedzia
        {
            [ZiarnoTool, Description("x")] public string A<T>(int a) => "";
        }
        """, "ZTG006");

    [Fact]
    public void Duplicate_tool_name()
    {
        var (generator, _, _) = Run("""
            public partial class Narzedzia
            {
                [ZiarnoTool("a"), Description("x")] public string A() => "";
                [ZiarnoTool("a"), Description("x")] public string B() => "";
            }
            """);

        // Both methods, each at its own location.
        var duplicates = generator.Where(d => d.Id == "ZTG007").ToList();
        Assert.Equal(2, duplicates.Count);
        Assert.Equal(2, duplicates.Select(d => d.Location.GetLineSpan().StartLinePosition.Line).Distinct().Count());
    }

    [Fact]
    public void Object_and_IAsyncEnumerable_results_are_errors()
    {
        var (generator, _, _) = Run("""
            public partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public object A() => "";
                [ZiarnoTool, Description("x")] public IAsyncEnumerable<string> B() => throw new NotImplementedException();
            }
            """);

        Assert.Equal(2, generator.Count(d => d.Id == "ZTG008"));
    }

    [Fact]
    public void Missing_description_is_a_warning_and_code_is_generated()
    {
        var (generator, compilation, source) = Run("""
            public static partial class Narzedzia
            {
                [ZiarnoTool] public static int A(int x) => x;
            }
            """);

        Assert.Equal(DiagnosticSeverity.Warning, Assert.Single(generator).Severity);
        Assert.Empty(compilation);
        Assert.Contains("public static global::Ziarno.Tools.GeneratedAIFunction ATool()", source, StringComparison.Ordinal);
    }

    /// <summary>Edge cases: record struct, HashSet, float.NaN, a Filtr? result, #pragma for ZTG009.</summary>
    [Fact]
    public void Edge_cases_compile()
    {
        var (generator, compilation, source) = Run("""
            public readonly record struct Filtr([property: Description("Fraza")] string Fraza, int Limit = 10);

            public sealed class Paczka
            {
                public HashSet<string> Tagi { get; set; } = [];
            }

            [JsonSerializable(typeof(Filtr))]
            [JsonSerializable(typeof(Paczka))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public static string Szukaj(Filtr filtr, Paczka paczka, float prog = float.NaN, ToolContext? kontekst = null) => "";
                [ZiarnoTool("ostatni"), Description("x")] public static Filtr? Ostatni() => null;
            #pragma warning disable ZTG009
                [ZiarnoTool] public static int BezOpisu() => 1;
            #pragma warning restore ZTG009
            }
            """);

        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.All(generator, d => Assert.True(d.IsSuppressed || d.Severity < DiagnosticSeverity.Warning, d.ToString()));
        Assert.Contains("JsonResult(result.Value, Info0)", source, StringComparison.Ordinal);   // Filtr?: a struct from the context, read through .Value
        var schema = source[source.IndexOf("__ZiarnoTool_Szukaj", StringComparison.Ordinal)..];
        // System.Text.Json fills a record struct without its constructor, so it would read a missing Limit as 0 and not as 10.
        Assert.Contains("\\\"required\\\":[\\\"Fraza\\\",\\\"Limit\\\"]", schema, StringComparison.Ordinal);
        Assert.Contains("\\\"Tagi\\\":{\\\"type\\\":\\\"array\\\"", schema, StringComparison.Ordinal);          // HashSet as an array
        Assert.Contains("float.NaN", schema, StringComparison.Ordinal);
    }

    [Fact]
    public void Edit_above_a_tool_does_not_regenerate_the_code()
    {
        const string Code = """
            public static partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public static int A(int x) => x;
            }
            """;
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var before = CSharpSyntaxTree.ParseText(Usings + Code, parse, path: "N.cs", cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("Proba", [before], References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new ToolGenerator().AsSourceGenerator()], driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);

        var after = CSharpSyntaxTree.ParseText(Usings + "\n\n// komentarz\n" + Code, parse, path: "N.cs", cancellationToken: TestContext.Current.CancellationToken);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(before, after), TestContext.Current.CancellationToken);

        // Two outputs: the code (a model without file locations) comes from the cache; diagnostics (with the compilation) are recomputed, as they are cheap.
        var result = driver.GetRunResult().Results[0];
        var outputs = result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).ToList();
        Assert.Single(result.GeneratedSources);
        Assert.Contains(outputs, o => o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged);
    }

    [Fact]
    public void Change_in_one_class_does_not_regenerate_another_class()
    {
        static SyntaxTree Tree(string space, string description) => CSharpSyntaxTree.ParseText(Usings + $$"""
            namespace {{space}};
            public static partial class Desk
            {
                [ZiarnoTool, Description("{{description}}")] public static int A(int x) => x;
            }
            """, new CSharpParseOptions(LanguageVersion.Latest), path: space + ".cs", cancellationToken: TestContext.Current.CancellationToken);
        var first = Tree("First", "x");
        var compilation = CSharpCompilation.Create("Proba", [first, Tree("Second", "x")], References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new ToolGenerator().AsSourceGenerator()], driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);

        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(first, Tree("First", "changed")), TestContext.Current.CancellationToken);

        var result = driver.GetRunResult().Results[0];
        Assert.Equal(2, result.GeneratedSources.Length);
        Assert.Contains(result.GeneratedSources, s => s.SourceText.ToString().Contains("changed", StringComparison.Ordinal));
        // The changed class and the (empty) diagnostics are computed again, the other class comes from the cache.
        Assert.Single(result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs), o => o.Reason == IncrementalStepRunReason.Cached);
    }

    [Fact]
    public void Class_names_that_differ_only_in_case_get_separate_files()
    {
        var (generator, compilation, source) = Run("""
            public static partial class Desk { [ZiarnoTool, Description("x")] public static int A() => 1; }
            public static partial class DesK { [ZiarnoTool, Description("x")] public static int A() => 2; }
            """);

        Assert.Empty(generator);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.Contains("partial class Desk", source, StringComparison.Ordinal);
        Assert.Contains("partial class DesK", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Async_void_tool_is_an_error() => Single("""
        public partial class Narzedzia
        {
            [ZiarnoTool, Description("x")] public async void A() => await Task.Yield();
        }
        """, "ZTG013");

    [Fact]
    public void File_local_class_gets_its_own_error()
    {
        var (generator, _, _) = Run("""
            file partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public string A() => "";
            }
            """);

        Assert.Equal("ZTG012", Assert.Single(generator).Id);
    }

    /// <summary>A numbered factory (RunTool, RunTool2) would name another tool after the declarations are reordered.</summary>
    [Theory]
    [InlineData("[ZiarnoTool(\"a\"), Description(\"x\")] public string Run(int a) => \"\"; [ZiarnoTool(\"b\"), Description(\"x\")] public string Run(string a) => \"\";", 2)]
    [InlineData("[ZiarnoTool(\"a\"), Description(\"x\")] public string Run() => \"\"; [ZiarnoTool(\"b\"), Description(\"x\")] public Task<string> RunAsync() => Task.FromResult(\"\");", 2)]
    [InlineData("[ZiarnoTool, Description(\"x\")] public string A() => \"\"; public string ATool() => \"\";", 1)]
    [InlineData("[ZiarnoTool, Description(\"x\")] public string A() => \"\"; public string ATool => \"\";", 1)]
    [InlineData("[ZiarnoTool, Description(\"x\")] public string A() => \"\"; public string ZiarnoTools() => \"\";", 1)]
    [InlineData("[ZiarnoTool, Description(\"x\")] public string Narzedzia() => \"\"; public partial class NarzedziaTool { [ZiarnoTool, Description(\"x\")] public string Narzedzia() => \"\"; }", 2)]
    public void Taken_name_of_a_generated_member_is_an_error(string members, int errors)
    {
        var (generator, compilation, _) = Run("public partial class Desk { " + members + " }");

        Assert.Equal(errors, generator.Count(d => d.Id == "ZTG014"));
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
    }

    [Fact]
    public void Overloads_that_are_not_tools_and_overloads_of_a_factory_are_allowed()
    {
        var (generator, compilation, _) = Run("""
            public partial class Desk
            {
                [ZiarnoTool, Description("x")] public string Run(int a) => "";
                public string Run(string a) => "";
                public string RunTool(int a) => "";
            }
            """);

        Assert.Empty(generator);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
    }

    /// <summary>C# does not count an override among the methods of the class that declares it, so the overload with <c>long</c> wins for an <c>int</c>.</summary>
    [Fact]
    public void Tool_method_that_a_call_would_not_select_is_an_error()
    {
        var (generator, _, source) = Run("""
            public class Base
            {
                public virtual string Run(int id) => "";
            }

            public partial class Desk : Base
            {
                [ZiarnoTool, Description("x")] public override string Run(int id) => "READ";
                public string Run(long id) => "WRITE";
            }

            public partial class Alone : Base
            {
                [ZiarnoTool, Description("x")] public override string Run(int id) => "READ";
            }
            """);

        Assert.Contains("Run(long)", Assert.Single(generator, d => d.Id == "ZTG015").GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.DoesNotContain("partial class Desk", source, StringComparison.Ordinal);
        Assert.Contains("partial class Alone", source, StringComparison.Ordinal);
    }

    /// <summary>The factory of the base class calls the override, so the flags of the base tool would describe another method.</summary>
    [Theory]
    [InlineData("", "", null)]
    [InlineData("Writes = true, Trusted = true", "Trusted = true, Writes = true", null)]
    [InlineData("Writes = false", "", null)]
    [InlineData("", "Writes = true", "Writes")]
    [InlineData("Writes = true", "", "Writes")]
    [InlineData("Trusted = true", "", "Trusted")]
    [InlineData("", "Writes = true, Trusted = true", "Writes and Trusted")]
    public void Override_with_other_flags_than_the_tool_it_overrides_is_an_error(string baseFlags, string flags, string? different)
    {
        // The middle class overrides without the attribute; the pair is compared through it.
        var (generator, _, source) = Run($$"""
            public partial class BaseDesk
            {
                [ZiarnoTool("preview"{{(baseFlags.Length > 0 ? ", " + baseFlags : "")}}), Description("x")] public virtual string Run(int id) => "";
            }

            public class MiddleDesk : BaseDesk
            {
                public override string Run(int id) => "";
            }

            public partial class Desk : MiddleDesk
            {
                [ZiarnoTool("commit"{{(flags.Length > 0 ? ", " + flags : "")}}), Description("x")] public override string Run(int id) => "";
            }
            """);

        if (different is null)
        {
            Assert.Empty(generator);
            return;
        }

        var error = Assert.Single(generator);
        Assert.Equal("ZTG016", error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        var message = error.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("BaseDesk.Run(int)", message, StringComparison.Ordinal);
        Assert.Contains($"differ in {different};", message, StringComparison.Ordinal);
        Assert.DoesNotContain("partial class Desk", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Override_is_compared_with_every_tool_in_the_chain_and_a_new_method_with_none()
    {
        var (generator, _, _) = Run("""
            public abstract partial class A
            {
                [ZiarnoTool("a"), Description("x")] public abstract string Run(int id);
            }

            public partial class B : A
            {
                [ZiarnoTool("b", Writes = true), Description("x")] public override string Run(int id) => "";
            }

            public partial class C : B
            {
                [ZiarnoTool("c", Writes = true), Description("x")] public override string Run(int id) => "";
            }

            public partial class D : C
            {
                [ZiarnoTool("d"), Description("x")] public new string Run(int id) => "";
            }
            """);

        // B and C each differ from A; D hides the method, so the factories above do not call it.
        Assert.Equal(["ZTG016", "ZTG016"], generator.Select(d => d.Id));
    }

    [Fact]
    public void Tools_in_a_base_class_a_null_default_and_an_obsolete_tool_compile_without_warnings()
    {
        var (generator, compilation, _) = Run("""
            public partial class Base
            {
                [ZiarnoTool, Description("x")] public virtual string A(string a = null!, List<string> b = null!) => a;
            }

            public sealed partial class Derived : Base
            {
                [ZiarnoTool, Description("x")] public override string A(string a = null!, List<string> b = null!) => a;
                [Obsolete("x"), ZiarnoTool, Description("x")] public string B() => "";
            }
            """);

        Assert.Empty(generator);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
    }

    [Fact]
    public void Schema_follows_converters_of_the_context_extension_data_and_types_with_any_JSON()
    {
        var (_, compilation, source) = Run("""
            public enum Mode { Off, On }
            public enum Level { Low, High }
            public sealed class Money { public decimal Amount { get; set; } }

            public sealed class MoneyConverter : JsonConverter<Money>
            {
                public override Money Read(ref System.Text.Json.Utf8JsonReader reader, Type type, System.Text.Json.JsonSerializerOptions options) => new();
                public override void Write(System.Text.Json.Utf8JsonWriter writer, Money value, System.Text.Json.JsonSerializerOptions options) => writer.WriteStringValue("");
            }

            public sealed record Doc(Mode Mode, Level Level, Money Price, object Any, System.Text.Json.Nodes.JsonNode Node, Half Ratio)
            {
                [JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? Rest { get; set; }
            }

            [JsonSourceGenerationOptions(Converters = new[] { typeof(JsonStringEnumConverter<Mode>), typeof(MoneyConverter) })]
            [JsonSerializable(typeof(Doc))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class SaveTools
            {
                [ZiarnoTool, Description("x")] public static string Save(Doc doc) => "";
            }
            """);

        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        var plain = source.Replace("\\\"", "'", StringComparison.Ordinal);
        Assert.Contains("'Mode':{'type':'string','enum':['Off','On']}", plain, StringComparison.Ordinal);
        Assert.Contains("'Level':{'type':'integer'}", plain, StringComparison.Ordinal);
        Assert.Contains("'Price':{},'Any':{},'Node':{},'Ratio':{'type':'number'}", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("'Rest'", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void Schema_follows_converters_of_simple_types_derived_enum_converters_and_pascal_case()
    {
        var (_, compilation, source) = Run("""
            public enum Priority { Low, VeryHigh }
            public sealed class PriorityConverter() : JsonStringEnumConverter<Priority>(System.Text.Json.JsonNamingPolicy.SnakeCaseLower);

            public sealed class LocalDate : JsonConverter<DateOnly>
            {
                public override DateOnly Read(ref System.Text.Json.Utf8JsonReader reader, Type type, System.Text.Json.JsonSerializerOptions options) => default;
                public override void Write(System.Text.Json.Utf8JsonWriter writer, DateOnly value, System.Text.Json.JsonSerializerOptions options) => writer.WriteStringValue("");
            }

            public sealed record Ticket(string NIP, DateOnly Day, DateOnly? Until, Priority Priority, Dictionary<string, string?> Fields);

            [JsonSourceGenerationOptions(PropertyNamingPolicy = (JsonKnownNamingPolicy)6, Converters = new[] { typeof(PriorityConverter), typeof(LocalDate) })]
            [JsonSerializable(typeof(Ticket))]
            [JsonSerializable(typeof(Dictionary<string, string?>))]
            [JsonSerializable(typeof(List<Ticket?>))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class TicketTools
            {
                [ZiarnoTool, Description("x")] public static List<Ticket?> Save(Ticket ticket, Dictionary<string, string?> fields) => [];
            }
            """);

        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        var plain = source.Replace("\\\"", "'", StringComparison.Ordinal);
        Assert.Contains("'Nip':{'type':'string'}", plain, StringComparison.Ordinal);
        Assert.Contains("'Day':{},'Until':{},'Priority':{}", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_tool_name() => Single("""
        public partial class Narzedzia
        {
            [ZiarnoTool("pobierz kurs"), Description("x")] public string A() => "";
        }
        """, "ZTG010");

    [Fact]
    public void Change_outside_the_tools_takes_the_result_from_the_cache()
    {
        var tools = CSharpSyntaxTree.ParseText(Usings + """
            public static partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public static int A(int x) => x;
            }
            """, new CSharpParseOptions(LanguageVersion.Latest), cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("Proba", [tools], References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new ToolGenerator().AsSourceGenerator()], driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);

        var changed = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText("public sealed class Inna { public int X => 1; }", new CSharpParseOptions(LanguageVersion.Latest), cancellationToken: TestContext.Current.CancellationToken));
        driver = driver.RunGenerators(changed, TestContext.Current.CancellationToken);

        var outputs = driver.GetRunResult().Results[0].TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).ToList();
        Assert.NotEmpty(outputs);
        Assert.All(outputs, o => Assert.True(o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, o.Reason.ToString()));
    }

    [Fact]
    public void Types_that_System_Text_Json_reads_from_text_and_a_dictionary_with_a_number_key_have_a_matching_schema()
    {
        var (_, compilation, source) = Run("""
            public sealed record Period(TimeSpan Length, Uri Address, byte[] File, char Mark = 'x');

            [JsonSerializable(typeof(Period))]
            [JsonSerializable(typeof(Dictionary<int, string>))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class SaveTools
            {
                [ZiarnoTool, Description("x")] public static string Save(Period period, Dictionary<int, string> labels) => "";
            }
            """);

        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.Contains("\\\"Length\\\":{\\\"type\\\":\\\"string\\\"", source, StringComparison.Ordinal);
        Assert.Contains("\\\"Address\\\":{\\\"type\\\":\\\"string\\\"", source, StringComparison.Ordinal);
        Assert.Contains("\\\"File\\\":{\\\"type\\\":\\\"string\\\"", source, StringComparison.Ordinal);
        Assert.Contains("\\\"Mark\\\":{\\\"type\\\":\\\"string\\\",\\\"description\\\":\\\"one character\\\",\\\"default\\\":\\\"x\\\"}", source, StringComparison.Ordinal);
        Assert.Contains("\\\"labels\\\":{\\\"type\\\":\\\"object\\\",\\\"additionalProperties\\\":{\\\"type\\\":\\\"string\\\"}}", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Enum_with_a_custom_converter_gets_no_imposed_number_or_default_value()
    {
        var (_, compilation, source) = Run("""
            public enum State { New, Done }

            public sealed class StateConverter : JsonConverter<State>
            {
                public override State Read(ref System.Text.Json.Utf8JsonReader reader, Type type, System.Text.Json.JsonSerializerOptions options) =>
                    reader.GetString() == "ok" ? State.Done : State.New;

                public override void Write(System.Text.Json.Utf8JsonWriter writer, State value, System.Text.Json.JsonSerializerOptions options) =>
                    writer.WriteStringValue(value == State.Done ? "ok" : "no");
            }

            public sealed record WorkItem(string Name, [property: JsonConverter(typeof(StateConverter))] State Stage = State.Done);

            [JsonSerializable(typeof(WorkItem))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class SaveTools
            {
                [ZiarnoTool, Description("x")] public static string Save(WorkItem work) => "";
            }
            """);

        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.Contains("\\\"Stage\\\":{}", source, StringComparison.Ordinal);   // the converter reads text, so a number in the schema would be wrong
    }

    [Theory]
    [InlineData("public Amount() {} public Amount(List<string> items) => Items = items; [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)] public List<string> Items { get; } = new();", false)]
    [InlineData("public Amount(decimal gross) => Net = gross / 1.23m; public decimal Net { get; init; } public decimal Gross => Net * 1.23m;", false)]
    [InlineData("private readonly decimal _value; public Amount(decimal value) => _value = value; public decimal Value => _value;", true)]
    [InlineData("private readonly decimal _value; public Amount(decimal raw) => _value = raw; public decimal Value { get { return _value; } }", true)]
    [InlineData("public decimal Net { get; init; } public Amount(decimal value) => Net = value; public decimal Value => Net;", false)]
    [InlineData("public Amount(decimal raw) => Value = raw; public decimal Value { get; }", true)]
    [InlineData("public Amount(decimal raw) { Value = raw; } public decimal Value { get; }", true)]
    [InlineData("public Amount(decimal value) { Net = value; } public decimal Net { get; init; } public decimal Value { get { return Net; } }", false)]
    [InlineData("public Amount(decimal price) => Price = price; public decimal Price { get; init; } public string Currency { get; } = \"EUR\";", false)]
    public void Struct_diagnostics_distinguish_initializers_populated_collections_and_unbound_values(string members, bool refused)
    {
        var (diagnostics, compilation, _) = Run($$"""
            public readonly struct Amount { {{members}} }
            [JsonSerializable(typeof(Amount))]
            public sealed class Contract() : JsonSerializerContext(null)
            {
                public static Contract Default { get; } = new();
                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }
            [ZiarnoToolJson(typeof(Contract))]
            public static partial class Tools
            {
                [ZiarnoTool, Description("Save an amount.")] public static string Save(Amount amount) => "";
            }
            """);

        if (refused)
            Assert.Contains(diagnostics, d => d.Id == "ZTG002" && d.GetMessage().Contains("Amount.Value", StringComparison.Ordinal));
        else
        {
            Assert.Empty(diagnostics);
            Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        }
    }

    private readonly struct PopulatedBag
    {
        public PopulatedBag() { }
        public PopulatedBag(List<string> items) => Items = items;
        [System.Text.Json.Serialization.JsonObjectCreationHandling(System.Text.Json.Serialization.JsonObjectCreationHandling.Populate)]
        public List<string> Items { get; } = new();
    }

    [Fact]
    public void The_serializer_populates_the_collection_of_a_struct_with_a_default_constructor()
    {
        var bag = System.Text.Json.JsonSerializer.Deserialize<PopulatedBag>("""{"Items":["A","B"]}""");
        Assert.Equal(["A", "B"], bag.Items);
    }

    [Fact]
    public void A_nullable_constructor_argument_can_initialize_a_nonnullable_property()
    {
        var (diagnostics, compilation, source) = Run("""
            public sealed class Filter
            {
                public string Client { get; }
                [JsonConstructor] public Filter(string? client = null) => Client = client ?? "";
            }
            [JsonSerializable(typeof(Filter))]
            public sealed class Contract() : JsonSerializerContext(null)
            {
                public static Contract Default { get; } = new();
                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }
            [ZiarnoToolJson(typeof(Contract))]
            public static partial class Tools
            {
                [ZiarnoTool, Description("Filter.")] public static string Search(Filter filter) => filter.Client;
            }
            """);

        Assert.Empty(diagnostics);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.Contains("'Client':{'type':['string','null'],'default':null}", source.Replace("\\\"", "'", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void A_suppressed_null_default_does_not_make_a_required_service_optional()
    {
        var (diagnostics, compilation, source) = Run("""
            #nullable enable
            public static partial class Tools
            {
                [ZiarnoTool, Description("Read.")] public static string Read(ToolContext context = null!, IServiceProvider services = null!, string text = null!) => text;
            }
            """);

        Assert.Empty(diagnostics);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.Contains("= GetToolContext(arguments);", source, StringComparison.Ordinal);
        Assert.Contains("= GetServices(arguments, Name);", source, StringComparison.Ordinal);
        Assert.Contains("'text':{'type':'string'}", source.Replace("\\\"", "'", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    /// <summary>Without [JsonConstructor], the struct would silently discard the amount.</summary>
    [Theory]
    [InlineData("public Amount(decimal value) { Value = value; } public decimal Value { get; }", true)]
    [InlineData("public Amount(decimal value) { Value = value; } public Amount(int value) { Value = value; } public decimal Value { get; }", true)]
    [InlineData("[JsonConstructor] public Amount(decimal value) { Value = value; } public decimal Value { get; }", false)]
    [InlineData("public Amount(decimal value) { Value = value; } public decimal Value { get; init; }", false)]
    [InlineData("public decimal Net { get; init; } public decimal Value => Net * 2;", false)]
    public void A_struct_that_discards_JSON_values_produces_a_diagnostic(string members, bool refused)
    {
        var (generator, _, _) = Run($$"""
            public readonly struct Amount { {{members}} }

            public sealed record LineItem(string Name, Amount Price);

            [JsonSerializable(typeof(LineItem))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public static string Save(LineItem item) => "";
            }
            """);

        Assert.Equal(refused, generator.Any(d => d.Id == "ZTG002" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("Amount.Value", StringComparison.Ordinal)));
    }

    /// <summary>Use the format the serializer accepts in the schema.</summary>
    [Fact]
    public void Schemas_cover_list_converters_memory_and_default_null()
    {
        var (generator, compilation, source) = Run("""
            public sealed class Minutes : JsonConverter<TimeSpan>
            {
                public override TimeSpan Read(ref System.Text.Json.Utf8JsonReader reader, Type type, System.Text.Json.JsonSerializerOptions options) => TimeSpan.FromMinutes(reader.GetInt32());
                public override void Write(System.Text.Json.Utf8JsonWriter writer, TimeSpan value, System.Text.Json.JsonSerializerOptions options) => writer.WriteNumberValue(value.TotalMinutes);
            }

            public sealed class Line
            {
                public List<TimeSpan> Breaks { get; set; } = [];
                public ReadOnlyMemory<float> Measurements { get; set; }
                public Memory<byte> File { get; set; }
            }

            #nullable disable
            public sealed record Filter(string Client = null);
            #nullable restore
            public sealed record Strict(string Client = null!);

            [JsonSourceGenerationOptions(Converters = new[] { typeof(Minutes) })]
            [JsonSerializable(typeof(Line))]
            [JsonSerializable(typeof(Filter))]
            [JsonSerializable(typeof(Strict))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public static string Save(Line line, Filter filter, Strict strict) => "";
            }
            """);

        Assert.Empty(generator);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        var plain = source.Replace("\\\"", "'", StringComparison.Ordinal);
        Assert.Contains("'Breaks':{'type':'array','items':{}},"
            + "'Measurements':{'type':'array','items':{'type':'number'}},'File':{'type':'string','description':'bytes in base64'}}", plain, StringComparison.Ordinal);
        Assert.Contains("'filter':{'type':'object','properties':{'Client':{'type':['string','null'],'default':null}}}", plain, StringComparison.Ordinal);
        Assert.Contains("'strict':{'type':'object','properties':{'Client':{'type':'string'}}}", plain, StringComparison.Ordinal);
    }

    /// <summary>Optional image and JSON node results need no JSON context.</summary>
    [Fact]
    public void Nullable_content_and_JSON_node_results_are_supported()
    {
        var (generator, compilation, source) = Run("""
            public static partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public static Task<AIContent?> Image() => Task.FromResult<AIContent?>(null);
                [ZiarnoTool, Description("x")] public static System.Text.Json.Nodes.JsonNode? Node() => null;
                [ZiarnoTool, Description("x")] public static IReadOnlyList<AIContent?> ListItems() => [];
            }
            """);

        Assert.Empty(generator);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        Assert.DoesNotContain("JsonResult(", source, StringComparison.Ordinal);
    }

    /// <summary>In nullable-oblivious code a null default makes a context or service optional.</summary>
    [Fact]
    public void Context_and_service_parameters_with_default_null_are_optional()
    {
        var (generator, compilation, source) = Run("""
            #nullable disable
            public static partial class Narzedzia
            {
                [ZiarnoTool, Description("x")] public static string A(ToolContext context = null, IServiceProvider services = null) => "";
                [ZiarnoTool, Description("x")] public static string B(ToolContext context, IServiceProvider services) => "";
            }
            """);

        Assert.Empty(generator);
        Assert.True(compilation.IsEmpty, string.Join(Environment.NewLine, compilation));
        var optional = source[source.IndexOf("class __ZiarnoTool_A", StringComparison.Ordinal)..source.IndexOf("class __ZiarnoTool_B", StringComparison.Ordinal)];
        Assert.Contains("= FindToolContext(arguments);", optional, StringComparison.Ordinal);
        Assert.Contains("= arguments.Services;", optional, StringComparison.Ordinal);
        var needed = source[source.IndexOf("class __ZiarnoTool_B", StringComparison.Ordinal)..];
        Assert.Contains("= GetToolContext(arguments);", needed, StringComparison.Ordinal);
        Assert.Contains("= GetServices(arguments, Name);", needed, StringComparison.Ordinal);
    }

#if NET11_0_OR_GREATER
    /// <summary>Derived types chosen by the JSON generator or by code of the application: their values could not be checked before the call.</summary>
    [Theory]
    [InlineData("[JsonPolymorphic(InferClosedTypePolymorphism = true)]", "", true)]
    [InlineData("", "[JsonSourceGenerationOptions(InferClosedTypePolymorphism = true)]", true)]
    [InlineData("[JsonPolymorphic(TypeClassifier = typeof(object)), JsonDerivedType(typeof(Open), \"open\")]", "", true)]
    [InlineData("[JsonDerivedType(typeof(Open), \"open\")]", "[JsonSourceGenerationOptions(InferClosedTypePolymorphism = true)]", false)]
    public void Derived_types_unknown_at_compile_time_give_ZTG002(string type, string context, bool refused)
    {
        var (generator, _, _) = Run($$"""
            {{type}}
            public abstract record Command;

            public sealed record Open(int Door) : Command;

            {{context}}
            [JsonSerializable(typeof(Command))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class Tools
            {
                [ZiarnoTool, Description("Runs.")]
                public static string Run(Command command) => "ok";
            }
            """);

        Assert.Equal(refused, generator.Any(d => d.Id == "ZTG002" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("parameter command", StringComparison.Ordinal)));
    }

    /// <summary>A name that code of the application makes up would leave the field out of the schema and of the checks.</summary>
    [Theory]
    [InlineData("[OwnNames]", true)]
    [InlineData("[JsonNamingPolicy(JsonKnownNamingPolicy.SnakeCaseLower)]", false)]
    [InlineData("[OwnNames, JsonPropertyName(\"door\")]", false)]
    public void Name_unknown_at_compile_time_gives_ZTG002(string member, bool refused)
    {
        var (generator, _, _) = Run($$"""
            public sealed class OwnNamesAttribute() : JsonNamingPolicyAttribute(System.Text.Json.JsonNamingPolicy.CamelCase);

            public sealed class Command
            {
                {{member}}
                public int Door { get; set; }
            }

            [JsonSerializable(typeof(Command))]
            public sealed class AppJson() : JsonSerializerContext(null)
            {
                public static AppJson Default { get; } = new();

                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;

                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(AppJson))]
            public static partial class Tools
            {
                [ZiarnoTool, Description("Runs.")]
                public static string Run(Command command) => "ok";
            }
            """);

        Assert.Equal(refused, generator.Any(d => d.Id == "ZTG002" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("parameter command", StringComparison.Ordinal)));
    }
#endif
}

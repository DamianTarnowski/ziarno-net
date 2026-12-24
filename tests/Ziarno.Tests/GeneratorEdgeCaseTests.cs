using System.Collections.Immutable;
using System.Net;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.AI;
using Ziarno.Generators;
using Ziarno.Testing;

#pragma warning disable ZIARNO011, ZIARNO021, ZIARNO025

namespace Ziarno.Tests;

/// <summary>
/// Regression tests for the hardening of <c>Ziarno.Generators</c> (no public API changes).
/// </summary>
public sealed class GeneratorEdgeCaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string GeneratorUsings = """
        using System;
        using System.Collections.Concurrent;
        using System.Collections.Generic;
        using System.Collections.Immutable;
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

    private static readonly ImmutableDictionary<string, ReportDiagnostic> UnifiedWarnings =
        ImmutableDictionary<string, ReportDiagnostic>.Empty.Add("CS1701", ReportDiagnostic.Suppress).Add("CS1702", ReportDiagnostic.Suppress);

    private static (ImmutableArray<Diagnostic> Generator, ImmutableArray<Diagnostic> Compilation, string Source) RunGenerator(string code, string path = "Narzedzia.cs")
    {
        var compilation = CSharpCompilation.Create(
            "EdgeCases",
            [CSharpSyntaxTree.ParseText(GeneratorUsings + code, new CSharpParseOptions(LanguageVersion.Latest), path: path, cancellationToken: Ct)],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
                .WithSpecificDiagnosticOptions(UnifiedWarnings));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ToolGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, Ct);
        var source = string.Join("\n", driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()));
        return (diagnostics, output.GetDiagnostics(Ct).Where(d => d.Severity >= DiagnosticSeverity.Warning).ToImmutableArray(), source);
    }

    // =========================================================================
    // Ziarno.Generators
    // =========================================================================

    [Fact]
    public void Generator_supports_cyclic_collections_dictionaries_and_a_namespace_with_a_keyword()
    {
        var (gen, comp, source) = RunGenerator("""
            namespace Demo.@event;

            public sealed class NodeList : List<NodeList> { }
            public sealed class TreeMap : Dictionary<string, TreeMap> { }
            public sealed record Payload(NodeList Nodes, TreeMap Map, ImmutableDictionary<string, int> Tags, ConcurrentDictionary<string, string> Extra);

            [JsonSerializable(typeof(Payload))]
            [JsonSerializable(typeof(NodeList))]
            [JsonSerializable(typeof(TreeMap))]
            public sealed class PayloadJson() : JsonSerializerContext(null)
            {
                public static PayloadJson Default { get; } = new();
                protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
            }

            [ZiarnoToolJson(typeof(PayloadJson))]
            public sealed partial class Narzedzia
            {
                [ZiarnoTool("zapisz"), Description("Zapisuje drzewiasty ładunek")]
                public string Zapisz(Payload payload) => "ok";
            }
            """);

        Assert.Empty(gen);
        Assert.Empty(comp);
        Assert.Contains("namespace Demo.@event", source, StringComparison.Ordinal);
        Assert.Contains("additionalProperties", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Generator_rejects_a_newline_in_the_name_an_unsupported_nullable_result_a_duplicate_argument_and_a_file_class()
    {
        // A newline at the end of the tool name must give ZTG010 (\z instead of $).
        var (badName, _, _) = RunGenerator("""
            namespace Demo;
            public sealed partial class N1
            {
                [ZiarnoTool("foo\n"), Description("Opis")]
                public string Test() => "ok";
            }
            """);
        Assert.Contains(badName, d => d.Id == "ZTG010");

        // TimeSpan? as a result must give ZTG008 instead of an empty InvokeCoreAsync (CS0161).
        var (badReturn, _, _) = RunGenerator("""
            namespace Demo;
            public sealed partial class N2
            {
                [ZiarnoTool("czas"), Description("Opis")]
                public TimeSpan? Czas() => null;
            }
            """);
        Assert.Contains(badReturn, d => d.Id == "ZTG008");

        // A repeated named argument in the attribute must not throw ArgumentException in ToDictionary.
        var (dupArg, _, _) = RunGenerator("""
            namespace Demo;
            public sealed partial class N3
            {
                [ZiarnoTool(Writes = true, Writes = false), Description("Opis")]
                public string Test() => "ok";
            }
            """);
        Assert.DoesNotContain(dupArg, d => d.Id == "CS8785");

        // file partial class -> ZTG012 (a separate .g.cs file cannot extend it).
        var (fileClass, _, _) = RunGenerator("""
            namespace Demo;
            file sealed partial class N4
            {
                [ZiarnoTool("tajne"), Description("Opis")]
                public string Test() => "ok";
            }
            """);
        Assert.Contains(fileClass, d => d.Id == "ZTG012");
    }

    private sealed class StubChatClient(Func<IEnumerable<ChatMessage>, ChatResponse> respond) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(respond(messages));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

}

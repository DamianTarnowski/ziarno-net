using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Xunit;
using Ziarno.Budgets;
using Ziarno.Providers;

#pragma warning disable ZIARNO006
#pragma warning disable ZIARNO015

namespace Ziarno.Tests;

public sealed class StrictSchemaAndRuntimeAsyncTests
{
    private sealed record StepVariable(
        [property: Description("Nazwa zmiennej we wzorze")] string Name,
        [property: Description("Wartość minimalna suwaka")] double Min,
        [property: Description("Wartość maksymalna suwaka")] double Max);

    private sealed record MiniQuestion(
        [property: Description("Treść pytania")] string Prompt,
        [property: Description("Poprawna odpowiedź")] string Answer);

    private sealed record InteractiveStepSpec(
        [property: Description("Tytuł etapu")] string Title,
        [property: Description("Główne zmienne wzoru")] IReadOnlyList<StepVariable> PrimaryVariables,
        [property: Description("Dodatkowe zmienne pomocnicze")] IReadOnlyList<StepVariable>? HelperVariables,
        [property: Description("Pytanie wstępne")] MiniQuestion Warmup,
        [property: Description("Pytanie podsumowujące")] MiniQuestion? Summary);

    private sealed record RecursiveTreeNode(string Label, IReadOnlyList<RecursiveTreeNode>? Children);

    [Fact]
    public void StrictSchema_InlinesRepeatedRecordReferencesFromMeaiForOpenAIAndAnthropic()
    {
        var rawSchema = AIJsonUtilities.CreateJsonSchema(typeof(InteractiveStepSpec));
        Assert.Contains("\"$ref\"", rawSchema.GetRawText(), StringComparison.Ordinal);

        var openAiStrict = StrictSchema.TryCreate(rawSchema, requireAll: true);
        Assert.NotNull(openAiStrict);
        var openAiJson = openAiStrict!.ToJsonString();
        Assert.DoesNotContain("\"$ref\"", openAiJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"$defs\"", openAiJson, StringComparison.Ordinal);
        Assert.True(StrictSchema.IsCompatible(openAiStrict));

        var props = openAiStrict["properties"]!.AsObject();
        Assert.Equal("Pytanie wstępne", (string?)props["warmup"]?["description"]);
        Assert.Contains("Pytanie podsumowujące", (string?)props["summary"]?["description"] ?? "", StringComparison.Ordinal);

        var anthropicUnsupported = new HashSet<string>(StringComparer.Ordinal) { "minimum", "maximum", "minLength", "maxLength" };
        var anthropicStrict = StrictSchema.TryCreate(rawSchema, requireAll: false, anthropicUnsupported);
        Assert.NotNull(anthropicStrict);
        Assert.DoesNotContain("\"$ref\"", anthropicStrict!.ToJsonString(), StringComparison.Ordinal);
        Assert.True(StrictSchema.IsCompatible(anthropicStrict));
    }

    [Fact]
    public void StrictSchema_InlinesLocalDefsAndEscapedJsonPointers()
    {
        using var doc = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "first": { "$ref": "#/$defs/a~1b~0c", "description": "Pierwsze pole" },
                "second": { "$ref": "#/$defs/a~1b~0c", "description": "Drugie pole" }
              },
              "required": ["first", "second"],
              "$defs": {
                "a/b~c": {
                  "type": "object",
                  "properties": {
                    "code": { "type": "string" }
                  },
                  "required": ["code"]
                }
              }
            }
            """);

        var strict = StrictSchema.TryCreate(doc.RootElement, requireAll: true);
        Assert.NotNull(strict);
        var json = strict!.ToJsonString();
        Assert.DoesNotContain("\"$ref\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"$defs\"", json, StringComparison.Ordinal);
        Assert.Equal("Pierwsze pole", (string?)strict["properties"]?["first"]?["description"]);
        Assert.Equal("Drugie pole", (string?)strict["properties"]?["second"]?["description"]);
        Assert.False((bool)strict["properties"]!["first"]!["additionalProperties"]!);
    }

    [Fact]
    public void StrictSchema_HandlesRecursiveAndExternalReferencesWithoutInfiniteLoop()
    {
        var recursiveRaw = AIJsonUtilities.CreateJsonSchema(typeof(RecursiveTreeNode));
        // MEAI writes the recursion of a tree type as {"$ref":"#"}. OpenAI strict mode accepts it (recursion through the root), so the
        // schema stays strict; Anthropic does not accept recursive schemas, so the result there is null (no strict).
        Assert.Contains("\"$ref\":\"#\"", recursiveRaw.GetRawText(), StringComparison.Ordinal);
        var recursiveStrict = StrictSchema.TryCreate(recursiveRaw, requireAll: true);
        Assert.NotNull(recursiveStrict);
        Assert.Contains("\"$ref\":\"#\"", recursiveStrict!.ToJsonString(), StringComparison.Ordinal);
        Assert.True(StrictSchema.IsCompatible(recursiveStrict));
        Assert.Null(StrictSchema.TryCreate(recursiveRaw, requireAll: false, removeKeywords: null, allowRecursion: false));

        using var externalDoc = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "item": { "$ref": "https://example.invalid/item.json" }
              },
              "required": ["item"]
            }
            """);
        Assert.Null(StrictSchema.TryCreate(externalDoc.RootElement, requireAll: true));

        // A clean recursive schema with #/$defs/Node and no keywords next to $ref is strict compatible.
        using var cleanDefsDoc = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "root": { "$ref": "#/$defs/Node" }
              },
              "required": ["root"],
              "additionalProperties": false,
              "$defs": {
                "Node": {
                  "type": "object",
                  "properties": {
                    "label": { "type": "string" },
                    "next": {
                      "anyOf": [
                        { "$ref": "#/$defs/Node" },
                        { "type": "null" }
                      ]
                    }
                  },
                  "required": ["label", "next"],
                  "additionalProperties": false
                }
              }
            }
            """);
        var cleanRecursive = StrictSchema.TryCreate(cleanDefsDoc.RootElement, requireAll: true);
        Assert.NotNull(cleanRecursive);
        Assert.True(StrictSchema.IsCompatible(cleanRecursive!));
    }
}

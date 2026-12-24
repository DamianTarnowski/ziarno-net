using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.OpenAI;
using Ziarno.Providers;

#pragma warning disable ZIARNO006

namespace Ziarno.Tests;

/// <summary>
/// Recursive schemas in strict mode: OpenAI accepts recursion through the root (<c>#</c>) and <c>#/$defs/…</c>; Anthropic does not
/// accept recursive schemas ("Recursive schemas — not supported"), so there the tool and the format are sent without strict.
/// </summary>
public sealed class StrictSchemaRecursionTests
{
    [Description("Pozycja planu kont")]
    private sealed record Account(
        [property: Description("Numer konta")] string Number,
        [property: Description("Konta podrzędne")] IReadOnlyList<Account> Children);

    private sealed record Org(string Name, Org? Parent);

    private sealed record Holder(Account Root);

    private static readonly AnthropicSettings Anthropic = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    [Fact]
    public void Tree_with_a_reference_to_the_root_is_strict_for_OpenAI_and_not_strict_for_Anthropic()
    {
        var schema = AIJsonUtilities.CreateJsonSchema(typeof(Account));
        var openAi = StrictSchema.TryCreate(schema, requireAll: true);
        Assert.NotNull(openAi);
        Assert.True(StrictSchema.IsCompatible(openAi!));
        Assert.False((bool)openAi!["additionalProperties"]!);

        // Every recursive reference stands alone (no description next to it: OpenAI strict mode rejects keywords next to $ref).
        foreach (var reference in Descendants(openAi).OfType<JsonObject>().Where(o => o.ContainsKey("$ref")))
        {
            Assert.Single(reference);
            Assert.Equal("#", reference["$ref"]!.GetValue<string>());
        }

        Assert.Null(StrictSchema.TryCreate(schema, requireAll: false, removeKeywords: null, allowRecursion: false));
    }

    /// <summary>A keyword next to <c>$ref</c> applies together with the referenced schema, so it must not replace a different constraint.</summary>
    [Theory]
    [InlineData("\"enum\":[\"a\",\"c\"]", false)]
    [InlineData("\"enum\":[\"a\",\"b\"]", true)]
    [InlineData("\"type\":\"integer\"", false)]
    [InlineData("\"description\":\"The chosen option\"", true)]
    [InlineData("\"pattern\":\"^a\"", true)]
    public void Constraint_next_to_a_reference_does_not_replace_the_constraint_of_the_target(string sibling, bool strict)
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"choice":{"$ref":"#/$defs/option",SIBLING}},"required":["choice"],"additionalProperties":false,
             "$defs":{"option":{"type":"string","enum":["a","b"],"description":"An option"}}}
            """.Replace("SIBLING", sibling, StringComparison.Ordinal));

        var result = StrictSchema.TryCreate(schema.RootElement, requireAll: true);

        Assert.Equal(strict, result is not null);
        if (result is not null)
        {
            Assert.Equal("""["a","b"]""", result["properties"]!["choice"]!["enum"]!.ToJsonString());
        }
    }

    [Fact]
    public void Optional_parent_of_the_same_type_stays_without_strict()
    {
        // MEAI writes an optional field of its own type as a cycle through #/properties/parent (not #). Strict mode does not accept a pointer
        // other than # and #/$defs, so the schema is sent without strict to both providers.
        var schema = AIJsonUtilities.CreateJsonSchema(typeof(Org));
        Assert.Contains("#/properties/parent", schema.GetRawText(), StringComparison.Ordinal);
        Assert.Null(StrictSchema.TryCreate(schema, requireAll: true));
        Assert.Null(StrictSchema.TryCreate(schema, requireAll: false, removeKeywords: null, allowRecursion: false));
    }

    [Fact]
    public void Description_next_to_a_root_reference_is_removed_and_a_cycle_through_properties_stays_without_strict()
    {
        using var described = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "name": { "type": "string" },
                "next": { "anyOf": [{ "description": "Następny węzeł", "$ref": "#" }, { "type": "null" }] }
              },
              "required": ["name", "next"]
            }
            """);
        var strict = StrictSchema.TryCreate(described.RootElement, requireAll: true);
        Assert.NotNull(strict);
        Assert.Equal("""{"$ref":"#"}""", strict!["properties"]!["next"]!["anyOf"]![0]!.ToJsonString());

        // A cycle through a #/properties/… pointer (neither # nor #/$defs) is not accepted by strict mode, so there is no strict.
        using var cyclic = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "node": {
                  "type": "object",
                  "properties": { "child": { "$ref": "#/properties/node" } },
                  "required": ["child"]
                }
              },
              "required": ["node"]
            }
            """);
        Assert.Null(StrictSchema.TryCreate(cyclic.RootElement, requireAll: true));
    }

    [Fact]
    public void Tree_type_under_a_field_expands_only_up_to_the_cycle()
    {
        // A record with a field of a tree type: MEAI points to the cycle through #/properties/root, so it stays without strict.
        var schema = AIJsonUtilities.CreateJsonSchema(typeof(Holder));
        var strict = StrictSchema.TryCreate(schema, requireAll: true);
        if (strict is not null)
        {
            Assert.True(StrictSchema.IsCompatible(strict));
        }

        Assert.Null(StrictSchema.TryCreate(schema, requireAll: false, removeKeywords: null, allowRecursion: false));
    }

    [Fact]
    public void Provider_requests_with_a_tree_type()
    {
        var format = ChatResponseFormat.ForJsonSchema(AIJsonUtilities.CreateJsonSchema(typeof(Account)), "konto");
        var openAi = ResponsesRequest.Build(
            [new ChatMessage(ChatRole.User, "Plan kont.")], new ChatOptions { ModelId = "gpt-6-luna", ResponseFormat = format },
            ResponsesRequestTests.Settings, stream: false);
        Assert.True(openAi["text"]!["format"]!["strict"]!.GetValue<bool>());

        var tool = AIFunctionFactory.CreateDeclaration("zapisz_plan", "Zapisuje plan kont.", AIJsonUtilities.CreateJsonSchema(typeof(Holder)));
        var anthropic = AnthropicRequest.Build(
            [new ChatMessage(ChatRole.User, "Plan kont.")],
            new ChatOptions { ModelId = "claude-haiku-5-5", ResponseFormat = format, Tools = [tool] },
            Anthropic, stream: false, useFallback: false);
        Assert.Null(anthropic["output_config"]?["format"]);
        Assert.Null(anthropic["tools"]![0]!["strict"]);
    }

    private static IEnumerable<JsonNode> Descendants(JsonNode node)
    {
        yield return node;
        IEnumerable<JsonNode?> children = node switch
        {
            JsonObject obj => obj.Select(p => p.Value),
            JsonArray array => array,
            _ => [],
        };
        foreach (var child in children.OfType<JsonNode>())
        {
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    private static JsonElement Schema(string property) =>
        JsonDocument.Parse($$"""{"type":"object","properties":{"id":{{property}}},"required":["id"]}""").RootElement.Clone();

    /// <summary>The only composition in OpenAI strict mode is <c>anyOf</c>; it rejects <c>oneOf</c> with a 400, so <c>oneOf</c> is sent as <c>anyOf</c>.</summary>
    [Fact]
    public void OneOf_is_sent_to_OpenAI_as_anyOf_in_a_tool_and_in_the_response_schema()
    {
        var schema = Schema("""{"type":"array","items":{"oneOf":[{"type":"string"},{"type":"integer"}]}}""");

        var strict = StrictSchema.TryCreate(schema, requireAll: true)!;
        Assert.Equal(2, strict["properties"]!["id"]!["items"]!["anyOf"]!.AsArray().Count);
        Assert.DoesNotContain("oneOf", strict.ToJsonString(), StringComparison.Ordinal);

        var options = new ChatOptions
        {
            ModelId = "gpt-6-luna",
            Tools = [AIFunctionFactory.CreateDeclaration("search", "Searches.", schema)],
            ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, "x"),
        };
        var body = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "?")], options, ResponsesRequestTests.Settings, stream: false);
        Assert.True((bool)body["tools"]![0]!["strict"]!);
        Assert.True((bool)body["text"]!["format"]!["strict"]!);
        Assert.DoesNotContain("oneOf", body.ToJsonString(), StringComparison.Ordinal);

        // The Anthropic path is unchanged.
        Assert.Contains("oneOf", StrictSchema.TryCreate(schema, requireAll: false)!.ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"allOf":[{"type":"string"},{"type":"string"}]}""")]
    [InlineData("""{"type":"string","not":{"type":"string","enum":["x"]}}""")]
    [InlineData("""{"type":"string","if":{"type":"string"},"then":{"type":"string"},"else":{"type":"string"}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}},"dependentRequired":{"a":["a"]}}""")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}},"dependentSchemas":{"a":{"type":"object","properties":{}}}}""")]
    [InlineData("""{"anyOf":[{"type":"string"}],"oneOf":[{"type":"string"},{"type":"integer"}]}""")]
    public void Composition_outside_OpenAI_strict_mode_is_sent_with_the_original_schema_without_strict(string property)
    {
        var schema = Schema(property);

        Assert.Null(StrictSchema.TryCreate(schema, requireAll: true));

        var options = new ChatOptions { ModelId = "gpt-6-luna", Tools = [AIFunctionFactory.CreateDeclaration("search", "Searches.", schema)] };
        var tool = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "?")], options, ResponsesRequestTests.Settings, stream: false)["tools"]![0]!;
        Assert.False((bool)tool["strict"]!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(schema.GetRawText()), tool["parameters"]));
    }

    [Fact]
    public void Fields_and_values_named_like_keywords_and_anyOf_stay_strict()
    {
        using var document = JsonDocument.Parse("""
            {"type":"object","properties":{"oneOf":{"type":"string","enum":["allOf","not"]},"not":{"anyOf":[{"type":"string"},{"type":"null"}]},"if":{"type":"integer"}},"required":["oneOf","not","if"]}
            """);

        var strict = StrictSchema.TryCreate(document.RootElement, requireAll: true)!;

        Assert.Equal(["oneOf", "not", "if"], strict["properties"]!.AsObject().Select(p => p.Key));
        Assert.Equal(2, strict["properties"]!["not"]!["anyOf"]!.AsArray().Count);

        // OpenAI also rejects a root with anyOf, so oneOf at the root is not converted.
        using var root = JsonDocument.Parse("""{"oneOf":[{"type":"object","properties":{}},{"type":"object","properties":{"a":{"type":"string"}}}]}""");
        Assert.Null(StrictSchema.TryCreate(root.RootElement, requireAll: true));
    }

    /// <summary>With alternatives that exclude each other, "exactly one" and "at least one" accept the same values.</summary>
    [Theory]
    [InlineData("""{"oneOf":[{"type":"string"},{"type":"integer"},{"type":"boolean"},{"type":"null"}]}""")]
    [InlineData("""{"oneOf":[{"type":["string","null"]},{"type":"number"}]}""")]
    [InlineData("""{"oneOf":[{"type":"string","enum":["a","b"]},{"type":"string","enum":["c"]}]}""")]
    [InlineData("""{"type":"string","oneOf":[{"const":"a","title":"First"},{"const":"b","title":"Second"}]}""")]
    [InlineData("""{"oneOf":[{"type":"integer","enum":[1,2]},{"type":"number","enum":[2.5]}]}""")]
    [InlineData("""{"oneOf":[{"type":"object","properties":{"kind":{"type":"string","const":"a"},"x":{"type":"string"}},"required":["kind"]},{"type":"object","properties":{"kind":{"type":"string","enum":["b","c"]},"x":{"type":"string"}},"required":["kind"]}]}""")]
    [InlineData("""{"oneOf":[{"type":["object","null"],"properties":{"kind":{"const":"a"}},"required":["kind"]},{"type":"object","properties":{"kind":{"const":"b"}},"required":["kind"]}]}""")]
    [InlineData("""{"oneOf":[{"anyOf":[{"type":"string"},{"type":"null"}]},{"type":"integer"}]}""")]
    [InlineData("""{"oneOf":[{"type":"object","properties":{"at":{"type":"object","properties":{"kind":{"const":"a"}},"required":["kind"]}},"required":["at"]},{"type":"object","properties":{"at":{"type":"object","properties":{"kind":{"const":"b"}},"required":["kind"]}},"required":["at"]}]}""")]
    // One object needs a field that the other does not have: a strict object has exactly the declared fields.
    [InlineData("""{"oneOf":[{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]},{"type":"object","properties":{"b":{"type":"string"}},"required":["b"]}]}""")]
    [InlineData("""{"oneOf":[{"type":"object","properties":{"id":{"type":"integer"}},"required":["id"],"additionalProperties":false},{"type":"object","properties":{"name":{"type":"string"}},"required":["name"],"additionalProperties":false}]}""")]
    [InlineData("""{"oneOf":[{"type":"object","properties":{"id":{"type":"integer"}},"additionalProperties":false},{"type":"object","properties":{"id":{"type":"integer"},"name":{"type":"string"}},"required":["name"]}]}""")]
    public void OneOf_with_alternatives_that_exclude_each_other_stays_strict(string property)
    {
        var strict = StrictSchema.TryCreate(Schema(property), requireAll: true);

        Assert.NotNull(strict);
        Assert.DoesNotContain("oneOf", strict.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// A value of the strict version that fits two alternatives of the original is invalid for oneOf and valid for anyOf, so the schema has no
    /// strict version. An open object, or one with patternProperties, may accept the fields of the other even when it does not declare them.
    /// </summary>
    [Theory]
    [InlineData("""{"oneOf":[{"type":"string","enum":["a","b"]},{"type":"string","enum":["b","c"]}]}""")]
    [InlineData("""{"oneOf":[{"type":"string","enum":["a"]},{"type":"string"}]}""")]
    [InlineData("""{"oneOf":[{"type":"integer"},{"type":"number"}]}""")]
    [InlineData("""{"oneOf":[{"type":"integer","const":1},{"type":"number","const":1.0}]}""")]
    [InlineData("""{"oneOf":[{"type":["string","null"]},{"type":["integer","null"]}]}""")]
    [InlineData("""{"oneOf":[{"type":"string","enum":["a"]},{"type":"string","enum":["b"]},{"type":"string","enum":["a"]}]}""")]
    [InlineData("""{"oneOf":[{"type":"object","properties":{"kind":{"const":"a"}},"required":["kind"]},{"type":"object","properties":{"kind":{"type":"string"}},"required":["kind"]}]}""")]
    [InlineData("""{"oneOf":[{"type":"object","properties":{"id":{"type":"integer"}},"required":["id"],"additionalProperties":true},{"type":"object","properties":{"id":{"type":"integer"},"name":{"type":"string"}},"required":["name"],"additionalProperties":false}]}""")]
    [InlineData("""{"oneOf":[{"type":"object","properties":{"id":{"type":"integer"}},"patternProperties":{"^n":{}},"additionalProperties":false},{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}]}""")]
    [InlineData("""{"oneOf":[{"type":"array","items":{"type":"string"}},{"type":"array","items":{"type":"integer"}}]}""")]   // the empty array
    [InlineData("""{"anyOf":[{"type":"object","properties":{"in":{"oneOf":[{"type":"string"},{"type":"string"}]}}},{"type":"null"}]}""")]
    public void OneOf_with_alternatives_that_may_overlap_has_no_strict_version(string property) =>
        Assert.Null(StrictSchema.TryCreate(Schema(property), requireAll: true));

    [Theory]
    [InlineData("""{"type":"null"}""", true)]
    [InlineData("""{"type":"object","properties":{"kind":{"const":"leaf"}},"required":["kind"],"additionalProperties":false}""", true)]
    [InlineData("""{"type":"object","properties":{"name":{"type":"string"}},"required":["name"],"additionalProperties":false}""", true)]
    [InlineData("""{"type":"object","properties":{"kind":{"type":"string"},"next":{"type":"string"}},"required":["kind"],"additionalProperties":false}""", true)]   // next is text in one and an object in the other
    [InlineData("""{"type":"object","properties":{"kind":{"type":"string"},"next":{"$ref":"#/$defs/node"}},"required":["kind","next"],"additionalProperties":false}""", false)]
    [InlineData("""{"$ref":"#/$defs/node"}""", false)]
    public void Recursive_reference_in_oneOf_is_compared_by_its_target(string other, bool strict)
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"root":{"$ref":"#/$defs/node"}},"required":["root"],
             "$defs":{"node":{"type":"object","properties":{"kind":{"const":"branch"},"next":{"oneOf":[{"$ref":"#/$defs/node"},OTHER]}},"required":["kind","next"],"additionalProperties":false}}}
            """.Replace("OTHER", other, StringComparison.Ordinal));

        Assert.Equal(strict, StrictSchema.TryCreate(schema.RootElement, requireAll: true) is not null);
    }

    /// <summary>Strict mode needs every field in required and no default, also in $defs, where a recursive type stays.</summary>
    [Theory]
    [InlineData("$defs")]
    [InlineData("definitions")]
    public void Optional_field_of_a_recursive_definition_is_required_in_the_strict_version(string definitions)
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"root":{"$ref":"#/DEFS/node"}},"required":["root"],
             "DEFS":{"node":{"type":"object","properties":{"name":{"type":"string"},"size":{"type":["integer","null"],"default":null},
              "child":{"anyOf":[{"$ref":"#/DEFS/node"},{"type":"null"}]}},"required":["name"],"additionalProperties":false}}}
            """.Replace("DEFS", definitions, StringComparison.Ordinal));

        var node = StrictSchema.TryCreate(schema.RootElement, requireAll: true)![definitions]!["node"]!;

        Assert.Equal(["name", "size", "child"], node["required"]!.AsArray().Select(n => (string)n!));
        Assert.Null(node["properties"]!["size"]!["default"]);
        Assert.Equal(["name", "size", "child"], node["properties"]!["child"]!["anyOf"]![0]!["required"]!.AsArray().Select(n => (string)n!));
    }

    /// <summary>
    /// Strict mode requires every field, so an optional child that is neither null nor a list could never end: a server that enforces the
    /// schema would nest it until the output limit.
    /// </summary>
    [Theory]
    [InlineData("""{"$ref":"#/$defs/node"}""", false)]
    [InlineData("""{"type":"object","properties":{"inner":{"$ref":"#/$defs/node"}},"required":["inner"],"additionalProperties":false}""", false)]
    [InlineData("""{"type":"array","minItems":1,"items":{"$ref":"#/$defs/node"}}""", false)]
    [InlineData("""{"type":"array","minItems":1.0,"items":{"$ref":"#/$defs/node"}}""", false)]
    [InlineData("""{"type":"array","minItems":1e0,"items":{"$ref":"#/$defs/node"}}""", false)]
    [InlineData("""{"type":"array","minItems":0.0,"items":{"$ref":"#/$defs/node"}}""", true)]
    [InlineData("""{"type":"object","properties":{},"required":[],"additionalProperties":false,"anyOf":[{"$ref":"#/$defs/node"},{"type":"null"}]}""", false)]
    [InlineData("""{"type":"string","anyOf":[{"$ref":"#/$defs/node"},{"type":"null"}]}""", false)]
    [InlineData("""{"type":["string","null"],"anyOf":[{"$ref":"#/$defs/node"},{"type":"null"}]}""", true)]
    [InlineData("""{"type":"object","properties":{"next":{"$ref":"#/$defs/node"}},"required":["next"],"additionalProperties":false,"anyOf":[{"type":"object","properties":{},"required":[],"additionalProperties":false}]}""", false)]
    [InlineData("""{"type":["object","null"],"properties":{"next":{"$ref":"#/$defs/node"}},"required":["next"],"additionalProperties":false,"anyOf":[{"type":"object","properties":{},"required":[],"additionalProperties":false},{"$ref":"#/$defs/node"}]}""", false)]
    [InlineData("""{"type":["object","null"],"properties":{"next":{"$ref":"#/$defs/node"}},"required":["next"],"additionalProperties":false,"anyOf":[{"type":"object","properties":{},"required":[],"additionalProperties":false},{"type":"null"}]}""", false)]   // no object fits
    [InlineData("""{"type":["array","string"],"minItems":1,"items":{"$ref":"#/$defs/node"},"anyOf":[{"type":"array","items":{"type":"string"}},{"type":"null"}]}""", false)]
    [InlineData("""{"type":"array","items":{"$ref":"#/$defs/node"}}""", true)]
    [InlineData("""{"anyOf":[{"$ref":"#/$defs/node"},{"type":"null"}]}""", true)]
    [InlineData("""{"anyOf":[{"$ref":"#/$defs/node"},{"type":"string"}]}""", true)]
    public void Recursive_type_without_a_finite_value_has_no_strict_version(string child, bool strict)
    {
        using var definitions = JsonDocument.Parse("""
            {"type":"object","properties":{"root":{"$ref":"#/$defs/node"}},"required":["root"],"additionalProperties":false,
             "$defs":{"node":{"type":"object","properties":{"name":{"type":"string"},"child":CHILD},"required":["name"],"additionalProperties":false}}}
            """.Replace("CHILD", child, StringComparison.Ordinal));
        using var root = JsonDocument.Parse("""
            {"type":"object","properties":{"name":{"type":"string"},"child":CHILD},"required":["name"],"additionalProperties":false}
            """.Replace("CHILD", child.Replace("#/$defs/node", "#", StringComparison.Ordinal), StringComparison.Ordinal));

        Assert.Equal(strict, StrictSchema.TryCreate(definitions.RootElement, requireAll: true) is not null);
        Assert.Equal(strict, StrictSchema.TryCreate(root.RootElement, requireAll: true) is not null);
    }

    /// <summary>Only the types that the schema uses count, also when a reference points inside a definition.</summary>
    [Theory]
    [InlineData("""{"type":"string"}""", true)]
    [InlineData("""{"$ref":"#/$defs/node"}""", false)]
    [InlineData("""{"$ref":"#/$defs/node/properties/child"}""", false)]
    [InlineData("""{"$ref":"#/$defs/outer/properties/part"}""", false)]
    [InlineData("""{"$ref":"#/$defs/list/properties/part"}""", true)]
    public void Only_the_used_types_need_a_finite_value(string used, bool strict)
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"value":USED},"required":["value"],"additionalProperties":false,"$defs":{
             "node":{"type":"object","properties":{"child":{"$ref":"#/$defs/node"}},"required":["child"],"additionalProperties":false},
             "outer":{"type":"object","properties":{"part":{"type":"object","properties":{"next":{"$ref":"#/$defs/outer/properties/part"}},
              "required":["next"],"additionalProperties":false}},"required":["part"],"additionalProperties":false},
             "list":{"type":"object","properties":{"part":{"type":"object","properties":{"next":{"type":"array","items":{"$ref":"#/$defs/list/properties/part"}}},
              "required":["next"],"additionalProperties":false}},"required":["part"],"additionalProperties":false}}}
            """.Replace("USED", used, StringComparison.Ordinal));

        Assert.Equal(strict, StrictSchema.TryCreate(schema.RootElement, requireAll: true) is not null);
    }

    /// <summary>A union that refers to itself has no end when it is expanded, so nothing is proven about it.</summary>
    [Fact]
    public void Union_that_refers_to_itself_in_oneOf_has_no_strict_version()
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"root":{"$ref":"#/$defs/u"}},"required":["root"],
             "$defs":{"u":{"oneOf":[{"$ref":"#/$defs/u"},{"type":"string"}]}}}
            """);

        Assert.Null(StrictSchema.TryCreate(schema.RootElement, requireAll: true));
    }
}

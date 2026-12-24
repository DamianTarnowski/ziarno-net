using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Schema limits of OpenAI and Gemini in <see cref="ToolCatalogPreflight"/>. The limits were measured on live models in December 2026
/// (gpt-6-luna, and gemini-3.6-flash on Vertex AI): on both sides of a threshold stands the size that the provider accepted and the first one it rejected.
/// </summary>
public sealed class SchemaLimitsPreflightTests
{
    private static JsonObject Str() => new() { ["type"] = "string" };

    private static JsonObject Obj(params (string Name, JsonObject Schema)[] fields) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(fields.Select(f => KeyValuePair.Create(f.Name, (JsonNode?)f.Schema))),
        ["required"] = new JsonArray([.. fields.Select(f => (JsonNode?)JsonValue.Create(f.Name))]),
        ["additionalProperties"] = false,
    };

    private static JsonObject Props(int count, string type = "string", int nameLength = 1) =>
        Obj([.. Enumerable.Range(0, count).Select(i =>
            ("p" + i.ToString(CultureInfo.InvariantCulture).PadLeft(nameLength - 1, '0'), new JsonObject { ["type"] = type }))]);

    private static JsonObject Nested(int objects, Func<JsonObject, JsonObject>? wrap = null)
    {
        var current = Obj(("text", Str()));
        for (var i = 1; i < objects; i++)
        {
            current = Obj(("field", wrap is null ? current : wrap(current)));
        }

        return current;
    }

    private static JsonObject Enum(int count, int valueLength = 1) => new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray([.. Enumerable.Range(0, count).Select(i =>
            (JsonNode?)JsonValue.Create(i.ToString(CultureInfo.InvariantCulture).PadLeft(valueLength, 'w')))]),
    };

    private static JsonElement Json(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private static AITool Tool(JsonObject schema, string name = "tool") => AIFunctionFactory.CreateDeclaration(name, "Description.", Json(schema));

    private static ToolCatalogReport Analyze(StrictProviderProfile profile, params AITool[] tools) =>
        ToolCatalogPreflight.Analyze(tools, new ToolCatalogPreflightOptions { Profile = profile });

    private static ToolCatalogReport AnalyzeFormat(StrictProviderProfile profile, JsonObject schema) =>
        ToolCatalogPreflight.Analyze(Array.Empty<AITool>(), new ToolCatalogPreflightOptions
        {
            Profile = profile,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(Json(schema), "answer"),
        });

    private static void AssertOnly(ToolCatalogReport report, ToolCatalogIssueSeverity severity, string code, string? tool, string number)
    {
        var issue = Assert.Single(report.Issues, i => i.Code == code || i.Code != AzureSize);
        Assert.Equal((severity, code, tool), (issue.Severity, issue.Code, issue.ToolName));
        Assert.Contains(number, issue.Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- OpenAI

    private const string AzureSize = "schema_size_over_azure_documented";

    private static void AcceptedByOpenAI(ToolCatalogReport report) => Assert.All(report.Issues, i => Assert.Equal(AzureSize, i.Code));

    /// <summary>The limits in the Azure documentation are much lower than those measured at OpenAI; without a measurement this is only a warning.</summary>
    [Fact]
    public void OpenAI_warns_about_the_limits_from_the_Azure_documentation()
    {
        Assert.True(Analyze(StrictProviderProfile.OpenAI, Tool(Props(100))).IsClean);
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Props(101))), ToolCatalogIssueSeverity.Warning, AzureSize, "tool", "101");
        Assert.True(AnalyzeFormat(StrictProviderProfile.OpenAI, Nested(5)).IsClean);
        AssertOnly(AnalyzeFormat(StrictProviderProfile.OpenAI, Nested(6)), ToolCatalogIssueSeverity.Warning, AzureSize, null, "6");
    }

    /// <summary>A catalog sent without strict on purpose has no strict limits; the response format always has them.</summary>
    [Fact]
    public void OpenAI_catalog_sent_without_strict_has_no_size_error()
    {
        var options = new ToolCatalogPreflightOptions { Profile = StrictProviderProfile.OpenAI, StrictTools = false };
        Assert.True(ToolCatalogPreflight.Analyze([Tool(Nested(11))], options).IsClean);
        Assert.True(ToolCatalogPreflight.Analyze([], options with { ResponseFormat = ChatResponseFormat.ForJsonSchema(Json(Nested(11)), "answer") }).HasErrors);
    }

    [Fact]
    public void OpenAI_5000_properties_per_schema_with_the_nested_ones_but_not_across_tools()
    {
        AcceptedByOpenAI(Analyze(StrictProviderProfile.OpenAI, Tool(Props(5000))));
        AcceptedByOpenAI(Analyze(StrictProviderProfile.OpenAI, Tool(Props(2501), "a"), Tool(Props(2501), "b")));

        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Props(5001))), ToolCatalogIssueSeverity.Error, "schema_properties_exceeded", "tool", "5001");
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Obj(("a", Props(2499)), ("b", Props(2500))))),
            ToolCatalogIssueSeverity.Error, "schema_properties_exceeded", "tool", "5001");
        AssertOnly(AnalyzeFormat(StrictProviderProfile.OpenAI, Props(5001)), ToolCatalogIssueSeverity.Error, "schema_properties_exceeded", null, "5001");
    }

    [Fact]
    public void OpenAI_10_object_levels_arrays_and_null_are_not_a_level()
    {
        static JsonObject ArrayOf(JsonObject item) => new() { ["type"] = "array", ["items"] = item };
        static JsonObject OrNull(JsonObject schema) => new() { ["anyOf"] = new JsonArray(schema, new JsonObject { ["type"] = "null" }) };

        foreach (var wrap in new Func<JsonObject, JsonObject>?[] { null, ArrayOf, OrNull })
        {
            AcceptedByOpenAI(Analyze(StrictProviderProfile.OpenAI, Tool(Nested(10, wrap))));
            AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Nested(11, wrap))), ToolCatalogIssueSeverity.Error, "schema_nesting_exceeded", "tool", "11");
        }

        // A field named like a keyword is not a keyword.
        AcceptedByOpenAI(Analyze(StrictProviderProfile.OpenAI, Tool(Obj(("properties", Nested(9)), ("enum", Str())))));
        AssertOnly(AnalyzeFormat(StrictProviderProfile.OpenAI, Nested(11)), ToolCatalogIssueSeverity.Error, "schema_nesting_exceeded", null, "11");
    }

    [Fact]
    public void OpenAI_recursive_definition_has_its_own_property_limit_but_shares_the_level()
    {
        static JsonObject Recursive(int rootProperties, JsonObject definition)
        {
            definition["properties"]!["next"] = new JsonObject
            {
                ["anyOf"] = new JsonArray(new JsonObject { ["$ref"] = "#/$defs/Node" }, new JsonObject { ["type"] = "null" }),
            };
            definition["required"]!.AsArray().Add((JsonNode?)JsonValue.Create("next"));
            var root = Props(rootProperties);
            root["properties"]!["node"] = new JsonObject { ["$ref"] = "#/$defs/Node" };
            root["required"]!.AsArray().Add((JsonNode?)JsonValue.Create("node"));   // an optional field without null goes without strict
            root["$defs"] = new JsonObject { ["Node"] = definition };
            return root;
        }

        // StrictSchema does not expand such a large definition in place: the root has 3001 properties and $defs a separate 3000 (accepted live).
        var split = Analyze(StrictProviderProfile.OpenAI, Tool(Recursive(3000, Props(2999))));
        AcceptedByOpenAI(split);
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Recursive(1, Props(5000)))),
            ToolCatalogIssueSeverity.Error, "schema_properties_exceeded", "tool", "5001");

        // A small one is expanded under the root, so its levels add up there, and in $defs they count from the start.
        var nested = Analyze(StrictProviderProfile.OpenAI, Tool(Recursive(1, Nested(9))));
        AcceptedByOpenAI(nested);
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Recursive(1, Nested(10)))),
            ToolCatalogIssueSeverity.Error, "schema_nesting_exceeded", "tool", "11");
    }

    [Fact]
    public void OpenAI_without_strict_has_no_schema_limits()
    {
        // A dictionary turns strict off; OpenAI accepts the same schema without strict.
        var schema = Nested(11);
        schema["properties"]!["dictionary"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = Str() };

        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(schema)), ToolCatalogIssueSeverity.Warning, "schema_not_strict", "tool", "strict");
    }

    [Fact]
    public void OpenAI_enum_and_text_limits_known_only_from_the_documentation_are_a_warning()
    {
        AcceptedByOpenAI(Analyze(StrictProviderProfile.OpenAI, Tool(Obj(("choice", Enum(1000))))));
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Obj(("a", Enum(500)), ("b", Enum(501))))),
            ToolCatalogIssueSeverity.Warning, "schema_enum_values_over_documented", "tool", "1001");

        AcceptedByOpenAI(Analyze(StrictProviderProfile.OpenAI, Tool(Obj(("choice", Enum(250, 61))))));
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Obj(("choice", Enum(251, 60))))),
            ToolCatalogIssueSeverity.Warning, "schema_enum_text_over_documented", "tool", "15060");

        AcceptedByOpenAI(Analyze(StrictProviderProfile.OpenAI, Tool(Props(1000, nameLength: 120))));
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Props(1000, nameLength: 121))),
            ToolCatalogIssueSeverity.Warning, "schema_text_over_documented", "tool", "121000");
    }

    [Fact]
    public void OpenAI_accepts_a_name_of_up_to_128_characters()
    {
        AcceptedByOpenAI(Analyze(StrictProviderProfile.OpenAI, Tool(Str1(), new string('a', 64))));
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Str1(), new string('a', 128))),
            ToolCatalogIssueSeverity.Warning, "long_tool_name", new string('a', 128), "128");
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(Str1(), new string('a', 129))),
            ToolCatalogIssueSeverity.Error, "invalid_tool_name", new string('a', 129), "128");

        // The Anthropic profile is unchanged.
        AssertOnly(Analyze(StrictProviderProfile.Anthropic, Tool(Str1(), new string('a', 65))),
            ToolCatalogIssueSeverity.Error, "invalid_tool_name", new string('a', 65), "64");

        static JsonObject Str1() => Obj(("text", Str()));
    }

    // ---------------------------------------------------------------- Gemini

    /// <summary>A schema with the given number of Protocol Buffers layers, including the 3 outer ones.</summary>
    private static JsonObject Layers(int total, bool emptyArray = false)
    {
        var path = total - 3 - 9;
        var leaf = Str();
        if (path % 3 == 2)
        {
            leaf = Enum(1);
            path -= 2;
        }
        else if (path % 3 == 1)
        {
            leaf = new JsonObject { ["anyOf"] = new JsonArray(Enum(1)) };
            path -= 7;
        }

        if (emptyArray)
        {
            leaf["required"] = new JsonArray();
        }

        for (; path > 0; path -= 3)
        {
            leaf = new JsonObject { ["type"] = "array", ["items"] = leaf };
        }

        return new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["field"] = leaf } };
    }

    [Fact]
    public void Gemini_99_schema_layers_in_a_tool_and_in_the_response_format()
    {
        foreach (var schema in new[] { Layers(97), Layers(98), Layers(99), Layers(98, emptyArray: true), Nested(15) })
        {
            var report = Analyze(StrictProviderProfile.Gemini, Tool(schema));
            Assert.True(report.IsClean, report.Describe());
        }

        AssertOnly(Analyze(StrictProviderProfile.Gemini, Tool(Layers(100))), ToolCatalogIssueSeverity.Error, "schema_nesting_exceeded", "tool", "100");
        AssertOnly(Analyze(StrictProviderProfile.Gemini, Tool(Layers(99, emptyArray: true))),
            ToolCatalogIssueSeverity.Error, "schema_nesting_exceeded", "tool", "100");
        AssertOnly(Analyze(StrictProviderProfile.Gemini, Tool(Nested(16))), ToolCatalogIssueSeverity.Error, "schema_nesting_exceeded", "tool", "102");

        Assert.True(AnalyzeFormat(StrictProviderProfile.Gemini, Layers(99)).IsClean);
        AssertOnly(AnalyzeFormat(StrictProviderProfile.Gemini, Layers(100)), ToolCatalogIssueSeverity.Error, "schema_nesting_exceeded", null, "100");
    }

    [Fact]
    public void Gemini_512_declarations_and_its_own_name_rule()
    {
        static AITool[] Many(int count) => [.. Enumerable.Range(0, count).Select(i => Tool(Props(0), $"n{i}"))];
        Assert.True(Analyze(StrictProviderProfile.Gemini, Many(512)).IsClean);
        AssertOnly(Analyze(StrictProviderProfile.Gemini, Many(513)), ToolCatalogIssueSeverity.Error, "tool_count_exceeded", null, "513");

        foreach (var name in new[] { "a.b", "a:b", "_a-b", new string('a', 128) })
        {
            Assert.True(Analyze(StrictProviderProfile.Gemini, Tool(Props(1), name)).IsClean, name);
        }

        foreach (var name in new[] { "1a", "-a", "aé", new string('a', 129) })
        {
            AssertOnly(Analyze(StrictProviderProfile.Gemini, Tool(Props(1), name)), ToolCatalogIssueSeverity.Error, "invalid_tool_name", name, "Gemini");
        }
    }

    /// <summary>A string? field of a C# record has the type "string or null" and must not weigh less than plain text.</summary>
    [Fact]
    public void Gemini_text_field_with_null_weighs_as_much_as_text()
    {
        var schema = Props(143, "string", 24);
        foreach (var (_, field) in schema["properties"]!.AsObject())
        {
            field!["type"] = new JsonArray("string", "null");
        }

        AssertOnly(AnalyzeFormat(StrictProviderProfile.Gemini, schema), ToolCatalogIssueSeverity.Warning, "response_schema_complexity", null, "143");
    }

    [Theory]
    [InlineData("string", 1, 268, 275)]
    [InlineData("string", 24, 135, 143)]
    [InlineData("string", 60, 68, 75)]
    [InlineData("integer", 1, 334, 400)]
    public void Gemini_complexity_estimate_of_the_response_format_separates_the_measured_points(string type, int nameLength, int accepted, int rejected)
    {
        var ok = AnalyzeFormat(StrictProviderProfile.Gemini, Props(accepted, type, nameLength));
        Assert.True(ok.IsClean, ok.Describe());
        AssertOnly(AnalyzeFormat(StrictProviderProfile.Gemini, Props(rejected, type, nameLength)),
            ToolCatalogIssueSeverity.Warning, "response_schema_complexity", null, rejected.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Gemini_has_no_strict_mode_so_it_is_not_reported_unless_the_application_requires_it()
    {
        // A dictionary turns strict off at OpenAI; Gemini gets the schema unchanged.
        var dictionary = Tool(Obj(("meta", new JsonObject { ["type"] = "object", ["additionalProperties"] = Str() })), "save_meta");
        var options = new ToolCatalogPreflightOptions { Profile = StrictProviderProfile.Gemini, WriteToolNames = ["save_meta"] };

        var report = ToolCatalogPreflight.Analyze([dictionary], options);
        Assert.True(report.IsClean, report.Describe());
        Assert.Equal(0, report.StrictToolsCount);
        Assert.Equal(ToolStrictDisposition.NotSupportedByProvider, Assert.Single(report.Tools).Disposition);

        AssertOnly(ToolCatalogPreflight.Analyze([dictionary], options with { RequireAllWritesStrict = true }),
            ToolCatalogIssueSeverity.Error, "write_tool_not_strict", "save_meta", "strict");
    }

    [Fact]
    public void Preflight_counts_the_same_schemas_that_the_providers_send()
    {
        // 11 objects at OpenAI and 100 layers at Gemini: the schema in the request has exactly the size that the issue reports.
        var openai = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { ModelId = "gpt-6-luna", Tools = [Tool(Nested(11))] },
            new OpenAISettings("openai", false, new Uri("https://api.openai.com/v1/"), "k", false, true, true,
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)), stream: false);
        var parameters = openai["tools"]![0]!["parameters"]!;
        Assert.True((bool?)openai["tools"]![0]!["strict"]);
        AssertOnly(Analyze(StrictProviderProfile.OpenAI, Tool(parameters.AsObject())), ToolCatalogIssueSeverity.Error, "schema_nesting_exceeded", "tool", "11");

        var schema = Layers(100);
        var gemini = GeminiRequest.Build([new ChatMessage(ChatRole.User, "hi")], new ChatOptions { ModelId = "gemini-3.6-flash", Tools = [Tool(schema)] }, "vertex");
        Assert.True(JsonNode.DeepEquals(schema, gemini["tools"]![0]!["functionDeclarations"]![0]!["parametersJsonSchema"]));
    }

    /// <summary>A catalog sent without strict gives no tool a guarantee, so the "all writes strict" requirement must stop it.</summary>
    [Fact]
    public void OpenAI_catalog_sent_without_strict_does_not_meet_the_strict_requirement_for_writes()
    {
        var write = Tool(Obj(("number", Str())), "create_invoice");
        var options = new ToolCatalogPreflightOptions { Profile = StrictProviderProfile.OpenAI, StrictTools = false, WriteToolNames = ["create_invoice"] };

        var report = ToolCatalogPreflight.Analyze([write], options);
        Assert.Equal((0, 1), (report.StrictToolsCount, report.NonStrictToolsCount));
        var entry = Assert.Single(report.Tools);
        Assert.Equal(ToolStrictDisposition.NotSupportedByProvider, entry.Disposition);
        Assert.True(entry.StrictCompatible);   // the schema qualifies, it is just not sent as strict
        Assert.True(report.IsClean, report.Describe());   // a deliberate choice of the application is not an issue

        AssertOnly(ToolCatalogPreflight.Analyze([write], options with { RequireAllWritesStrict = true }),
            ToolCatalogIssueSeverity.Error, "write_tool_not_strict", "create_invoice", "strict");
        Assert.True(ToolCatalogPreflight.Analyze([write], options with { StrictTools = true, RequireAllWritesStrict = true }).IsClean);
    }

    /// <summary>A catalog with more properties than the forced tool mode was measured to accept gives only an information.</summary>
    [Fact]
    public void Gemini_large_catalog_reports_the_limit_of_the_forced_tool_mode_as_information()
    {
        Assert.Empty(Analyze(StrictProviderProfile.Gemini, Tool(Props(151), "a"), Tool(Props(151), "b")).Issues);
        AssertOnly(Analyze(StrictProviderProfile.Gemini, Tool(Props(151), "a"), Tool(Props(152), "b")),
            ToolCatalogIssueSeverity.Info, "required_mode_complexity", null, "303");
    }
}

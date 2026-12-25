using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>What the providers' strict modes do not accept (OpenAI: checked with real requests on 2026-12-24) and what the model should still know about it.</summary>
public sealed class StrictSchemaLimitsTests
{
    [Theory]
    [InlineData("false", true)]
    [InlineData("true", false)]
    [InlineData("""{"allOf":[false]}""", true)]
    [InlineData("""{"$ref":"#/$defs/old"}""", true)]
    public void Strict_mode_keeps_optional_boolean_schemas_consistent_with_references(string condition, bool omitOnly)
    {
        var schema = Json("""{"type":"object","properties":{"legacy":CONDITION},"$defs":{"old":false}}"""
            .Replace("CONDITION", condition, StringComparison.Ordinal));
        Assert.Equal(omitOnly, StrictSchema.HasParameterThatCanOnlyBeOmitted(schema));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Optional_nullability_does_not_depend_on_the_order_of_recursive_fields(bool reverse)
    {
        const string first = """ "first":{"anyOf":[{"$ref":"#/$defs/B"},{"type":"null"}]} """;
        const string second = """ "second":{"$ref":"#/$defs/A"} """;
        var schema = Json("""
            {"type":"object","properties":{FIELDS},"$defs":{
              "A":{"oneOf":[{"type":"null"},{"$ref":"#/$defs/B"}]},
              "B":{"allOf":[{"$ref":"#/$defs/A"},{"type":"string"}]}}}
            """.Replace("FIELDS", reverse ? second + "," + first : first + "," + second, StringComparison.Ordinal));

        Assert.False(StrictSchema.HasParameterThatCanOnlyBeOmitted(schema));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(19, false)]
    [InlineData(64, false)]
    [InlineData(64, true)]
    public void Strict_mode_checks_optional_fields_at_the_end_of_a_reference_chain(int length, bool nullable)
    {
        var schema = JsonNode.Parse("""{"type":"object","properties":{"filter":{"$ref":"#/$defs/f0"}},"$defs":{}}""")!;
        var definitions = schema["$defs"]!.AsObject();
        for (var index = 0; index < length; index++)
            definitions["f" + index] = new JsonObject { ["$ref"] = "#/$defs/f" + (index + 1) };
        definitions["f" + length] = JsonNode.Parse(nullable ? """{"type":["string","null"]}""" : """{"type":"string"}""");

        Assert.Equal(!nullable, StrictSchema.HasParameterThatCanOnlyBeOmitted(Json(schema.ToJsonString())));
    }

    [Theory]
    [InlineData("""{"allOf":[{"type":["string","null"]},{"enum":["one"]}]}""", true)]
    [InlineData("""{"allOf":[{"type":["string","null"]},{"enum":["one",null]}]}""", false)]
    [InlineData("""{"oneOf":[{"type":["string","null"]},{"type":"null"}]}""", true)]
    [InlineData("""{"anyOf":[{"$ref":"#/$defs/number"},{"$ref":"#/$defs/number"}]}""", true)]
    [InlineData("""{"type":["string","null"],"not":{"type":"null"}}""", true)]
    public void Strict_mode_checks_the_complete_condition_on_an_optional_null(string condition, bool omitOnly)
    {
        var schema = Json("""{"type":"object","properties":{"filter":CONDITION},"$defs":{"number":{"type":"number"}}}"""
            .Replace("CONDITION", condition, StringComparison.Ordinal));

        Assert.Equal(omitOnly, StrictSchema.HasParameterThatCanOnlyBeOmitted(schema));
    }

    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static JsonObject Field(JsonNode? schema, string name) => schema!["properties"]![name]!.AsObject();

    [Fact]
    public void Constraints_that_OpenAI_rejects_move_to_the_description()
    {
        var schema = StrictSchema.TryCreate(Json("""
            {"type":"object","required":["page","tags","id","day","uri"],"properties":{
              "page":{"type":"string","format":"uri","description":"Address"},
              "tags":{"type":"array","uniqueItems":true,"minItems":1,"items":{"type":"string","format":"regex"}},
              "id":{"type":"integer","format":"int32"},
              "day":{"type":["string","null"],"format":"date"},
              "uri":{"type":"object","minProperties":1,"required":["uniqueItems"],"properties":{"uniqueItems":{"type":"string"}}}}}
            """), requireAll: true)!;

        Assert.Equal("""{"type":"string","description":"Address (format: uri)"}""", Field(schema, "page").ToJsonString());
        var tags = Field(schema, "tags");
        Assert.False(tags.ContainsKey("uniqueItems"));
        Assert.Equal(1, (int)tags["minItems"]!);
        Assert.Equal("(uniqueItems: true)", (string?)tags["description"]);
        Assert.Equal("(format: regex)", (string?)tags["items"]!["description"]);
        Assert.Equal("int32", (string?)Field(schema, "id")["format"]);
        Assert.Equal("date", (string?)Field(schema, "day")["format"]);
        Assert.Equal("(minProperties: 1)", (string?)Field(schema, "uri")["description"]);
        Assert.NotNull(Field(schema, "uri")["properties"]!["uniqueItems"]);   // the name of a field, not a keyword
    }

    [Fact]
    public void Constraint_that_is_a_schema_itself_moves_to_the_description_too()
    {
        var values = string.Join(',', Enumerable.Range(0, 200).Select(i => $"\"value{i}\""));
        var schema = StrictSchema.TryCreate(Json($$$$"""
            {"type":"object","required":["roles","codes"],"properties":{
              "roles":{"type":"array","items":{"type":"string"},"contains":{"const":"owner"}},
              "codes":{"type":"array","items":{"type":"string"},"contains":{"enum":[{{{{values}}}}]} } } }
            """), requireAll: true)!;

        Assert.Equal("""(contains: {"const":"owner"})""", (string?)Field(schema, "roles")["description"]);
        Assert.False(Field(schema, "codes").ContainsKey("contains"));
        Assert.Null(Field(schema, "codes")["description"]);   // too long to be a note
    }

    [Fact]
    public void Range_that_Claude_does_not_accept_stays_visible_to_the_model()
    {
        var tool = AIFunctionFactory.Create(([Description("Rating"), Range(1, 5)] int rating, [MaxLength(20)] string title) => "ok", "rate");

        var body = AnthropicRequest.Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "claude-haiku-5-5", MaxOutputTokens = 100, Tools = [tool] },
            Settings, stream: false, useFallback: false);

        var sent = body["tools"]![0]!;
        Assert.True((bool)sent["strict"]!);
        Assert.Equal("Rating (minimum: 1, maximum: 5)", (string?)Field(sent["input_schema"], "rating")["description"]);
        Assert.Equal("(maxLength: 20)", (string?)Field(sent["input_schema"], "title")["description"]);
    }

    [Theory]
    [InlineData("""{"allOf":[{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]},{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}]}""")]
    [InlineData("""{"type":"object","properties":{"amount":{"type":"number"}},"required":["amount"],"anyOf":[{"type":"object","properties":{"card":{"type":"string"}},"required":["card"]},{"type":"object","properties":{"iban":{"type":"string"}},"required":["iban"]}]}""")]
    public void Schema_whose_closed_parts_would_exclude_each_other_goes_without_strict(string pet)
    {
        var schema = Json($$$"""{"type":"object","required":["pet"],"properties":{"pet":{{{pet}}}}}""");

        Assert.Null(StrictSchema.TryCreate(schema, requireAll: true));
        Assert.Null(StrictSchema.TryCreate(schema, requireAll: false, null, allowRecursion: false));
    }

    [Theory]
    [InlineData("""{"type":"string","format":"date-time"}""", false)]   // it can only be left out
    [InlineData("""{"type":["string","null"]}""", true)]
    [InlineData("""{"anyOf":[{"type":"string"},{"type":"null"}]}""", true)]
    [InlineData("""{"type":"integer","default":10}""", true)]
    [InlineData("""{"$ref":"#/$defs/moment"}""", false)]
    [InlineData("""{"$ref":"#/$defs/maybe"}""", true)]
    [InlineData("""{"type":["string","null"],"enum":["open","closed"]}""", false)]   // limits next to each other hold together
    [InlineData("""{"type":["string","null"],"enum":["open",null]}""", true)]
    [InlineData("""{"type":["string","null"],"const":"open"}""", false)]
    public void Tool_with_a_parameter_that_can_only_be_left_out_goes_without_strict(string since, bool strict)
    {
        var tool = AIFunctionFactory.CreateDeclaration("list_issues", "Lists issues", Json($$$$"""{"type":"object","required":["repo"],"properties":{"repo":{"type":"string"},"since":{{{{since}}}}},"$defs":{"moment":{"type":"string"},"maybe":{"anyOf":[{"$ref":"#/$defs/moment"},{"type":"null"}]}}}"""), null);

        var body = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "gpt-6-luna", Tools = [tool] }, ResponsesRequestTests.Settings with { StrictTools = true }, stream: false);

        var sent = body["tools"]![0]!;
        Assert.Equal(strict, (bool)sent["strict"]!);
        Assert.Equal(strict ? 2 : 1, sent["parameters"]!["required"]!.AsArray().Count);
    }

    /// <summary>The same rule holds inside every object the model can fill in: strict makes a nested filter mandatory just like a parameter.</summary>
    [Theory]
    [InlineData("""{"type":"object","properties":{"since":SINCE}}""")]
    [InlineData("""{"type":"array","items":{"type":"object","properties":{"since":SINCE}}}""")]
    [InlineData("""{"anyOf":[{"type":"object","properties":{"since":SINCE}},{"type":"null"}]}""")]
    [InlineData("""{"$ref":"#/$defs/filter"}""")]
    [InlineData("""{"type":"array","items":{"$ref":"#/$defs/node"}}""")]
    public void Nested_field_that_can_only_be_left_out_also_means_no_strict(string filter)
    {
        foreach (var (since, strict) in new[] { ("""{"type":"string"}""", false), ("""{"type":["string","null"]}""", true) })
        {
            var schema = """{"type":"object","required":["filter"],"properties":{"filter":FILTER},"$defs":{"filter":{"type":"object","additionalProperties":false,"properties":{"since":SINCE}},"node":{"type":"object","additionalProperties":false,"required":["next"],"properties":{"next":{"anyOf":[{"$ref":"#/$defs/node"},{"type":"null"}]},"since":SINCE}},"unused":{"type":"object","additionalProperties":false,"properties":{"x":{"type":"string"}}}}}"""
                .Replace("FILTER", filter, StringComparison.Ordinal).Replace("SINCE", since, StringComparison.Ordinal);
            var tool = AIFunctionFactory.CreateDeclaration("list_issues", "Lists issues", Json(schema), null);

            var body = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "gpt-6-luna", Tools = [tool] }, ResponsesRequestTests.Settings with { StrictTools = true }, stream: false);

            Assert.Equal(strict, (bool)body["tools"]![0]!["strict"]!);
        }
    }

    /// <summary>What the rule means for C# types: a plain settable property is a field the model may only leave out, unless it is <c>required</c> or nullable.</summary>
    [Fact]
    public void Class_parameter_keeps_strict_only_when_its_properties_are_required_or_nullable()
    {
        var generated = new RequiredFieldsTools().ZiarnoTools().ToDictionary(t => t.Name, StringComparer.Ordinal);
        (AITool Tool, bool Strict)[] cases =
        [
            (generated["save_form"], false),   // { get; set; } without required
            (generated["save_note"], true),    // record with nullable fields
            (generated["set_page"], true),     // record with default values
            (AIFunctionFactory.Create((List<PersonForm> forms) => "ok", "forms"), false),
            (AIFunctionFactory.Create((List<StrictLine> lines) => "ok", "lines"), true),
            (AIFunctionFactory.Create((List<StrictPage> pages) => "ok", "pages"), true),
            (AIFunctionFactory.Create((PageSettings settings) => "ok", "page_struct"), false),   // the serializer builds a struct without its constructor
        ];

        var body = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "gpt-6-luna", Tools = [.. cases.Select(c => c.Tool)] }, ResponsesRequestTests.Settings with { StrictTools = true }, stream: false);

        Assert.Equal(cases.Select(c => (c.Tool.Name, c.Strict)), body["tools"]!.AsArray().Select(t => ((string)t!["name"]!, (bool)t["strict"]!)));
    }

    private sealed record StrictPage(string Key, int Limit = 10);

    private sealed class StrictLine
    {
        public required string Name { get; set; }

        public required decimal Price { get; set; }

        public string? Note { get; set; }
    }

    [Fact]
    public void Date_parameter_of_a_strict_tool_gets_the_same_hint_as_a_typed_answer()
    {
        var tool = AIFunctionFactory.Create((DateOnly day) => "ok", "book");

        var body = ResponsesRequest.Build([new ChatMessage(ChatRole.User, "x")], new ChatOptions { ModelId = "gpt-6-luna", Tools = [tool] }, ResponsesRequestTests.Settings with { StrictTools = true }, stream: false);

        Assert.Contains("YYYY-MM-DD", (string?)Field(body["tools"]![0]!["parameters"], "day")["description"], StringComparison.Ordinal);
    }
}

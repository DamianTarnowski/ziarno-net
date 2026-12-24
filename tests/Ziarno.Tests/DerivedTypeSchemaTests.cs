using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Ziarno.Google;
using Ziarno.Ollama;

namespace Ziarno.Tests;

/// <summary>
/// The schema that System.Text.Json writes for a type with derived types has the discriminator in <c>required</c> next to <c>anyOf</c> and its value in
/// <c>const</c>. Gemini refuses the first and ignores the second, so the request has another form of the same schema.
/// </summary>
public sealed partial class DerivedTypeSchemaTests
{
    private static readonly ChatMessage[] Question = [new(ChatRole.User, "Heat the kitchen.")];

    private static JsonElement Element(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonNode Gemini(JsonElement schema) => GeminiRequest.Build(Question,
        new() { ModelId = "gemini-3.8-flash", ResponseFormat = ChatResponseFormat.ForJsonSchema(schema) }, "vertex")["generationConfig"]!["responseJsonSchema"]!;

    private static JsonNode GeminiTool(JsonElement schema) => GeminiRequest.Build(Question,
        new() { ModelId = "gemini-3.8-flash", Tools = [AIFunctionFactory.CreateDeclaration("run", "Runs.", schema)] },
        "vertex")["tools"]![0]!["functionDeclarations"]![0]!["parametersJsonSchema"]!;

    private static JsonNode GeminiVoiceTool(JsonElement schema) =>
        GeminiLiveProtocol.Tools([AIFunctionFactory.CreateDeclaration("run", "Runs.", schema)])[0]!["functionDeclarations"]![0]!["parametersJsonSchema"]!;

    private static JsonNode Ollama(JsonElement schema) => OllamaRequest.Build(Question,
        new() { ResponseFormat = ChatResponseFormat.ForJsonSchema(schema) }, "gemma4:26b",
        new("local", new Uri("http://localhost:11434/"), null, null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5)), stream: false)["format"]!;

    [Fact]
    public void Discriminator_is_required_in_every_alternative_with_one_allowed_value()
    {
        var schema = ((ChatResponseFormatJson)ChatResponseFormat.ForJsonSchema<Plan>(PlanJson.Default.Options)).Schema!.Value;
        Assert.Equal("""["$type"]""", schema.GetProperty("properties").GetProperty("first").GetProperty("required").GetRawText());   // the form to change

        foreach (var node in new[] { Gemini(schema), GeminiTool(schema), GeminiVoiceTool(schema) })
        {
            foreach (var place in new[] { node["properties"]!["first"]!, node["properties"]!["second"]!, node["properties"]!["rest"]!["items"]! })
            {
                Assert.Null(place["required"]);
                Assert.Equal(["""{"type":"string","enum":["heat"]}""", """{"type":"integer","enum":[2]}"""],
                    place["anyOf"]!.AsArray().Select(a => a!["properties"]!["$type"]!.ToJsonString()));
                Assert.All(place["anyOf"]!.AsArray(), a => Assert.Equal(["$type", "room"], a!["required"]!.AsArray().Select(n => (string?)n)));
            }

            Assert.Equal(["first", "second", "rest"], node["required"]!.AsArray().Select(n => (string?)n));
        }

        var format = Ollama(schema)["properties"]!["first"]!;
        Assert.Null(format["required"]);
        Assert.All(format["anyOf"]!.AsArray(), a => Assert.Equal(["$type", "room"], a!["required"]!.AsArray().Select(n => (string?)n)));
        Assert.Equal("heat", (string?)format["anyOf"]![0]!["properties"]!["$type"]!["const"]);   // a grammar of Ollama keeps it
    }

    [Theory]
    // Fields and definitions may be called like keywords; values are not schemas.
    [InlineData("""{"type":"object","properties":{"const":{"type":"string"},"required":{"type":"array","items":{"const":1}}},"default":{"const":"a"}}""",
        """{"type":"object","properties":{"const":{"type":"string"},"required":{"type":"array","items":{"type":"integer","enum":[1]}}},"default":{"const":"a"}}""")]
    [InlineData("""{"$defs":{"const":{"const":"a"}},"anyOf":[{"$ref":"#/$defs/const"},{"const":1.5}]}""",
        """{"$defs":{"const":{"type":"string","enum":["a"]}},"anyOf":[{"$ref":"#/$defs/const"},{"type":"number","enum":[1.5]}]}""")]
    [InlineData("""{"properties":{"a":{"const":true},"b":{"const":null}}}""", null)]
    // An enum next to const stays unless const is one of its values.
    [InlineData("""{"properties":{"a":{"type":"string","const":"heat","enum":["cool"]}}}""", null)]
    [InlineData("""{"properties":{"a":{"type":"string","const":"heat","enum":["cool","heat"]}}}""", """{"properties":{"a":{"type":"string","enum":["heat"]}}}""")]
    // The type itself declares the field, one alternative does not, or none does.
    [InlineData("""{"required":["a"],"properties":{"a":{}},"anyOf":[{"properties":{"a":{"type":"string"}}}]}""", null)]
    [InlineData("""{"required":["a"],"anyOf":[{"properties":{"a":{}}},{"$ref":"#/$defs/x"}]}""", null)]
    [InlineData("""{"required":["a","b"],"properties":{"b":{}},"oneOf":[{"properties":{"a":{}}},{"properties":{"a":{}},"required":["a"]}]}""",
        """{"required":["b"],"properties":{"b":{}},"oneOf":[{"properties":{"a":{}},"required":["a"]},{"properties":{"a":{}},"required":["a"]}]}""")]
    public void Other_parts_of_the_schema_keep_their_meaning(string schema, string? expected) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected ?? schema), Gemini(Element(schema))), Gemini(Element(schema)).ToJsonString());

    public sealed record Plan(Command First, Command? Second, List<Command> Rest);

    [JsonDerivedType(typeof(Heat), "heat")]
    [JsonDerivedType(typeof(Air), 2)]
    public abstract record Command;

    public sealed record Heat(string Room) : Command;

    public sealed record Air(string Room) : Command;

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
    [JsonSerializable(typeof(Plan))]
    public sealed partial class PlanJson : JsonSerializerContext;
}

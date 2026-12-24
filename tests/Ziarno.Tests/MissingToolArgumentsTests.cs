using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Arguments that are not a JSON object are unreadable. A missing field, null and the text null are read like a blank text: some servers leave
/// the field out for a function without parameters, so such a tool runs, and one with parameters does not, because its optional ones would
/// silently get their defaults (<see cref="BlankToolArgumentsTests"/>). The calls are recorded ones with the <c>arguments</c> field changed.
/// </summary>
public sealed class MissingToolArgumentsTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>The recorded call read by the provider's parser; <paramref name="arguments"/> is the JSON of the field, null leaves it out.</summary>
    private static FunctionCallContent Read(string provider, string? arguments, bool inEveryEvent = false)
    {
        void Change(JsonNode owner)
        {
            var call = owner.AsObject();
            Assert.True(call.Remove("arguments") || inEveryEvent);
            if (arguments is not null)
            {
                call["arguments"] = JsonNode.Parse(arguments);
            }
        }

        static JsonElement Element(JsonNode node) => JsonDocument.Parse(node.ToJsonString()).RootElement;
        static JsonNode Item(JsonNode output) => output.AsArray().Single(i => (string?)i!["type"] == "function_call")!;
        switch (provider)
        {
            case "responses":
                var response = JsonNode.Parse(Fixture("responses-reasoning-function-call.json"))!;
                Change(Item(response["output"]!));
                return ResponsesParser.Parse(Element(response), "openai", "test-model").Messages[0].Contents.OfType<FunctionCallContent>().Single();
            case "responses-stream":
                var state = new ResponsesStreamState("openai", "test-model");
                List<ChatResponseUpdate> updates = [];
                foreach (var line in Fixture("responses-reasoning-function-call.sse").Split('\n').Where(l => l.StartsWith("data: {", StringComparison.Ordinal)))
                {
                    var data = JsonNode.Parse(line["data: ".Length..])!;
                    if (inEveryEvent && ((string?)data["type"])!.StartsWith("response.function_call_arguments", StringComparison.Ordinal))
                    {
                        continue;   // arguments that came earlier and are gone at the end are an error of the stream
                    }

                    if (inEveryEvent && data["item"] is JsonObject item && (string?)item["type"] == "function_call")
                    {
                        Change(item);
                    }

                    if ((string?)data["type"] == "response.completed")
                    {
                        Change(Item(data["response"]!["output"]!));
                    }

                    updates.AddRange(state.Apply(Element(data)));
                }

                return updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
            case "realtime":
                var done = JsonNode.Parse(Fixture("realtime-tool-call.jsonl").Split('\n').First(l => l.StartsWith("{\"type\":\"response.done\"", StringComparison.Ordinal)))!;
                var called = Item(done["response"]!["output"]!);
                Change(called);
                return OpenAIRealtimeProtocol.Item(Element(called)).Contents.OfType<FunctionCallContent>().Single();
            case "chat":
                var completion = JsonNode.Parse(Fixture("chat-completions/ollama-v1-tool-call.json"))!;
                Change(completion["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!);
                return ChatCompletionsParser.Parse(Element(completion), "local", "test-model").Messages[0].Contents.OfType<FunctionCallContent>().Single();
            default:
                var stream = new ChatCompletionsStreamState("local", "test-model");
                List<ChatResponseUpdate> chunks = [];
                foreach (var line in Fixture("chat-completions/ollama-v1-tool-call.sse").Split('\n').Where(l => l.StartsWith("data: {", StringComparison.Ordinal)))
                {
                    var data = JsonNode.Parse(line["data: ".Length..])!;
                    if (data["choices"] is JsonArray { Count: > 0 } choices && choices[0]!["delta"]!["tool_calls"] is JsonArray calls)
                    {
                        Change(calls[0]!["function"]!);
                    }

                    chunks.AddRange(stream.Apply(Element(data)));
                }

                chunks.AddRange(stream.Complete());
                return chunks.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        }
    }

    public static TheoryData<string, string?> Unusable()
    {
        var data = new TheoryData<string, string?>();
        foreach (var provider in new[] { "responses", "responses-stream", "realtime", "chat", "chat-stream" })
        {
            foreach (var arguments in new[] { "7", "true", "[]", "\"[]\"", "\"7\"" })
            {
                data.Add(provider, arguments);
            }
        }

        return data;
    }

    public static TheoryData<string, string?> NotGiven()
    {
        var data = new TheoryData<string, string?>();
        foreach (var provider in new[] { "responses", "responses-stream", "realtime", "chat", "chat-stream" })
        {
            foreach (var arguments in new[] { null, "null", "\"null\"", "\" null \"" })
            {
                data.Add(provider, arguments);
            }
        }

        return data;
    }

    [Theory, MemberData(nameof(NotGiven))]
    public void Missing_field_and_null_run_only_a_tool_without_parameters(string provider, string? arguments)
    {
        var call = Read(provider, arguments, inEveryEvent: true);

        Assert.Null(call.Exception);
        Assert.Empty(call.Arguments!);
        Assert.False(ToolArguments.LacksArguments(AIFunctionFactory.Create(() => "done", "run"), call));
        Assert.True(ToolArguments.LacksArguments(AIFunctionFactory.Create((string? filter = null) => filter, "run"), call));
    }

    /// <summary>Parameters that the root of the schema takes from another place are parameters too.</summary>
    [Theory]
    [InlineData("""{"$ref":"#/$defs/args","$defs":{"args":{"type":"object","properties":{"filter":{"type":"string"}}}}}""", true)]
    [InlineData("""{"type":"object","allOf":[{"properties":{"filter":{"type":"string"}}}]}""", true)]
    [InlineData("""{"type":"object","patternProperties":{"^x":{"type":"string"}}}""", true)]
    [InlineData("""{"type":"object","allOf":[{"type":"object","properties":{}},{"additionalProperties":false}]}""", false)]
    [InlineData("""{"allOf":[{"$ref":"#/$defs/none"}],"$defs":{"none":{"type":"object","properties":{},"allOf":[{"$ref":"#"}]}}}""", false)]
    [InlineData("""{"allOf":[{"$ref":"#/$defs/some"}],"$defs":{"some":{"type":"object","properties":{"a":{"type":"string"}}}}}""", true)]
    [InlineData("""{"$ref":"https://example.com/schema.json"}""", true)]
    [InlineData("""{"type":"object","properties":{},"required":[],"additionalProperties":false}""", false)]
    [InlineData("""{"type":"object"}""", false)]
    [InlineData("{}", false)]
    public void Tool_whose_parameters_come_from_a_reference_does_not_run_without_arguments(string schema, bool lacks)
    {
        using var parameters = JsonDocument.Parse(schema);
        var tool = AIFunctionFactory.CreateDeclaration("run", "Runs.", parameters.RootElement);

        Assert.Equal(lacks, ToolArguments.LacksArguments(tool, Read("chat", null)));
        Assert.False(ToolArguments.LacksArguments(tool, Read("chat", "\"{}\"")));
    }

    [Theory, MemberData(nameof(Unusable))]
    public void Arguments_that_are_not_an_object_never_become_an_empty_object(string provider, string? arguments)
    {
        var call = Read(provider, arguments);

        Assert.True(ToolArguments.IsUnreadable(call));
        Assert.NotNull(call.Exception);
        Assert.Null(call.Arguments);
        Assert.True(call.AdditionalProperties!.ContainsKey(ZiarnoKeys.RawToolArguments));
    }

    [Theory]
    [InlineData("responses")]
    [InlineData("responses-stream")]
    [InlineData("realtime")]
    [InlineData("chat")]
    [InlineData("chat-stream")]
    public void Explicit_empty_object_and_an_object_instead_of_text_are_read(string provider)
    {
        var empty = Read(provider, "\"{}\"");
        Assert.Null(empty.Exception);
        Assert.Empty(empty.Arguments!);

        // Some proxies and local servers send the object itself.
        var given = Read(provider, """{"litera":"B"}""");
        Assert.Null(given.Exception);
        Assert.Equal("B", given.Arguments!["litera"]!.ToString());
    }

    [Fact]
    public void Text_null_is_marked_as_blank_and_a_missing_element_is_a_call_without_arguments()
    {
        Assert.True(ZiarnoJson.HasBlankArguments(ZiarnoJson.CreateFunctionCall("c", "f", "null")));
        Assert.Throws<JsonException>(() => ZiarnoJson.ParseArguments(" null "));

        // Gemini and Ollama leave the object out when the function takes no arguments.
        Assert.Empty(ZiarnoJson.CreateFunctionCall("c", "f", default(JsonElement)).Arguments!);
    }
}

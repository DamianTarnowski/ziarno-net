using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Gemini 4 Hydrogen: the "xhigh" thinking level only where the model accepts it (Vertex "Thinking" documentation and a probe in November
/// 2026: Hydrogen takes low/medium/high/xhigh, Carbon returns 400 for "xhigh"), unchanged requests for the other models, and reading of
/// recorded Hydrogen responses (a function call with a thought signature, a response with thoughts).
/// </summary>
public sealed class GeminiHydrogenTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Theory]
    [InlineData("gemini-4-hydrogen", ReasoningEffort.None, "low")]
    [InlineData("gemini-4-hydrogen", ReasoningEffort.Low, "low")]
    [InlineData("gemini-4-hydrogen", ReasoningEffort.Medium, "medium")]
    [InlineData("gemini-4-hydrogen", ReasoningEffort.High, "high")]
    [InlineData("gemini-4-hydrogen", ReasoningEffort.ExtraHigh, "xhigh")]
    [InlineData("models/gemini-4-hydrogen", ReasoningEffort.ExtraHigh, "xhigh")]
    [InlineData("projects/p/locations/eu/publishers/google/models/gemini-4-hydrogen", ReasoningEffort.ExtraHigh, "xhigh")]
    [InlineData("GEMINI-4-HYDROGEN", ReasoningEffort.ExtraHigh, "xhigh")]
    public void Hydrogen_gets_xhigh_and_none_becomes_the_lowest_level_low(string model, ReasoningEffort effort, string expected)
    {
        var thinking = GeminiRequest.Thinking(model, new ReasoningOptions { Effort = effort })!;

        Assert.Equal(expected, thinking["thinkingLevel"]!.GetValue<string>());
        Assert.Null(thinking["thinkingBudget"]);   // Hydrogen rejects thinkingBudget with a 400
    }

    /// <summary>The reference mapping: for models other than Hydrogen the request must stay the same byte for byte.</summary>
    private static JsonObject? Before(string model, ReasoningOptions? reasoning)
    {
        if (reasoning is null)
        {
            return null;
        }

        var shortId = model[(model.LastIndexOf('/') + 1)..];
        var config = new JsonObject();
        if (reasoning.Effort is { } effort)
        {
            if (shortId.StartsWith("gemini-2", StringComparison.OrdinalIgnoreCase))
            {
                config["thinkingBudget"] = effort switch
                {
                    ReasoningEffort.None => 0,
                    ReasoningEffort.Low => 1024,
                    ReasoningEffort.Medium => 8192,
                    ReasoningEffort.High => 24576,
                    _ => 32768,
                };
            }
            else
            {
                var minimal = new[] { "gemini-3-flash", "gemini-3.1-flash", "gemini-3.5-flash", "gemini-3.6-flash" }
                    .Any(p => shortId.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                config["thinkingLevel"] = effort switch
                {
                    ReasoningEffort.None when minimal => "minimal",
                    ReasoningEffort.None or ReasoningEffort.Low => "low",
                    ReasoningEffort.Medium => "medium",
                    _ => "high",
                };
            }
        }

        if (reasoning.Output is ReasoningOutput.Summary or ReasoningOutput.Full)
        {
            config["includeThoughts"] = true;
        }

        return config.Count > 0 ? config : null;
    }

    [Fact]
    public void Other_models_get_the_same_requests_as_the_reference_mapping()
    {
        string[] models =
        [
            "gemini-4-carbon", "gemini-4-argon", "gemini-3.8-flash", "gemini-3.7-flash", "gemini-3.6-flash", "gemini-3.5-flash-lite",
            "gemini-3.1-flash-lite", "gemini-3.1-pro", "gemini-3.8-flash-lite-tts", "gemini-2.5-flash", "gemini-5-nieznany",
            "projects/p/locations/eu/publishers/google/models/gemini-4-carbon",
        ];
        ReasoningEffort?[] efforts = [null, ReasoningEffort.None, ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High, ReasoningEffort.ExtraHigh];
        ReasoningOutput?[] outputs = [null, ReasoningOutput.None, ReasoningOutput.Summary, ReasoningOutput.Full];
        var compared = 0;
        foreach (var model in models)
        {
            foreach (var effort in efforts)
            {
                foreach (var output in outputs)
                {
                    var reasoning = new ReasoningOptions { Effort = effort, Output = output };
                    Assert.True(JsonNode.DeepEquals(Before(model, reasoning), GeminiRequest.Thinking(model, reasoning)), $"{model} {effort} {output}");

                    // The whole request, including fields outside thinkingConfig (max, schema, sampling).
                    var options = new ChatOptions { ModelId = model, Reasoning = reasoning, MaxOutputTokens = 2048, Temperature = 0.3f };
                    var body = GeminiRequest.Build([new ChatMessage(ChatRole.User, "Pytanie")], options, "vertex");
                    Assert.True(JsonNode.DeepEquals(Before(model, reasoning), body["generationConfig"]!["thinkingConfig"]), $"{model} {effort} {output}: {body.ToJsonString()}");
                    compared++;
                }
            }
        }

        Assert.Equal(models.Length * efforts.Length * outputs.Length, compared);
        Assert.Null(GeminiRequest.Thinking("gemini-4-carbon", null));
    }

    [Fact]
    public async Task Configured_xhigh_and_max_give_xhigh_only_for_Hydrogen()
    {
        var reply = FaultyReply.Body(Fixture("gemini-4-hydrogen-thinking.json"));
        await using var server = new FaultyProvider(reply);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["gemini"] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "k", Endpoint = server.Url + "v1beta", TimeoutSeconds = 10 };
            foreach (var level in new[] { "none", "low", "medium", "high", "xhigh", "max" })
            {
                o.Models[$"h-{level}"] = new() { Provider = "gemini", Model = "gemini-4-hydrogen", Reasoning = level };
                o.Models[$"c-{level}"] = new() { Provider = "gemini", Model = "gemini-4-carbon", Reasoning = level };
                o.Tasks[$"h-{level}"] = new() { Model = $"h-{level}" };
                o.Tasks[$"c-{level}"] = new() { Model = $"c-{level}" };
            }
        }).AddGoogle();
        await using var provider = services.BuildServiceProvider();
        var ai = provider.GetRequiredService<IZiarno>();
        var ct = TestContext.Current.CancellationToken;

        var expected = new Dictionary<string, string>
        {
            ["h-none"] = "low", ["h-low"] = "low", ["h-medium"] = "medium", ["h-high"] = "high", ["h-xhigh"] = "xhigh", ["h-max"] = "xhigh",
            ["c-none"] = "low", ["c-low"] = "low", ["c-medium"] = "medium", ["c-high"] = "high", ["c-xhigh"] = "high", ["c-max"] = "high",
        };
        foreach (var (task, level) in expected)
        {
            await ai.Chat(task).GetResponseAsync("Ile to 17 * 23?", cancellationToken: ct);
            var body = JsonNode.Parse(server.Requests[^1].Body)!;
            Assert.Equal(level, body["generationConfig"]!["thinkingConfig"]!["thinkingLevel"]!.GetValue<string>());
            Assert.Null(body["generationConfig"]!["thinkingConfig"]!["thinkingBudget"]);
        }

        Assert.Equal(expected.Count, server.Requests.Count);
    }

    [Fact]
    public void Response_with_thoughts_and_usage_from_a_recording()
    {
        using var document = JsonDocument.Parse(Fixture("gemini-4-hydrogen-thinking.json"));
        var usage = document.RootElement.GetProperty("usageMetadata");

        var response = GeminiParser.Parse(document.RootElement, "vertex", "gemini-4-hydrogen");

        Assert.Equal("gemini-4-hydrogen", response.ModelId);
        Assert.Contains("391", response.Text, StringComparison.Ordinal);
        Assert.Contains(response.Messages.SelectMany(m => m.Contents), c => c is TextReasoningContent { Text.Length: > 0 });
        Assert.Equal(usage.GetProperty("promptTokenCount").GetInt64(), response.Usage!.InputTokenCount);
        Assert.Equal(usage.GetProperty("thoughtsTokenCount").GetInt64(), response.Usage.ReasoningTokenCount);
        Assert.Equal(usage.GetProperty("candidatesTokenCount").GetInt64() + usage.GetProperty("thoughtsTokenCount").GetInt64(), response.Usage.OutputTokenCount);
    }

    [Fact]
    public void Function_call_with_a_thought_signature_goes_back_word_for_word()
    {
        var fixture = Fixture("gemini-4-hydrogen-function-call.json");
        using var document = JsonDocument.Parse(fixture);

        var response = GeminiParser.Parse(document.RootElement, "vertex", "gemini-4-hydrogen");

        var message = Assert.Single(response.Messages);
        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        var contents = GeminiRequest.Build(
        [
            new ChatMessage(ChatRole.User, "Zagadka."),
            .. response.Messages,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "W skrzynce jest 100 sztabek złota.")]),
        ], new ChatOptions { ModelId = "gemini-4-hydrogen" }, "vertex")["contents"]!.AsArray();

        var recorded = JsonNode.Parse(fixture)!["candidates"]![0]!["content"]!["parts"];
        Assert.True(JsonNode.DeepEquals(recorded, contents[1]!["parts"]), contents[1]!["parts"]!.ToJsonString());
        Assert.Contains(recorded!.AsArray(), p => p?["thoughtSignature"] is not null);
    }
}

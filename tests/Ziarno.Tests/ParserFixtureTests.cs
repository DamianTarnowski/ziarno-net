using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Ollama;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Parsing of responses recorded from real calls (live tests with ZIARNO_CAPTURE_DIR, 2026-11-03): gpt-6.1-sol-eu with reasoning and
/// a function call (a puzzle with boxes), a text stream, and gemma4:26b with a tool.
/// </summary>
public sealed class ParserFixtureTests
{
    private const string Model = "gpt-6.1-sol-eu";

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Response_with_reasoning_and_a_function_call()
    {
        using var document = JsonDocument.Parse(Fixture("responses-reasoning-function-call.json"));

        var response = ResponsesParser.Parse(document.RootElement, "azure", Model);

        var message = Assert.Single(response.Messages);
        var reasoning = Assert.Single(message.Contents.OfType<TextReasoningContent>());
        Assert.False(string.IsNullOrEmpty(reasoning.ProtectedData));
        var call = Assert.Single(message.Contents.OfType<FunctionCallContent>());
        Assert.Equal("otworz_skrzynke", call.Name);
        Assert.Equal("B", ((JsonElement)call.Arguments!["litera"]!).GetString());
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.True(response.Usage!.ReasoningTokenCount > 0);
        Assert.Equal(Model, message.AdditionalProperties![ResponsesRequest.OutputModelKey]);
    }

    [Fact]
    public void Recorded_turn_returns_word_for_word_in_the_next_request()
    {
        var fixture = Fixture("responses-reasoning-function-call.json");
        using var document = JsonDocument.Parse(fixture);
        var response = ResponsesParser.Parse(document.RootElement, "azure", Model);
        var call = response.Messages[0].Contents.OfType<FunctionCallContent>().Single();
        List<ChatMessage> history =
        [
            new(ChatRole.User, "zagadka"),
            .. response.Messages,
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "W skrzynce jest 100 sztabek złota.")]),
        ];

        var input = ResponsesRequest.Build(history, new ChatOptions { ModelId = Model }, ResponsesRequestTests.Settings, stream: false)["input"]!.AsArray();

        var output = JsonNode.Parse(fixture)!["output"]!.AsArray();
        Assert.Equal(output.Count + 2, input.Count);
        for (var i = 0; i < output.Count; i++)
        {
            Assert.True(JsonNode.DeepEquals(output[i], input[i + 1]), $"element {i} of the turn changed on the way");
        }

        Assert.Equal("function_call_output", input[^1]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Stateless_history_from_a_recording_blocks_a_change_of_the_revision_and_of_a_tool_argument()
    {
        using var document = JsonDocument.Parse(Fixture("responses-reasoning-function-call.json"));
        var settings = ResponsesRequestTests.Settings with { ResponsesScope = "rewizja-1" };
        var assistant = Assert.Single(ResponsesParser.Parse(document.RootElement, settings.ProviderName, Model, "rewizja-1").Messages);
        var options = new ChatOptions { ModelId = Model };
        var request = ResponsesRequest.Build([assistant], options, settings, stream: false);
        Assert.Equal(false, (bool?)request["store"]);
        Assert.False(request.ContainsKey("previous_response_id"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(document.RootElement.GetProperty("output").GetRawText()), request["input"]));

        var other = settings with { ResponsesScope = "rewizja-2" };
        var error = Assert.Throws<LlmException>(() => ResponsesRequest.Build([assistant], options, other, stream: false));
        Assert.Equal(ChatRecoveryMode.Stop, error.ChatRecovery);

        var originalCall = Assert.Single(assistant.Contents.OfType<FunctionCallContent>());
        var changed = new FunctionCallContent(originalCall.CallId, originalCall.Name, new Dictionary<string, object?> { ["litera"] = "C" });
        assistant.Contents[assistant.Contents.IndexOf(originalCall)] = changed;
        error = Assert.Throws<LlmException>(() => ResponsesRequest.Build([assistant], options, settings, stream: false));
        Assert.Equal(ChatRecoveryMode.Stop, error.ChatRecovery);
    }

    /// <summary>Arguments that the parser accepts (blank for a tool without parameters, an object from a proxy) must not invalidate the turn later.</summary>
    [Theory]
    [InlineData("\"\"", null), InlineData("\"\"", "rewizja-1")]
    [InlineData("""{"litera":"B"}""", null), InlineData("""{"litera":"B"}""", "rewizja-1")]
    public void Recorded_turn_is_replayed_with_the_arguments_that_the_parser_accepted(string arguments, string? scope)
    {
        var recorded = JsonNode.Parse(Fixture("responses-reasoning-function-call.json"))!;
        recorded["output"]!.AsArray().Single(item => (string?)item!["type"] == "function_call")!["arguments"] = JsonNode.Parse(arguments);
        using var document = JsonDocument.Parse(recorded.ToJsonString());
        var settings = ResponsesRequestTests.Settings with { ResponsesScope = scope };
        var assistant = Assert.Single(ResponsesParser.Parse(document.RootElement, settings.ProviderName, Model, scope).Messages);

        var request = ResponsesRequest.Build([assistant], new ChatOptions { ModelId = Model }, settings, stream: false);

        Assert.True(JsonNode.DeepEquals(recorded["output"], request["input"]));
    }

    [Fact]
    public async Task Stateless_stream_does_not_return_a_tool_call_after_truncation()
    {
        var state = new ResponsesStreamState("azure", Model, "rewizja-1");
        var steps = Fixture("responses-reasoning-function-call.sse").Split('\n')
            .Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => line[6..]).TakeWhile(data => !data.Contains("\"type\":\"response.completed\"", StringComparison.Ordinal));
        var text = string.Join("\n\n", steps.Select(data => "data: " + data));
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text + "\n\n"));
        await foreach (var frame in StreamReaders.ReadServerSentEventsAsync(
                           stream, TimeSpan.FromSeconds(5), "azure", Model, TestContext.Current.CancellationToken))
        {
            Assert.DoesNotContain(state.Apply(frame).SelectMany(update => update.Contents), part => part is FunctionCallContent);
        }

        Assert.Equal(LlmErrorKind.Unavailable, Assert.Throws<LlmException>(state.EnsureCompleted).Kind);
    }

    [Fact]
    public async Task Stream_with_reasoning_and_a_function_call()
    {
        var response = await ParseSse(Fixture("responses-reasoning-function-call.sse"));

        var message = Assert.Single(response.Messages);
        Assert.Contains(message.Contents, c => c is TextReasoningContent { ProtectedData.Length: > 0 });
        Assert.Equal("otworz_skrzynke", Assert.Single(message.Contents.OfType<FunctionCallContent>()).Name);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.True(message.AdditionalProperties!.ContainsKey(ResponsesRequest.OutputKey));
        Assert.True(response.Usage!.ReasoningTokenCount > 0);
    }

    [Fact]
    public void Recorded_cache_write_reaches_usage_and_cost()
    {
        // OpenAI gpt-6-luna recording (2026-11-06): the first call with long instructions writes the prefix to the cache.
        using var document = JsonDocument.Parse(Fixture("responses-cache-write.json"));

        var usage = ResponsesParser.Parse(document.RootElement, "openai", "gpt-6-luna").Usage!;

        Assert.Equal(5175, usage.InputTokenCount);
        Assert.Equal(0, usage.CachedInputTokenCount);
        Assert.Equal(5172, ModelPricing.CacheWriteTokens(usage));
        var pricing = new ModelPricing { InputPerMillion = 0.12m, CachedInputPerMillion = 0.012m, OutputPerMillion = 0.60m, CacheWriteInputPerMillion = 0.15m };
        Assert.Equal(((3 * 0.12m) + (5172 * 0.15m) + (15 * 0.60m)) / 1_000_000m, pricing.Calculate(usage));
        var withoutWriteRate = new ModelPricing { InputPerMillion = 0.12m, CachedInputPerMillion = 0.012m, OutputPerMillion = 0.60m };
        Assert.Equal(((5175 * 0.12m) + (15 * 0.60m)) / 1_000_000m, withoutWriteRate.Calculate(usage));
    }

    [Fact]
    public async Task Recorded_cache_write_in_a_stream()
    {
        var response = await ParseSse(Fixture("responses-cache-write.sse"));

        Assert.Equal(5175, response.Usage!.InputTokenCount);
        Assert.Equal(5172, ModelPricing.CacheWriteTokens(response.Usage));
        Assert.Contains("14", Assert.Single(response.Messages).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Text_stream_is_assembled_into_one_message_with_usage()
    {
        var updates = await SseUpdates(Fixture("responses-text-stream.sse"));
        var response = updates.ToChatResponse();

        Assert.True(updates.Count(u => u.Text.Length > 0) > 10);
        Assert.Contains("Warszaw", Assert.Single(response.Messages).Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        Assert.True(response.Usage!.OutputTokenCount > 0);
    }

    [Fact]
    public void Ollama_tool_call_with_the_provider_identifier()
    {
        using var document = JsonDocument.Parse(Fixture("ollama-tool-call.json"));

        var response = OllamaChatClient.Parse(document.RootElement, "mac", "gemma4:26b");

        var call = Assert.Single(response.Messages[0].Contents.OfType<FunctionCallContent>());
        Assert.Equal("call_qoz9t3ff", call.CallId);
        Assert.Equal("pobierz_kurs", call.Name);
        Assert.Equal("EUR", ((JsonElement)call.Arguments!["waluta"]!).GetString());
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal(215, response.Usage!.InputTokenCount);
    }

    [Fact]
    public void Ollama_ndjson_stream()
    {
        var hasCalls = false;
        var done = false;
        var updates = new List<ChatResponseUpdate>();
        foreach (var line in Fixture("ollama-stream.ndjson").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var document = JsonDocument.Parse(line);
            var update = OllamaChatClient.ParseStreamLine(document.RootElement, "mac", "gemma4:26b", "r1", ref hasCalls, out var lineDone);
            done |= lineDone;
            if (update is not null)
            {
                updates.Add(update);
            }
        }

        var response = updates.ToChatResponse();
        Assert.True(done);
        Assert.Contains("Warszaw", response.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(98, response.Usage!.OutputTokenCount);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
    }

    private static async Task<ChatResponse> ParseSse(string sse) => (await SseUpdates(sse)).ToChatResponse();

    private static async Task<List<ChatResponseUpdate>> SseUpdates(string sse)
    {
        var state = new ResponsesStreamState("azure", Model);
        var updates = new List<ChatResponseUpdate>();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
        await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "azure", Model, TestContext.Current.CancellationToken))
        {
            updates.AddRange(state.Apply(data));
        }

        state.EnsureCompleted();
        return updates;
    }
}

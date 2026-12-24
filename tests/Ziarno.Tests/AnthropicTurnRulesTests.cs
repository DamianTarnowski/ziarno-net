using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>What of an Anthropic turn counts: after a server-side fallback, in the usage counters, and in the next request.</summary>
public sealed class AnthropicTurnRulesTests
{
    private const string Tool = "otworz_skrzynke";

    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "key", "2026-10-21",
        PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<JsonObject> Events(string fixture) =>
        [.. File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture))
            .Where(l => l.StartsWith("data: ", StringComparison.Ordinal)).Select(l => JsonNode.Parse(l[6..])!.AsObject())];

    private static FaultyReply Stream(IEnumerable<JsonObject> events) =>
        FaultyReply.Stream(string.Concat(events.Select(e => $"event: {(string)e["type"]!}\ndata: {e.ToJsonString()}\n\n")));

    /// <summary>
    /// The recorded turn with a call, then the <c>fallback</c> block in the documented form, then the recorded turn with text. This is the
    /// documented course of a stream in which the first model refuses partway through.
    /// </summary>
    private static List<JsonObject> CallThenFallback()
    {
        var refused = Events("anthropic-thinking-tool.sse").Where(e => (string)e["type"]! is not ("message_delta" or "message_stop")).ToList();
        var answer = Events("anthropic-text.sse").Where(e => (string)e["type"]! != "message_start").ToList();
        foreach (var block in answer.Where(e => e.ContainsKey("index")))
        {
            block["index"] = (int)block["index"]! + 3;
        }

        return
        [
            .. refused,
            JsonNode.Parse("""{"type":"content_block_start","index":2,"content_block":{"type":"fallback","from":{"model":"claude-fable-5-2"},"to":{"model":"claude-opus-5-6"},"trigger":{"type":"refusal","category":"cyber"}}}""")!.AsObject(),
            JsonNode.Parse("""{"type":"content_block_stop","index":2}""")!.AsObject(),
            .. answer,
        ];
    }

    private static ServiceProvider Host(FaultyProvider server, bool liteLlm = false)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture" };
            if (liteLlm)
            {
                o.Providers["anthropic"].Settings["LiteLlmErrors"] = "Always";
            }

            o.Models["haiku"] = new() { Provider = "anthropic", Model = "claude-haiku-5-5" };
            o.Tasks["default"] = new() { Model = "haiku" };
        }).AddAnthropic();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Call_of_a_model_that_refused_partway_through_does_not_run_and_is_not_sent_back()
    {
        await using var server = new FaultyProvider(Stream(CallThenFallback()), Stream(Events("anthropic-text.sse")));
        await using var host = Host(server);
        var runs = 0;
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string? litera = null) => { runs++; return "ok"; }, Tool, "Opens a box.")] };
        var chat = host.GetRequiredService<IZiarno>().Chat();

        var response = await chat.GetStreamingResponseAsync("Open box B.", options, Ct).ToChatResponseAsync(Ct);

        Assert.Equal((0, ChatFinishReason.Stop), (runs, response.FinishReason));
        Assert.DoesNotContain(response.Messages.SelectMany(m => m.Contents), c => c is FunctionCallContent);
        Assert.StartsWith("250 EUR", response.Text, StringComparison.Ordinal);

        await chat.GetStreamingResponseAsync([new(ChatRole.User, "Open box B."), .. response.Messages, new(ChatRole.User, "Thanks.")], options, Ct).ToChatResponseAsync(Ct);

        // The turn goes back from the record: the thinking of the model that answered, without the call and thinking of the one that refused.
        var turn = JsonNode.Parse(server.Bodies[1])!["messages"]![1]!["content"]!.AsArray();
        Assert.Equal(["thinking", "text"], turn.Select(b => (string)b!["type"]!));
        Assert.StartsWith("CAQSiwoK", (string)turn[0]!["signature"]!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tool_use")]
    [InlineData("end_turn")]
    public async Task Stream_through_LiteLLM_gives_out_the_same_calls_as_a_direct_one(string stopReason)
    {
        var events = Events("anthropic-thinking-tool.sse");
        events.Single(e => (string)e["type"]! == "message_delta")["delta"]!["stop_reason"] = stopReason;
        await using var server = new FaultyProvider(Stream(events));
        await using var host = Host(server, liteLlm: true);
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string litera) => "ok", Tool, "Opens a box.").AsDeclarationOnly()] };

        var response = await host.GetRequiredService<IZiarno>().Chat().GetStreamingResponseAsync("Open box B.", options, Ct).ToChatResponseAsync(Ct);

        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal("B", Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).Arguments?["litera"]?.ToString());
    }

    private static UsageDetails Usage(IEnumerable<JsonObject> events)
    {
        var state = new AnthropicStreamState("anthropic", "claude-haiku-5-5", () => "id");
        foreach (var e in events)
        {
            _ = state.Apply(e.ToJsonString());
        }

        return AnthropicChatClient.BuildResponse([state.Segment], "anthropic", "claude-haiku-5-5").Usage!;
    }

    private static (long?, long?, long?, long?, long?) Counters(UsageDetails usage) =>
        (usage.InputTokenCount, usage.CachedInputTokenCount, usage.OutputTokenCount, usage.TotalTokenCount, usage.ReasoningTokenCount);

    /// <summary>The API reference makes the counters of <c>message_delta</c> nullable and allows more than one such event.</summary>
    [Fact]
    public void Null_counter_or_a_further_delta_without_counters_does_not_erase_the_reported_usage()
    {
        var recorded = Counters(Usage(Events("anthropic-text.sse")));
        Assert.All(new[] { recorded.Item1, recorded.Item2, recorded.Item3, recorded.Item4, recorded.Item5 }, c => Assert.True(c > 0));

        var nulls = Events("anthropic-text.sse");
        var usage = nulls.Single(e => (string)e["type"]! == "message_delta")["usage"]!.AsObject();
        foreach (var name in new[] { "input_tokens", "cache_read_input_tokens", "cache_creation_input_tokens" })
        {
            usage[name] = null;
        }

        Assert.Equal(recorded, Counters(Usage(nulls)));

        foreach (var further in new[] { """{"type":"message_delta","delta":{}}""", """{"type":"message_delta","delta":{},"usage":null}""", """{"type":"message_delta","delta":{},"usage":{"output_tokens":null}}""" })
        {
            var events = Events("anthropic-text.sse");
            events.Insert(events.Count - 1, JsonNode.Parse(further)!.AsObject());
            Assert.Equal(recorded, Counters(Usage(events)));
        }
    }

    private static JsonObject Build(ChatOptions options, params ChatMessage[] messages) =>
        AnthropicRequest.Build(messages, options, Settings, stream: false, useFallback: false);

    /// <summary>The API answers 400 to a system prompt or a turn of whitespace only; from the history, the turn would come back in every request.</summary>
    [Fact]
    public void Whitespace_alone_is_not_sent_as_the_system_prompt_or_as_a_turn()
    {
        var body = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-thinking-tool.json")))!.AsObject();
        body["stop_reason"] = "end_turn";
        body["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "\n\n" });
        using var document = JsonDocument.Parse(body.ToJsonString());
        var blank = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", "claude-haiku-5-5").Messages[0];

        var request = Build(new() { ModelId = "claude-haiku-5-5", Instructions = "  " }, new(ChatRole.System, "\n"), new(ChatRole.User, "Hi"), blank, new(ChatRole.User, "Hello?"));

        Assert.False(request.ContainsKey("system"));
        Assert.Equal("user", (string)Assert.Single(request["messages"]!.AsArray())!["role"]!);
    }

    [Theory]
    [InlineData("")]
    [InlineData("call.1")]
    public void Call_and_its_result_get_the_same_identifier(string id)
    {
        var body = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-thinking-tool.json")))!.AsObject();
        body["content"]!.AsArray().Single(b => (string)b!["type"]! == "tool_use")!["id"] = id;
        using var document = JsonDocument.Parse(body.ToJsonString());
        var recorded = AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", "claude-haiku-5-5").Messages[0];
        ChatMessage foreign = new(ChatRole.Assistant, [new FunctionCallContent(id, Tool)]);

        foreach (var turn in new[] { recorded, foreign })
        {
            var messages = Build(new() { ModelId = "claude-haiku-5-5" },
                new(ChatRole.User, "Open box B."), turn, new(ChatRole.Tool, [new FunctionResultContent(id, "ok")]))["messages"]!;
            var call = messages[1]!["content"]!.AsArray().Single(b => (string)b!["type"]! == "tool_use")!;
            Assert.Equal((string)call["id"]!, (string)messages[2]!["content"]![0]!["tool_use_id"]!);
            Assert.Matches("^[a-zA-Z0-9_-]+$", (string)call["id"]!);
        }
    }

    [Theory]
    [InlineData("mediun", ReasoningEffort.Medium, "medium", null)]
    [InlineData("xhigh", ReasoningEffort.None, "xhigh", null)]
    [InlineData("none", ReasoningEffort.None, "low", "disabled")]
    [InlineData(null, ReasoningEffort.None, "low", "disabled")]
    public void Unknown_raw_effort_is_ignored_and_a_known_one_decides_about_thinking(string? raw, ReasoningEffort effort, string expected, string? thinking)
    {
        var options = new ChatOptions { ModelId = "claude-haiku-5-5", Reasoning = new() { Effort = effort } };
        if (raw is not null)
        {
            options.AdditionalProperties = new() { [ZiarnoKeys.Effort] = raw };
        }

        var body = Build(options, new ChatMessage(ChatRole.User, "Hi"));

        Assert.Equal((expected, thinking), ((string?)body["output_config"]!["effort"], (string?)body["thinking"]?["type"]));
    }
}

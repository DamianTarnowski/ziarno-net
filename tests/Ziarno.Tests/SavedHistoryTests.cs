using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Compaction;
using Ziarno.OpenAI;
using Ziarno.Providers;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>A conversation saved as JSON and loaded again must look the same to the model and to every estimate.</summary>
public sealed class SavedHistoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, .. Enumerable.Repeat((byte)7, 30_000)];

    private static List<ChatMessage> Reload(List<ChatMessage> history) => JsonSerializer.Deserialize<List<ChatMessage>>(
        JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;

    private static List<ChatMessage> WithResult(object? result) =>
    [
        new(ChatRole.User, "Show me the page"),
        new(ChatRole.Assistant, [new FunctionCallContent("call_1", "screenshot", new Dictionary<string, object?>())]),
        new(ChatRole.Tool, [new FunctionResultContent("call_1", result)]),
        new(ChatRole.User, "And now?"),
    ];

    public static TheoryData<string> Results => ["image", "list", "text", "string", "address", "number", "amount", "flag", "record", "node", "text node", "date", "names", "none"];

    private sealed record Invoice(string Number, decimal Total);

    private static object? Result(string kind) => kind switch
    {
        "image" => new DataContent(Png, "image/png"),
        "list" => new List<AIContent> { new TextContent("The page:"), new DataContent(Png, "image/png") },
        "text" => new TextContent("zażółć"),
        "address" => new UriContent("https://example.com/a.png", "image/png"),
        "number" => 42,
        "amount" => 1234.50m,
        "flag" => true,
        "record" => new Invoice("FV/1", 12.30m),
        "node" => new JsonObject { ["b"] = 1, ["a"] = "zażółć" },
        "text node" => JsonValue.Create("ok"),
        "date" => new DateOnly(2026, 12, 25),
        "names" => new List<string> { "Ola", "Jan" },
        "none" => null,
        _ => "plain",
    };

    [Theory]
    [MemberData(nameof(Results))]
    public void Tool_result_is_sent_and_counted_the_same_after_loading(string kind)
    {
        var live = WithResult(Result(kind));
        var saved = Reload(live);

        Assert.Equal(OpenAI(live), OpenAI(saved));
        Assert.Equal(Claude(live), Claude(saved));
        Assert.Equal(Gemini(live), Gemini(saved));
        Assert.Equal(CompactionTokens.Estimate(live), CompactionTokens.Estimate(saved));
        Assert.InRange(CompactionTokens.Estimate(saved), 1, 2_000);
        Assert.Equal(PromptPrefixDriftKind.None, Drift(live, saved));
    }

    private static string OpenAI(List<ChatMessage> history) =>
        ResponsesRequest.Build(history, new() { ModelId = "gpt-6-luna" }, ResponsesRequestTests.Settings, stream: false)["input"]!.ToJsonString();

    private static string Claude(List<ChatMessage> history) => AnthropicRequest.Build(history, new() { ModelId = "claude-haiku-5-5", MaxOutputTokens = 100 },
        new AnthropicSettings("anthropic", new Uri("https://api.anthropic.com/"), "klucz", "2026-10-21", PromptCaching: true, RefusalFallback: true, StrictTools: true,
            WebSearchMaxUses: 5, MaxPauseContinuations: 5, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)), stream: false, useFallback: false)["messages"]!.ToJsonString();

    private static string Gemini(List<ChatMessage> history) =>
        Google.GeminiRequest.Build(history, new ChatOptions { ModelId = "gemini-3.8-flash" }, "vertex")["contents"]!.ToJsonString();

    private static PromptPrefixDriftKind Drift(List<ChatMessage> before, List<ChatMessage> after) =>
        PromptPrefixTracker.Compare(PromptPrefixTracker.Fingerprint(before), PromptPrefixTracker.Fingerprint(after)).Drift;

    /// <summary>Keep the tool failure visible to the provider after reloading the same conversation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_tool_is_sent_the_same_after_loading(bool streaming)
    {
        using var server = new ToolLoopTests.ScriptedServer(
            [streaming ? ToolLoopTests.Reply.CallSse : ToolLoopTests.Reply.CallJson, streaming ? ToolLoopTests.Reply.TextSse : ToolLoopTests.Reply.TextJson]);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["glowny"] = new() { Type = "OpenAI", Endpoint = server.Url, ApiKey = "nieistotny", TimeoutSeconds = 30 };
            o.Models["glowny"] = new() { Provider = "glowny", Model = "gpt-6.1-sol-eu", Reasoning = "low" };
            o.Tasks["default"] = new TaskOptions { Model = "glowny" };
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        Func<string, string> open = static litera => throw new InvalidOperationException("skrzynka " + litera);
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create(open, "otworz_skrzynke", "Otwiera skrzynkę o podanej literze.")] };
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var response = streaming
            ? await chat.GetStreamingResponseAsync("Open the box.", options, Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync("Open the box.", options, Ct);

        List<ChatMessage> live = [new(ChatRole.User, "Open the box."), .. response.Messages, new(ChatRole.User, "And now?")];
        var saved = Reload(live);

        Assert.NotNull(live.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Exception);
        Assert.Contains("\"is_error\":true", Claude(live), StringComparison.Ordinal);
        Assert.Equal(Claude(live), Claude(saved));
        Assert.Contains("\"error\":", Gemini(live), StringComparison.Ordinal);
        Assert.Equal(Gemini(live), Gemini(saved));
        Assert.Equal(PromptPrefixDriftKind.None, Drift(live, saved));
        Assert.DoesNotContain("tool_failed", OpenAI(live) + Claude(live) + Gemini(live), StringComparison.Ordinal);
    }

    /// <summary>Approval messages are omitted from the provider prefix.</summary>
    [Fact]
    public void Messages_with_approvals_only_are_not_part_of_the_prefix()
    {
        var call = new FunctionCallContent("call_1", "close", new Dictionary<string, object?>());
        var request = new ToolApprovalRequestContent("r1", call);
        ChatMessage first = new(ChatRole.User, "Close the ticket");
        List<ChatMessage> asked = [first, new(ChatRole.Assistant, [request]), new(ChatRole.User, [request.CreateResponse(true)])];
        List<ChatMessage> done = [first, new(ChatRole.Assistant, [call]), new(ChatRole.Tool, [new FunctionResultContent("call_1", "ok")]), new(ChatRole.Assistant, "Done")];

        Assert.Equal(1, PromptPrefixTracker.Fingerprint(asked).MessageCount);
        Assert.Equal(PromptPrefixDriftKind.None, Drift(asked, done));
        Assert.Equal(PromptPrefixDriftKind.HistoryModified, Drift(done, [first, new(ChatRole.Assistant, [call]), new(ChatRole.Tool, [new FunctionResultContent("call_1", "no")]), new(ChatRole.Assistant, "Done")]));
    }

    [Fact]
    public void Moved_cache_marker_is_no_drift_and_another_file_is()
    {
        static ChatMessage File(string id, bool marked)
        {
            var file = new HostedFileContent(id);
            return new(ChatRole.User, [new TextContent("Read this") { AdditionalProperties = marked ? new() { [ZiarnoKeys.CacheBreakpoint] = true } : null }, file]);
        }

        var first = PromptPrefixTracker.Fingerprint([File("file-1", marked: true)]);

        Assert.Equal(PromptPrefixDriftKind.None, PromptPrefixTracker.Compare(first, PromptPrefixTracker.Fingerprint([File("file-1", marked: false), new(ChatRole.User, "more")])).Drift);
        Assert.NotEqual(PromptPrefixDriftKind.None, PromptPrefixTracker.Compare(first, PromptPrefixTracker.Fingerprint([File("file-2", marked: true)])).Drift);
    }

    [Theory]
    [InlineData("""{"$type":"invoice","uri":"data:image/png;base64,AAAA"}""")]
    [InlineData("""{"$type":"data","uri":"not an address"}""")]
    [InlineData("""[{"$type":"data","uri":"data:image/png;base64,AAAA"},{"number":1}]""")]
    [InlineData("""[]""")]
    public void Other_json_results_stay_json(string json)
    {
        using var document = JsonDocument.Parse(json);

        Assert.True(JsonElement.DeepEquals(document.RootElement, JsonDocument.Parse(ZiarnoJson.ToolResultToString(document.RootElement)).RootElement));
    }

    [Fact]
    public void Text_file_counts_as_its_text_and_reaches_the_summary()
    {
        var file = new DataContent(Encoding.UTF8.GetBytes("Penalty 4711 PLN. " + string.Concat(Enumerable.Repeat("The parties agree on the delivery. ", 1000))), "text/plain");
        var message = new ChatMessage(ChatRole.User, [new TextContent("Here is the contract."), file]);

        Assert.InRange(CompactionTokens.Estimate(message), 6_000, 9_000);
        var transcript = new StringBuilder();
        ChatCompactor.Transcript(transcript, message);
        Assert.Contains("4711", transcript.ToString(), StringComparison.Ordinal);
        Assert.InRange(transcript.Length, 5_000, 7_000);
    }

    [Fact]
    public void Web_search_results_of_Claude_count_in_the_next_turns()
    {
        var plain = new ChatMessage(ChatRole.Assistant, "It is sunny.");
        var searched = new ChatMessage(ChatRole.Assistant, "It is sunny.") { AdditionalProperties = new() { [ZiarnoKeys.ServerToolResultTokens] = 7_000L } };

        Assert.Equal(7_000, CompactionTokens.Estimate(searched) - CompactionTokens.Estimate(plain));
        Assert.Equal(7_000, CompactionTokens.Estimate(Reload([searched])[0]) - CompactionTokens.Estimate(plain));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Server_that_numbers_calls_from_zero_does_not_lose_an_approved_write(bool streaming)
    {
        static JsonObject Call(string name) => new() { ["index"] = 0, ["id"] = "0", ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = "{}" } };
        FaultyReply Reply(JsonObject message, string finish)
        {
            message["role"] = "assistant";
            var choice = new JsonObject { ["index"] = 0, [streaming ? "delta" : "message"] = message, ["finish_reason"] = finish };
            var body = new JsonObject { ["id"] = "c", ["model"] = "m", ["choices"] = new JsonArray(choice), ["usage"] = new JsonObject { ["prompt_tokens"] = 1, ["completion_tokens"] = 1 } }.ToJsonString();
            return streaming ? FaultyReply.Stream($"data: {body}\n\ndata: [DONE]\n\n") : FaultyReply.Body(body);
        }

        await using var server = new FaultyProvider(
            Reply(new() { ["tool_calls"] = new JsonArray(Call("read")) }, "tool_calls"), Reply(new() { ["content"] = "read done" }, "stop"),
            Reply(new() { ["tool_calls"] = new JsonArray(Call("write")) }, "tool_calls"), Reply(new() { ["content"] = "written" }, "stop"));
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["local"] = new() { Type = "OpenAICompatible", Endpoint = server.Url.TrimEnd('/'), ApiKey = "offline-fixture" };
            o.Models["m"] = new() { Provider = "local", Model = "m" };
            o.Tasks["default"] = new() { Model = "m" };
        }).AddOpenAI();
        await using var host = services.BuildServiceProvider();
        var written = 0;
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create(() => "data", "read"), new ApprovalRequiredAIFunction(AIFunctionFactory.Create(() => { written++; return "ok"; }, "write"))],
        };
        var chat = host.GetRequiredService<IZiarno>().Chat();
        List<ChatMessage> history = [];
        async Task<ChatResponse> Say(ChatMessage message)
        {
            history.Add(message);
            var response = streaming ? await chat.GetStreamingResponseAsync(history, options, Ct).ToChatResponseAsync(Ct) : await chat.GetResponseAsync(history, options, Ct);
            history.AddRange(response.Messages);
            return response;
        }

        await Say(new(ChatRole.User, "read x"));
        var proposal = await Say(new(ChatRole.User, "write x"));
        var request = Assert.Single(proposal.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
        var answer = await Say(new(ChatRole.User, [request.CreateResponse(true)]));

        Assert.Equal(1, written);
        Assert.Equal("written", answer.Text);
        var ids = JsonNode.Parse(server.Requests[^1].Body)!["messages"]!.AsArray().Where(m => (string?)m!["role"] == "tool").Select(m => (string?)m!["tool_call_id"]).ToList();
        Assert.Equal(2, ids.Distinct().Count());
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Agents;
using Ziarno.Providers;
using Ziarno.Testing;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Blank argument text. Many servers send it for a tool without parameters, so such a call runs; for a tool with parameters nobody knows
/// what the model wanted to restrict, so the tool does not run and the model gets an error it can correct. The calls are recorded ones
/// with the argument text blanked in every event.
/// </summary>
public sealed class BlankToolArgumentsTests
{
    private const string Hint = "{} for no arguments";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name))
        .Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>The recording with every argument text replaced; fragments of the arguments are left out.</summary>
    private static List<string> Blank(IEnumerable<string> events, string? blank)
    {
        static bool Set(JsonNode? node, string? blank)
        {
            var changed = false;
            switch (node)
            {
                case JsonObject owner:
                    if (owner["arguments"] is JsonValue)
                    {
                        owner["arguments"] = blank;
                        changed = true;
                    }

                    foreach (var (_, child) in owner.ToList())
                    {
                        changed |= Set(child, blank);
                    }

                    break;
                case JsonArray items:
                    foreach (var child in items)
                    {
                        changed |= Set(child, blank);
                    }

                    break;
            }

            return changed;
        }

        var changed = false;
        List<string> result = [];
        foreach (var text in events.Where(e => !e.Contains("function_call_arguments.delta", StringComparison.Ordinal)))
        {
            var data = JsonNode.Parse(text)!;
            changed |= Set(data, blank);
            result.Add(data.ToJsonString());
        }

        Assert.True(changed);
        return result;
    }

    private static string Reply(string name, string? blank) => name.EndsWith(".json", StringComparison.Ordinal)
        ? Blank([Fixture(name)], blank).Single()
        : string.Concat(Blank(Fixture(name).Split('\n').Where(l => l.StartsWith("data: {", StringComparison.Ordinal)).Select(l => l["data: ".Length..]), blank)
            .Select(e => $"data: {e}\n\n")) + "data: [DONE]\n\n";

    private static ServiceProvider Host(string type, string endpoint, bool pinned = false)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["main"] = new() { Type = type, Endpoint = endpoint, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            if (pinned)
            {
                o.Providers["main"].Settings["LiteLlmResponsesRevision"] = "r1";
            }

            o.Models["main"] = new() { Provider = "main", Model = "test-model" };
            o.Tasks["default"] = new() { Model = "main" };
            if (type == "OpenAI")
            {
                o.Realtime.Tasks["voice"] = new() { Model = "main", Voice = "marin" };
            }
        }).AddOpenAI();
        return services.BuildServiceProvider();
    }

    private static AIFunction Tool(string name, bool parameters, Action run) => parameters
        ? AIFunctionFactory.Create((string? filter = null) => { run(); return "done"; }, name, "Test tool.")
        : AIFunctionFactory.Create(() => { run(); return "done"; }, name, "Test tool.");

    public static TheoryData<string, bool, string> Chats()
    {
        var data = new TheoryData<string, bool, string>();
        foreach (var api in new[] { "OpenAI", "OpenAICompatible" })
        {
            foreach (var streaming in new[] { false, true })
            {
                data.Add(api, streaming, "");
                data.Add(api, streaming, " \n");
                data.Add(api, streaming, "null");
            }
        }

        return data;
    }

    private static async Task<(int Runs, string SecondRequest)> ChatAsync(string api, bool streaming, string? blank, bool parameters, bool pinned = false)
    {
        var (call, text, tool) = api == "OpenAI"
            ? ("responses-reasoning-function-call", streaming ? "responses-text-stream" : "responses-cache-write", "otworz_skrzynke")
            : ("chat-completions/ollama-v1-tool-call", "chat-completions/ollama-v1-text", "pobierz_kurs");
        var extension = streaming ? ".sse" : ".json";
        FaultyReply Answer(string body) => streaming ? FaultyReply.Stream(body) : FaultyReply.Body(body);
        await using var server = new FaultyProvider(Answer(Reply(call + extension, blank)), Answer(Fixture(text + extension)));
        using var host = Host(api, pinned ? server.Url.TrimEnd('/') + "/v1" : server.Url, pinned);
        var runs = 0;
        var options = new ChatOptions { Tools = [Tool(tool, parameters, () => runs++)] };
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var response = streaming
            ? await chat.GetStreamingResponseAsync("Do it.", options, Ct).ToChatResponseAsync(Ct)
            : await chat.GetResponseAsync("Do it.", options, Ct);

        Assert.NotEmpty(response.Text);
        return (runs, server.Bodies[1]);
    }

    [Theory, MemberData(nameof(Chats))]
    public async Task Chat_does_not_run_a_tool_with_parameters_and_tells_the_model(string api, bool streaming, string blank)
    {
        var (runs, second) = await ChatAsync(api, streaming, blank, parameters: true);

        Assert.Equal(0, runs);
        Assert.Contains(Hint, second, StringComparison.Ordinal);
    }

    [Theory, MemberData(nameof(Chats))]
    public async Task Chat_runs_a_tool_without_parameters(string api, bool streaming, string blank)
    {
        var (runs, second) = await ChatAsync(api, streaming, blank, parameters: false);

        Assert.Equal(1, runs);
        Assert.Contains("done", second, StringComparison.Ordinal);
    }

    /// <summary>A pinned LiteLLM route sends the recorded turn back only when it matches the call in the history.</summary>
    [Theory, InlineData(""), InlineData(" "), InlineData("null"), InlineData(null)]
    public async Task Pinned_route_continues_after_a_call_without_arguments(string? blank)
    {
        var (runs, second) = await ChatAsync("OpenAI", streaming: false, blank, parameters: false, pinned: true);

        Assert.Equal(1, runs);
        Assert.Contains("done", second, StringComparison.Ordinal);
    }

    [Theory, InlineData(true, ""), InlineData(true, " "), InlineData(true, "null"), InlineData(false, ""), InlineData(false, " "), InlineData(false, "null")]
    public async Task Voice_session_runs_only_a_tool_without_parameters(bool parameters, string blank)
    {
        var lines = Blank(Fixture("realtime-tool-call.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries), blank);
        await using var server = new FaultyProvider(FaultyReply.WebSocket(lines, then: StreamEnd.End));
        await using var host = Host("OpenAI", server.Url + "v1");
        var runs = 0;
        await using var session = await host.GetRequiredService<IZiarno>().Realtime("voice")
            .CreateSessionAsync(new RealtimeSessionOptions { Tools = [Tool("pogoda", parameters, () => runs++)] }, Ct);
        await foreach (var _ in session.GetStreamingResponseAsync(Ct))
        {
        }

        Assert.Equal(parameters ? 0 : 1, runs);
    }

    [Theory]
    [InlineData(" ", true, false)]
    [InlineData(" ", false, true)]
    [InlineData(null, true, true)]   // the browser says that there are none
    public async Task Tool_from_the_browser_with_blank_arguments_runs_only_without_parameters(string? arguments, bool parameters, bool runsTool)
    {
        using var host = Host("OpenAI", "http://127.0.0.1:1/");
        var runs = 0;

        var output = await host.GetRequiredService<IZiarno>().RealtimeBrowser("voice")
            .ExecuteToolAsync(new RealtimeToolCall("lookup", arguments, "call_1"), [Tool("lookup", parameters, () => runs++)], Ct);

        Assert.Equal(runsTool ? 1 : 0, runs);
        Assert.Equal(runsTool ? RealtimeToolStatus.Executed : RealtimeToolStatus.Failed, output.Status);
        Assert.Contains(runsTool ? "done" : Hint, output.Output, StringComparison.Ordinal);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Durable_run_executes_only_a_tool_without_parameters(bool parameters)
    {
        await using var server = new FaultyProvider(
            FaultyReply.Body(Reply("chat-completions/ollama-v1-tool-call.json", "")), FaultyReply.Body(Fixture("chat-completions/ollama-v1-text.json")));
        using var host = Host("OpenAICompatible", server.Url);
        var runs = 0;
        var toolbox = new Toolbox().Write(Tool("pobierz_kurs", parameters, () => runs++), trusted: true);
        var runner = new DurableAgentRunner(host.GetRequiredService<IZiarno>(), new InMemoryAgentRunStore(), toolbox);

        var result = await runner.StartOrResumeAsync(new AgentRunRequest
        {
            Tenant = "tenant", User = "user", TaskName = "default", Prompt = "Do it.", IdempotencyKey = "k", WriteMode = ToolWriteMode.AutoExecute,
        }, Ct);

        Assert.Equal(AgentRunStatus.Completed, result.Run.Status);
        Assert.Equal(parameters ? 0 : 1, runs);
        Assert.Contains(parameters ? Hint : "done", server.Bodies[1], StringComparison.Ordinal);
    }

    [Theory, InlineData("null"), InlineData(" null\n")]
    public void Text_null_is_the_same_call_as_the_recorded_one(string arguments) =>
        Assert.True(ZiarnoJson.SameArguments(arguments, ZiarnoJson.CreateFunctionCall("c1", "lookup", arguments)));

    [Theory, InlineData(""), InlineData(" ")]
    public void Blank_text_stays_with_the_call_in_a_saved_history(string blank)
    {
        var call = ZiarnoJson.CreateFunctionCall("c1", "lookup", blank);
        var saved = JsonSerializer.Deserialize<ChatMessage>(
            JsonSerializer.Serialize(new ChatMessage(ChatRole.Assistant, [call]), AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!
            .Contents.OfType<FunctionCallContent>().Single();

        Assert.All([call, saved], c =>
        {
            Assert.Null(c.Exception);
            Assert.Empty(c.Arguments!);
            Assert.Equal(blank, c.AdditionalProperties![ZiarnoKeys.RawToolArguments]!.ToString());
            Assert.True(ZiarnoJson.SameArguments(blank, c));
            Assert.False(ToolArguments.IsValid(Tool("lookup", parameters: true, () => { }), c));
            Assert.True(ToolArguments.IsValid(Tool("lookup", parameters: false, () => { }), c));

            // Once somebody fills the arguments in, the call is an ordinary one.
            c.Arguments!["filter"] = "x";
            Assert.True(ToolArguments.IsValid(Tool("lookup", parameters: true, () => { }), c));
            Assert.False(ZiarnoJson.SameArguments(blank, c));
        });
    }
}

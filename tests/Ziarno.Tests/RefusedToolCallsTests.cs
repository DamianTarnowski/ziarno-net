using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// A turn that ended with a refusal or a content filter after the model had already called a tool. The recording is a real
/// gemini-3.8-flash response with a call to <c>otworz_skrzynke</c> (<c>gemini-function-call.json</c> and <c>.sse</c>) whose finish
/// reason was changed mechanically from <c>STOP</c> to <c>SAFETY</c>; it is a modified recording, not a new model response (there is no
/// recording of a real refusal with a tool call, and one is not provoked on purpose). First the behavior of the bare MEAI loop, on
/// which the Ziarno loop is built: it executes the call and runs another round regardless of the finish reason, but calls with
/// <see cref="FunctionCallContent.InformationalOnly"/> are neither executed nor sent for approval. Then the Ziarno loop: calls from a
/// refused turn go back to the caller unexecuted, without another round and without an approval request, also to an application that runs
/// its own loop on declarations; a normal finish is unchanged.
/// </summary>
public sealed class RefusedToolCallsTests
{
    private const string Model = "gemini-3.8-flash";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>The recording with the finish reason changed from <c>STOP</c> to <c>SAFETY</c> (the only change).</summary>
    internal static string Refused(string name)
    {
        var text = Fixture(name);
        Assert.Equal(1, CountOf(text, "\"finishReason\": \"STOP\""));
        return text.Replace("\"finishReason\": \"STOP\"", "\"finishReason\": \"SAFETY\"", StringComparison.Ordinal);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static ChatResponse Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return GeminiParser.Parse(document.RootElement, "gemini", Model);
    }

    /// <summary>A tool that counts its executions (the argument is optional, so an empty argument set would execute too).</summary>
    private sealed class Skrzynka
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public AIFunction Tool() => AIFunctionFactory.Create(
            (string? litera = null) =>
            {
                Interlocked.Increment(ref _calls);
                return $"Skrzynka {litera ?? "(bez litery)"}: kartka.";
            },
            "otworz_skrzynke",
            "Otwiera skrzynkę o podanej literze.");
    }

    /// <summary>Replays parsed response recordings in order (without streaming and as stream updates) and counts the rounds.</summary>
    private sealed class Replay(params Func<ChatResponse>[] responses) : IChatClient
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        private ChatResponse Next() => responses[Math.Min(Interlocked.Increment(ref _calls), responses.Length) - 1]();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Next());

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in Next().ToChatResponseUpdates())
            {
                await Task.Yield();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static async Task<ChatResponse> RunAsync(IChatClient chat, ChatOptions options, bool streaming) => streaming
        ? await chat.GetStreamingResponseAsync("Otwórz skrzynkę B.", options, Ct).ToChatResponseAsync(Ct)
        : await chat.GetResponseAsync("Otwórz skrzynkę B.", options, Ct);

    // ---- The MEAI loop alone ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bare_MEAI_loop_executes_a_call_from_a_turn_ended_by_the_filter(bool streaming)
    {
        // The parser marks such a call as informational only; without the mark the bare loop does not look at the finish reason.
        var replay = new Replay(() =>
        {
            var response = Parse(Refused("gemini-function-call.json"));
            Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).InformationalOnly = false;
            return response;
        }, () => Parse(Fixture("gemini-text-after-limit.json")));
        using var loop = new FunctionInvokingChatClient(replay);
        var skrzynka = new Skrzynka();

        Assert.Equal(ChatFinishReason.ContentFilter, Parse(Refused("gemini-function-call.json")).FinishReason);
        await RunAsync(loop, new ChatOptions { Tools = [skrzynka.Tool()] }, streaming);

        Assert.Equal(1, skrzynka.Calls);   // the tool was executed despite SAFETY
        Assert.Equal(2, replay.Calls);     // and there was another model round
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MEAI_loop_does_not_execute_InformationalOnly_calls_and_does_not_ask_for_approval(bool streaming, bool approval)
    {
        var replay = new Replay(() =>
        {
            var response = Parse(Refused("gemini-function-call.json"));
            foreach (var call in response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
            {
                call.InformationalOnly = true;
            }

            return response;
        }, () => Parse(Fixture("gemini-text-after-limit.json")));
        using var loop = new FunctionInvokingChatClient(replay);
        var skrzynka = new Skrzynka();
        AITool tool = approval ? new ApprovalRequiredAIFunction(skrzynka.Tool()) : skrzynka.Tool();

        var response = await RunAsync(loop, new ChatOptions { Tools = [tool] }, streaming);

        Assert.Equal(0, skrzynka.Calls);
        Assert.Equal(1, replay.Calls);
        Assert.Empty(response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
        Assert.Empty(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
    }

    // ---- The Ziarno loop on a local provider with the recording ----

    private static ServiceProvider Build(FaultyProvider server)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["gemini"] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "k", Endpoint = server.Url + "v1beta", TimeoutSeconds = 30 };
            o.Models["flash"] = new() { Provider = "gemini", Model = Model, Reasoning = "low" };
            o.Tasks["default"] = new() { Model = "flash" };
        }).AddGoogle();
        return services.BuildServiceProvider();
    }

    private static FaultyReply Call(bool streaming, bool refused)
    {
        var name = streaming ? "gemini-function-call.sse" : "gemini-function-call.json";
        var body = refused ? Refused(name) : Fixture(name);
        return streaming ? FaultyReply.Body(body, "text/event-stream") : FaultyReply.Body(body);
    }

    private static FaultyReply Text(bool streaming) => streaming
        ? FaultyReply.Body(Fixture("gemini-text-after-tools.sse"), "text/event-stream")
        : FaultyReply.Body(Fixture("gemini-text-after-limit.json"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ziarno_loop_does_not_execute_calls_from_a_turn_ended_by_the_filter(bool streaming)
    {
        await using var server = new FaultyProvider(Call(streaming, refused: true), Text(streaming));
        using var host = Build(server);
        var skrzynka = new Skrzynka();

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()] }, streaming);

        Assert.Equal(0, skrzynka.Calls);
        Assert.Single(server.Bodies);   // no further round
        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
        var call = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.Equal("otworz_skrzynke", call.Name);
        Assert.True(call.InformationalOnly);
        Assert.Equal("B", call.Arguments!["litera"]!.ToString());
        Assert.Empty(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tool_with_approval_in_a_refused_turn_makes_no_approval_request(bool streaming)
    {
        await using var server = new FaultyProvider(Call(streaming, refused: true), Text(streaming));
        using var host = Build(server);
        var skrzynka = new Skrzynka();

        var response = await RunAsync(
            host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [new ApprovalRequiredAIFunction(skrzynka.Tool())] }, streaming);

        Assert.Equal(0, skrzynka.Calls);
        Assert.Single(server.Bodies);
        Assert.Empty(response.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Normal_finish_is_unchanged_tool_executed_and_another_round(bool streaming)
    {
        await using var server = new FaultyProvider(Call(streaming, refused: false), Text(streaming));
        using var host = Build(server);
        var skrzynka = new Skrzynka();

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()] }, streaming);

        Assert.Equal(1, skrzynka.Calls);
        Assert.Equal(2, server.Bodies.Count);
        Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());   // after execution MEAI itself marks them as InformationalOnly
        Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.False(string.IsNullOrWhiteSpace(response.Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_from_a_turn_with_an_unknown_finish_reason_does_not_run(bool streaming)
    {
        // The recording with the finish reason changed to one that says the call is not usable.
        var name = streaming ? "gemini-function-call.sse" : "gemini-function-call.json";
        var body = Fixture(name).Replace("\"finishReason\": \"STOP\"", "\"finishReason\": \"TOO_MANY_TOOL_CALLS\"", StringComparison.Ordinal);
        Assert.NotEqual(Fixture(name), body);
        await using var server = new FaultyProvider(streaming ? FaultyReply.Body(body, "text/event-stream") : FaultyReply.Body(body));
        using var host = Build(server);
        var skrzynka = new Skrzynka();
        using var usage = UsageScope.Begin();

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            RunAsync(host.GetRequiredService<IZiarno>().Chat(), new ChatOptions { Tools = [skrzynka.Tool()] }, streaming));

        Assert.Equal(LlmErrorKind.ServerError, error.Kind);
        Assert.Equal(0, skrzynka.Calls);
        Assert.True(Assert.Single(usage.Records, r => r.Operation == "abandoned").OutputTokens > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Own_loop_of_the_application_gets_the_call_from_a_refused_turn_only_as_information(bool streaming)
    {
        await using var server = new FaultyProvider(Call(streaming, refused: true), Text(streaming));
        using var host = Build(server);
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{"litera":{"type":"string"}},"required":["litera"]}""");
        var options = new ChatOptions { Tools = [AIFunctionFactory.CreateDeclaration("otworz_skrzynke", "Otwiera skrzynkę.", schema.RootElement.Clone())] };

        var response = await RunAsync(host.GetRequiredService<IZiarno>().Chat(), options, streaming);

        Assert.Single(server.Bodies);
        Assert.Equal(ChatFinishReason.ContentFilter, response.FinishReason);
        var call = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
        Assert.True(call.InformationalOnly);
        Assert.Empty(response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
    }
}

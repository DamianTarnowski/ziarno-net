using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Google;
using Ziarno.Testing;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>Exercise the actual tool loop with the recorded Gemini call to otworz_skrzynke(litera: "B").</summary>
public sealed class ToolHistoryReplayTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FaultyReply Recording(string name) =>
        FaultyReply.FromFile(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static ServiceProvider Host(FaultyProvider provider)
    {
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Providers["gemini"] = new() { Type = GoogleProvider.GeminiApiType, ApiKey = "fixture", Endpoint = provider.Url + "v1beta", TimeoutSeconds = 30 };
            o.Models["flash"] = new() { Provider = "gemini", Model = "gemini-3.6-flash", Reasoning = "low" };
            o.Tasks["default"] = new() { Model = "flash", MaxRetries = 0 };
        }).AddGoogle();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false, "valid")]
    [InlineData(false, "wrong-name")]
    [InlineData(false, "wrong-type")]
    [InlineData(true, "valid")]
    [InlineData(true, "wrong-name")]
    [InlineData(true, "wrong-type")]
    [InlineData(true, "converter")]
    [InlineData(false, "converter")]
    [InlineData(true, "started-failure")]
    [InlineData(false, "started-failure")]
    public async Task Required_tool_stays_required_until_it_runs(bool streaming, string input)
    {
        await using var server = new FaultyProvider(Recording(streaming ? "gemini-function-call.sse" : "gemini-function-call.json"),
            Recording(streaming ? "gemini-text-after-tools.sse" : "gemini-text-after-limit.json"));
        await using var host = Host(server);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var runs = 0;
        const string name = "otworz_skrzynke";
        var validArguments = input is "valid" or "converter" or "started-failure";
        var serializer = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
            Converters = { new BoxNumber() },
        };
        var tool = input switch
        {
            "converter" => AIFunctionFactory.Create((int litera) => { runs++; return litera; }, name, serializerOptions: serializer),
            "valid" or "started-failure" => AIFunctionFactory.Create((string litera) =>
            {
                runs++;
                return input == "started-failure" ? throw new JsonException("Application error.") : litera;
            }, name),
            "wrong-name" => AIFunctionFactory.Create((string boxId) => { runs++; return boxId; }, name),
            _ => AIFunctionFactory.Create((int litera) => { runs++; return litera; }, name),
        };
        var options = new ChatOptions { Tools = [tool], ToolMode = ChatToolMode.RequireSpecific(name) };

        if (streaming)
            await chat.GetStreamingResponseAsync("Open box B.", options, Ct).ToChatResponseAsync(Ct);
        else
            await chat.GetResponseAsync("Open box B.", options, Ct);

        Assert.Equal(validArguments ? 1 : 0, runs);
        var requests = server.Bodies;
        Assert.Equal(2, requests.Count);
        Assert.True(Required(requests[0]));
        Assert.Equal(!validArguments, Required(requests[1]));

        static bool Required(string body) =>
            (string?)JsonNode.Parse(body)!["toolConfig"]?["functionCallingConfig"]?["allowedFunctionNames"]?[0] == name;
    }

    private sealed class BoxNumber : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && reader.GetString() == "B" ? 2 : reader.GetInt32();

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
    }

    [Fact]
    public async Task Rejection_before_the_next_response_is_not_a_click_on_a_closed_request()
    {
        await using var server = new FaultyProvider(Recording("gemini-function-call.json"), Recording("gemini-text-after-limit.json"));
        await using var host = Host(server);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var runs = 0;
        var tool = AIFunctionFactory.Create((string litera) => { runs++; return litera; }, "otworz_skrzynke");
        var options = new ChatOptions { Tools = [new ApprovalRequiredAIFunction(tool)] };
        List<ChatMessage> history = [new(ChatRole.User, "Open box B.")];
        var turn = await chat.GetResponseAsync(history, options, Ct);
        var approval = Assert.Single(turn.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
        history.AddRange(turn.Messages);
        history.Add(new(ChatRole.User, [approval.CreateResponse(true)]));
        history.Add(new(ChatRole.User, [approval.CreateResponse(false)]));

        await chat.GetResponseAsync(history, options, Ct);

        Assert.Equal(0, runs);
        var contents = JsonNode.Parse(server.Bodies[^1])!["contents"]!.AsArray();
        Assert.DoesNotContain(contents.SelectMany(message => message!["parts"]!.AsArray()), part =>
            (string?)part!["text"] == ToolLoopChatClient.ClosedRequestNotice);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_late_answer_to_a_closed_request_only_adds_a_notice(bool? first, bool late)
    {
        await using var server = new FaultyProvider(Recording("gemini-function-call.json"), Recording("gemini-text-after-limit.json"));
        await using var host = Host(server);
        var chat = host.GetRequiredService<IZiarno>().Chat();
        var runs = 0;
        var tool = AIFunctionFactory.Create((string litera) => { runs++; return litera; }, "otworz_skrzynke");
        var options = new ChatOptions { Tools = [new ApprovalRequiredAIFunction(tool)] };
        List<ChatMessage> history = [new(ChatRole.User, "Open box B.")];
        var turn = await chat.GetResponseAsync(history, options, Ct);
        var approval = Assert.Single(turn.Messages.SelectMany(m => m.Contents).OfType<ToolApprovalRequestContent>());
        history.AddRange(turn.Messages);
        history.Add(new(ChatRole.User, [first is { } answer ? approval.CreateResponse(answer) : new TextContent("Which box?")]));
        history.AddRange((await chat.GetResponseAsync(history, options, Ct)).Messages);
        var previous = runs;

        history.Add(new(ChatRole.User, [approval.CreateResponse(late)]));
        history.AddRange((await chat.GetResponseAsync(history, options, Ct)).Messages);

        Assert.Equal(first == true ? 1 : 0, previous);
        Assert.Equal(previous, runs);
        var contents = JsonNode.Parse(server.Bodies[^1])!["contents"]!.AsArray();
        Assert.Equal("user", (string?)contents[^1]!["role"]);
        Assert.Contains("already closed", (string?)contents[^1]!["parts"]![0]!["text"], StringComparison.Ordinal);

        history.Add(new(ChatRole.User, "Thanks."));
        await chat.GetResponseAsync(history, options, Ct);
        var next = JsonNode.Parse(server.Bodies[^1])!["contents"]!.AsArray();
        Assert.True(next.Count >= contents.Count);
        for (var i = 0; i < contents.Count; i++) Assert.True(JsonNode.DeepEquals(contents[i], next[i]));
        Assert.Equal(previous, runs);
    }
}

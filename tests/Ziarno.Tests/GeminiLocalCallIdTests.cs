using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Google;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// Local Gemini call identifiers: when a response has no <c>functionCall.id</c>, Ziarno assigns an identifier that is unique within the
/// response and between responses. With a fixed <c>ziarno-call-1</c> for every turn and user, everything keyed by CallId (widget
/// envelopes, UI) would mix up calls. Replaying a turn still does not send these identifiers to Gemini, and <c>functionResponse</c> is
/// matched by name and order.
/// </summary>
public sealed class GeminiLocalCallIdTests
{
    private const string Model = "gemini-3.8-flash";

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    // A Vertex recording with a call identifier; without the "id" field it is like Gemini responses without identifiers, for which Ziarno
    // assigns its own (the other fields, including the thought signature, do not change).
    private static string WithoutCallIds(string recorded)
    {
        var node = JsonNode.Parse(recorded)!;
        foreach (var part in node["candidates"]![0]!["content"]!["parts"]!.AsArray())
        {
            (part?["functionCall"] as JsonObject)?.Remove("id");
        }

        return node.ToJsonString();
    }

    [Fact]
    public void Two_calls_without_an_id_in_different_turns_have_different_identifiers_and_replay_does_not_send_them()
    {
        var recorded = WithoutCallIds(Fixture("gemini-function-call.json"));
        using var first = JsonDocument.Parse(recorded);
        using var second = JsonDocument.Parse(recorded);

        var turn1 = GeminiParser.Parse(first.RootElement, "vertex", Model);
        var turn2 = GeminiParser.Parse(second.RootElement, "vertex", Model);
        var call1 = Assert.Single(turn1.Messages[0].Contents.OfType<FunctionCallContent>());
        var call2 = Assert.Single(turn2.Messages[0].Contents.OfType<FunctionCallContent>());

        // The same number within the response, but different identifiers.
        Assert.StartsWith(GeminiRequest.LocalCallPrefix, call1.CallId, StringComparison.Ordinal);
        Assert.StartsWith(GeminiRequest.LocalCallPrefix, call2.CallId, StringComparison.Ordinal);
        Assert.EndsWith("-1", call1.CallId, StringComparison.Ordinal);
        Assert.NotEqual(call1.CallId, call2.CallId);

        // Two turns in one history: functionResponse without an id and with the right name; model turns go back word for word with the signature.
        var contents = GeminiRequest.Build(
        [
            new ChatMessage(ChatRole.User, "Otwórz skrzynkę B."),
            .. turn1.Messages,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call1.CallId, "B otwarta.")]),
            new ChatMessage(ChatRole.User, "Jeszcze raz B."),
            .. turn2.Messages,
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call2.CallId, "B otwarta ponownie.")]),
        ], new ChatOptions { ModelId = Model }, "vertex")["contents"]!.AsArray();

        var recordedParts = JsonNode.Parse(recorded)!["candidates"]![0]!["content"]!["parts"];
        Assert.Equal(["user", "model", "user", "user", "model", "user"], contents.Select(c => c!["role"]!.GetValue<string>()));
        Assert.True(JsonNode.DeepEquals(recordedParts, contents[1]!["parts"]));
        Assert.True(JsonNode.DeepEquals(recordedParts, contents[4]!["parts"]));
        foreach (var index in new[] { 2, 5 })
        {
            var response = contents[index]!["parts"]![0]!["functionResponse"]!.AsObject();
            Assert.False(response.ContainsKey("id"));
            Assert.Equal("otworz_skrzynke", response["name"]!.GetValue<string>());
        }

        Assert.Equal("B otwarta ponownie.", contents[5]!["parts"]![0]!["functionResponse"]!["response"]!["output"]!.GetValue<string>());

        // History rebuilt without a saved turn (e.g. another model): a call without an id, a response without an id.
        var rebuilt = GeminiRequest.Build(
        [
            new ChatMessage(ChatRole.User, "x"),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(call2.CallId, "otworz_skrzynke")]),
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call2.CallId, "ok")]),
        ], new ChatOptions { ModelId = Model }, "vertex")["contents"]!.AsArray();
        Assert.False(rebuilt[1]!["parts"]![0]!["functionCall"]!.AsObject().ContainsKey("id"));
    }

    [Fact]
    public async Task Streams_without_an_id_give_different_identifiers_in_every_response()
    {
        var sse = string.Join("\n", Fixture("gemini-function-call.sse")
            .Split('\n')
            .Select(line => line.StartsWith("data: ", StringComparison.Ordinal) ? "data: " + WithoutStreamIds(line["data: ".Length..]) : line));

        var ids = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var state = new GeminiStreamState("vertex", Model);
            var updates = new List<ChatResponseUpdate>();
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sse));
            await foreach (var data in StreamReaders.ReadServerSentEventsAsync(stream, TimeSpan.FromSeconds(5), "vertex", Model, TestContext.Current.CancellationToken))
            {
                updates.AddRange(state.Apply(data));
            }

            updates.Add(state.Complete());
            ids.Add(Assert.Single(updates.ToChatResponse().Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).CallId);
        }

        Assert.All(ids, id => Assert.StartsWith(GeminiRequest.LocalCallPrefix, id, StringComparison.Ordinal));
        Assert.NotEqual(ids[0], ids[1]);
    }

    private static string WithoutStreamIds(string json)
    {
        var node = JsonNode.Parse(json);
        if (node?["candidates"]?[0]?["content"]?["parts"] is JsonArray parts)
        {
            foreach (var part in parts)
            {
                (part?["functionCall"] as JsonObject)?.Remove("id");
            }
        }

        return node?.ToJsonString() ?? json;
    }
}

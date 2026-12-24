using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.OpenAI;

namespace Ziarno.Tests;

/// <summary>
/// When the answer is JSON, the working commentary of GPT-6 (<c>phase: commentary</c>, a sentence such as "Let me check the regulations")
/// does not become part of the response text. Recordings of gpt-6-luna from December 2026.
/// </summary>
public sealed class JsonAnswerCommentaryTests
{
    private const string Model = "gpt-6-luna";

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static ChatResponse Stream(string sse)
    {
        var state = new ResponsesStreamState("openai", Model);
        return sse.Split('\n').Where(l => l.StartsWith("data: ", StringComparison.Ordinal)).SelectMany(l => state.Apply(l["data: ".Length..].Trim())).ToChatResponse();
    }

    private static void AssertJsonOnly(ChatResponse response)
    {
        var answer = JsonNode.Parse(response.Text)!.AsObject();
        Assert.False((bool)answer["znaleziono"]!);
        var commentary = response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>()
            .Where(c => c.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.MessagePhase) as string == "commentary").ToList();
        Assert.NotEmpty(commentary);
        Assert.DoesNotContain(commentary[0].Text.Trim(), response.Text, StringComparison.Ordinal);

        // The record used to replay the turn still has both messages.
        Assert.Contains("\"commentary\"", (string)response.Messages[^1].AdditionalProperties![ResponsesRequest.OutputKey]!, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_streaming_the_text_is_only_JSON()
    {
        using var document = JsonDocument.Parse(Fixture("responses-commentary-json.json"));
        AssertJsonOnly(ResponsesParser.Parse(document.RootElement, "openai", Model));
    }

    [Fact]
    public void In_a_stream_the_text_is_only_JSON() => AssertJsonOnly(Stream(Fixture("responses-commentary-json.sse")));

    /// <summary>The same recording with a text format: the commentary stays in the text and is marked with its phase.</summary>
    [Fact]
    public void Plain_text_does_not_change()
    {
        var root = JsonNode.Parse(Fixture("responses-commentary-json.json"))!;
        root["text"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "text" } };
        using var document = JsonDocument.Parse(Encoding.UTF8.GetBytes(root.ToJsonString()));
        var contents = ResponsesParser.Parse(document.RootElement, "openai", Model).Messages[0].Contents.OfType<TextContent>().ToList();
        Assert.Equal(["commentary", "final_answer"], contents.Select(c => c.GetMessagePhase()));
    }

    private static ChatResponse Recorded(bool stream, string? binding = null)
    {
        if (stream)
        {
            return Stream(Fixture("responses-commentary-json.sse"));
        }

        using var document = JsonDocument.Parse(Fixture("responses-commentary-json.json"));
        return ResponsesParser.Parse(document.RootElement, "openai", Model, binding);
    }

    /// <summary>Commentary outside the text must not invalidate the turn record, because the encrypted reasoning would be lost.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Turn_record_with_commentary_returns_to_the_provider_in_full(bool stream)
    {
        var message = Recorded(stream).Messages[^1];
        var saved = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(message, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        foreach (var turn in new[] { message, saved })
        {
            var input = ResponsesRequest.BuildInput([turn], Model, "openai");
            Assert.Equal(["reasoning", "message", "message"], input.Select(i => (string?)i!["type"]));
            Assert.False(string.IsNullOrEmpty((string?)input[0]!["encrypted_content"]));
            Assert.Equal("commentary", (string?)input[1]!["phase"]);
        }
    }

    [Fact]
    public void Pinned_route_accepts_a_turn_with_commentary() =>
        Assert.Equal(3, ResponsesRequest.BuildInput([Recorded(stream: false, "b1").Messages[0]], Model, "openai", "b1").Count);

    /// <summary>Redacting the commentary or the answer in the history still invalidates the record; otherwise the removed content would come back.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Changed_content_still_invalidates_the_record(bool commentary)
    {
        var message = Recorded(stream: false).Messages[0];
        if (commentary)
        {
            message.Contents.OfType<TextReasoningContent>().Single(c => c.Text.Length > 0).Text = "[removed]";
        }
        else
        {
            message.Contents.OfType<TextContent>().Single().Text = "{}";
        }

        var item = Assert.Single(ResponsesRequest.BuildInput([message], Model, "openai"))!;
        Assert.Null(item["encrypted_content"]);
        Assert.Equal("assistant", (string?)item["role"]);
    }
}

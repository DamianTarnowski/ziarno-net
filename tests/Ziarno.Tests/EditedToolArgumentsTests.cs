using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.Google;
using Ziarno.OpenAI;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>
/// A provider's turn record is replayed only while the visible tool call still has the recorded name, arguments and id. After the application edits
/// one of them (redaction, correction), the provider must get the edited call and not the old record.
/// </summary>
public sealed class EditedToolArgumentsTests
{
    private static readonly AnthropicSettings Anthropic = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "key", "2026-10-21",
        PromptCaching: false, RefusalFallback: false, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    /// <summary>The recorded assistant turn: a call of <c>otworz_skrzynke</c> with <c>litera</c> = B, and the record of the provider.</summary>
    private static ChatMessage Recorded(string provider)
    {
        var file = provider switch { "openai" => "responses-reasoning-function-call.json", "google" => "gemini-function-call.json", _ => "anthropic-thinking-tool.json" };
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)));
        var response = provider switch
        {
            "openai" => ResponsesParser.Parse(document.RootElement, ResponsesRequestTests.Settings.ProviderName, "gpt-6.1-sol-eu"),
            "google" => GeminiParser.Parse(document.RootElement, "vertex", "gemini-3.8-flash"),
            _ => AnthropicChatClient.BuildResponse([AnthropicSegment.FromJson(document.RootElement)], "anthropic", "claude-haiku-5-5"),
        };
        return Assert.Single(response.Messages);
    }

    private static string Request(string provider, ChatMessage turn)
    {
        var call = turn.Contents.OfType<FunctionCallContent>().Single();
        List<ChatMessage> history = [new(ChatRole.User, "Open box B."), turn, new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "Opened.")])];
        JsonObject body = provider switch
        {
            "openai" => ResponsesRequest.Build(history, new() { ModelId = "gpt-6.1-sol-eu" }, ResponsesRequestTests.Settings, stream: false),
            "google" => GeminiRequest.Build(history, new() { ModelId = "gemini-3.8-flash" }, "vertex"),
            _ => AnthropicRequest.Build(history, new() { ModelId = "claude-haiku-5-5" }, Anthropic, stream: false, useFallback: false),
        };
        return body.ToJsonString();
    }

    /// <summary>A fragment that only the replayed record has: encrypted reasoning or a thought signature.</summary>
    private static string Marker(string provider) => provider switch { "openai" => "encrypted_content\":\"gAAAA", "google" => "thoughtSignature\":\"AY89", _ => "signature\":\"CAQS" };

    [Theory, InlineData("openai"), InlineData("google"), InlineData("anthropic")]
    public void Unchanged_call_is_replayed_from_the_record_also_after_history_serialization(string provider)
    {
        var turn = Recorded(provider);
        var restored = JsonSerializer.Deserialize<ChatMessage>(JsonSerializer.Serialize(turn, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;

        Assert.Contains(Marker(provider), Request(provider, turn), StringComparison.Ordinal);
        Assert.Contains(Marker(provider), Request(provider, restored), StringComparison.Ordinal);
    }

    [Theory, InlineData("openai"), InlineData("google"), InlineData("anthropic")]
    public void Edited_arguments_replace_the_record(string provider)
    {
        var turn = Recorded(provider);
        turn.Contents.OfType<FunctionCallContent>().Single().Arguments = new Dictionary<string, object?> { ["litera"] = "REDACTED" };

        var request = Request(provider, turn);

        Assert.Contains("REDACTED", request, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker(provider), request, StringComparison.Ordinal);
    }

    [Theory, InlineData("openai"), InlineData("google"), InlineData("anthropic")]
    public void Removed_arguments_do_not_come_back_from_the_record(string provider)
    {
        var turn = Recorded(provider);
        turn.Contents.OfType<FunctionCallContent>().Single().Arguments = null;

        Assert.DoesNotContain(Marker(provider), Request(provider, turn), StringComparison.Ordinal);
    }

    [Theory, InlineData("openai"), InlineData("google"), InlineData("anthropic")]
    public void Edited_name_replaces_the_record(string provider)
    {
        var turn = Recorded(provider);
        Replace(turn, c => new FunctionCallContent(c.CallId, "nothing_was_opened", c.Arguments));

        var request = Request(provider, turn);

        Assert.Contains("nothing_was_opened", request, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker(provider), request, StringComparison.Ordinal);
    }

    [Theory, InlineData("openai"), InlineData("google"), InlineData("anthropic")]
    public void Edited_id_of_the_provider_replaces_the_record(string provider)
    {
        var turn = Recorded(provider);
        Replace(turn, c => new FunctionCallContent("call_other", c.Name, c.Arguments));

        var request = Request(provider, turn);

        Assert.Contains("call_other", request, StringComparison.Ordinal);
        Assert.DoesNotContain(Marker(provider), request, StringComparison.Ordinal);
    }

    private static void Replace(ChatMessage turn, Func<FunctionCallContent, FunctionCallContent> edit)
    {
        var index = turn.Contents.ToList().FindIndex(c => c is FunctionCallContent);
        var original = (FunctionCallContent)turn.Contents[index];
        var edited = edit(original);
        edited.AdditionalProperties = original.AdditionalProperties;
        turn.Contents[index] = edited;
    }

    [Fact]
    public void Comparison_ignores_the_notation_and_accepts_an_unreadable_call()
    {
        static FunctionCallContent Call(params (string Name, object? Value)[] arguments) => new("c1", "f", arguments.ToDictionary(a => a.Name, a => a.Value));

        Assert.True(ZiarnoJson.SameArguments("""{ "b": 2.0, "a": "x" }""", Call(("a", "x"), ("b", 2))));
        Assert.True(ZiarnoJson.SameArguments(null, new FunctionCallContent("c1", "f")));
        Assert.True(ZiarnoJson.SameArguments("""{"a":""", ZiarnoJson.CreateFunctionCall("c1", "f", """{"a":""")));
        Assert.False(ZiarnoJson.SameArguments("""{"a":""", Call(("a", "x"))));
        Assert.False(ZiarnoJson.SameArguments("""{"a":"x"}""", Call(("a", "x"), ("b", null))));
    }
}

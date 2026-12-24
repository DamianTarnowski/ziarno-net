using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Ziarno.Anthropic;
using Ziarno.Testing;

namespace Ziarno.Tests;

/// <summary>
/// Tools added during a conversation in a request to Claude: new ones stand at the end with <c>defer_loading</c> and enter through a
/// <c>tool_addition</c> message after the question of their turn, so the beginning of the request stays the same. The records next to the
/// questions (<see cref="ZiarnoKeys.ToolSet"/>) are written here by hand; in an application the tool preselection writes them.
/// </summary>
public sealed class AnthropicToolChangesTests
{
    private const string Model = "claude-haiku-5-5";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "key", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static AITool Tool(string name) => AIFunctionFactory.CreateDeclaration(
        name, $"Description of {name}.", JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]}""").RootElement.Clone());

    private static ChatOptions Options(params string[] tools) => new()
    {
        ModelId = Model,
        Tools = [.. tools.Select(Tool)],
        AdditionalProperties = new() { [ZiarnoKeys.ToolSet] = true },
    };

    /// <summary>A user question, with the names of the tools that were added in its turn.</summary>
    private static ChatMessage Question(string text, params string[] added)
    {
        var message = new ChatMessage(ChatRole.User, text);
        if (added.Length > 0)
        {
            message.AdditionalProperties = new() { [ZiarnoKeys.ToolSet] = JsonSerializer.Serialize(added) };
        }

        return message;
    }

    private static JsonObject Build(List<ChatMessage> history, ChatOptions options) =>
        AnthropicRequest.Build(history, options, Settings, stream: false, useFallback: false);

    private static IEnumerable<string> Roles(JsonObject body) => body["messages"]!.AsArray().Select(m => (string)m!["role"]!);

    /// <summary>An answer that was only an unfinished search cannot be sent back; the entry of the tools must not end up between two questions.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Tools_stay_behind_the_question_when_the_answer_between_two_questions_goes_away(bool addedBefore)
    {
        var segment = AnthropicSegment.FromJson(JsonSerializer.SerializeToElement(JsonNode.Parse("""
            {"type":"message","role":"assistant","model":"m","stop_reason":"pause_turn","usage":{"input_tokens":1,"output_tokens":1},
             "content":[{"type":"text","text":"\n"},{"type":"server_tool_use","id":"srvtoolu_1","name":"web_search","input":{"query":"x"}}]}
            """)));
        var paused = AnthropicChatClient.BuildResponse([segment], "anthropic", Model).Messages[0];
        List<ChatMessage> history =
        [
            Question("First.", "n2"), new(ChatRole.Assistant, "A."), addedBefore ? Question("Second.", "n1") : Question("Second."), paused,
            addedBefore ? Question("Third.") : Question("Third.", "n1"), new(ChatRole.Assistant, "C."), Question("Fourth."),
        ];

        var body = Build(history, Options("n2", "n1"));

        Assert.Equal(["user", "assistant", "user", "system", "assistant", "user"], Roles(body));
        Assert.Equal(["Second.", "Third."], body["messages"]![2]!["content"]!.AsArray().Select(b => (string)b!["text"]!));
    }

    [Fact]
    public void New_tools_come_after_the_question_and_the_beginning_of_the_request_stays()
    {
        List<ChatMessage> history = [Question("First.", "n2", "n5")];
        var first = Build(history, Options("n2", "n5"));
        Assert.DoesNotContain("defer_loading", first.ToJsonString(), StringComparison.Ordinal);
        Assert.Single(first["messages"]!.AsArray());

        history.AddRange([new(ChatRole.Assistant, "A."), Question("Second.", "n1")]);
        var second = Build(history, Options("n2", "n5", "n1"));
        Assert.Equal(["user", "assistant", "user", "system"], Roles(second));
        Assert.Equal("""[{"type":"tool_addition","tool":{"type":"tool_reference","name":"n1"}}]""", second["messages"]![3]!["content"]!.ToJsonString());
        Assert.Equal(["n1"], second["tools"]!.AsArray().Where(ToolChanges.IsDeferred).Select(t => (string)t!["name"]!));
        Assert.Equal(first["tools"]!.AsArray().Select(t => t!.ToJsonString()), second["tools"]!.AsArray().Take(2).Select(t => t!.ToJsonString()));
        Assert.Equal(AnthropicThinkingBinding.Fingerprint(first), AnthropicThinkingBinding.Fingerprint(second));

        // The third turn adds nothing, and the entry from the second one stays in the same place.
        history.AddRange([new(ChatRole.Assistant, "B."), Question("Third.")]);
        var third = Build(history, Options("n2", "n5", "n1"));
        Assert.Equal(["user", "assistant", "user", "system", "assistant", "user"], Roles(third));
        Assert.True(JsonNode.DeepEquals(second["tools"], third["tools"]));
    }

    [Fact]
    public void Older_Claude_and_a_request_without_the_flag_get_an_ordinary_list()
    {
        List<ChatMessage> history = [Question("First.", "n2"), new(ChatRole.Assistant, "A."), Question("Second.", "n1")];

        var older = Options("n2", "n1");
        older.ModelId = "claude-sonnet-4-6";
        Assert.DoesNotContain("tool_addition", Build(history, older).ToJsonString(), StringComparison.Ordinal);

        // The same history in a task without tool preselection: the record next to the question changes nothing.
        var plain = Options("n2", "n1");
        plain.AdditionalProperties = null;
        var body = Build(history, plain).ToJsonString();
        Assert.DoesNotContain("tool_addition", body, StringComparison.Ordinal);
        Assert.DoesNotContain("defer_loading", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Tool_withdrawn_from_the_catalog_is_not_referenced()
    {
        List<ChatMessage> history = [Question("First.", "n2"), new(ChatRole.Assistant, "A."), Question("Second.", "gone", "n1")];

        var body = Build(history, Options("n2", "n1"));

        Assert.Equal("""[{"type":"tool_addition","tool":{"type":"tool_reference","name":"n1"}}]""", body["messages"]![3]!["content"]!.ToJsonString());
    }

    [Fact]
    public void Later_tool_does_not_take_strict_away_from_earlier_ones()
    {
        var options = Options("n5", "n6", "n1");
        options.AdditionalProperties![ZiarnoKeys.StrictTools] = true;
        options.AdditionalProperties[ZiarnoKeys.MaxStrictTools] = 2;
        options.AdditionalProperties[ZiarnoKeys.StrictToolPriority] = "n1";

        var body = Build([Question("First.", "n5", "n6"), new(ChatRole.Assistant, "A."), Question("Second.", "n1")], options);

        Assert.Equal(["n5", "n6"], body["tools"]!.AsArray().Where(t => (bool?)t!["strict"] == true).Select(t => (string)t!["name"]!));
    }

    [Fact]
    public void Empty_messages_do_not_move_the_tool_entry()
    {
        // The response was interrupted before anything was produced: two questions stand next to each other and the system entry is only at the end.
        var body = Build(
            [Question("First.", "n5"), new(ChatRole.Assistant, "A."), Question("Second.", "n1"), new(ChatRole.Assistant, ""), Question("Third.")],
            Options("n5", "n1"));

        Assert.Equal(["user", "assistant", "user", "system"], Roles(body));
    }

    [Fact]
    public void Conversation_cache_marker_stays_on_the_history_before_the_current_question()
    {
        List<ChatMessage> history = [Question("First.", "n5"), new(ChatRole.Assistant, "A."), Question("Second.", "n1")];

        var body = Build(history, Options("n5", "n1").WithConversationPrefixCaching());

        Assert.NotNull(body["messages"]![1]!["content"]![0]!["cache_control"]);
        Assert.Null(body["messages"]![2]!["content"]![0]!["cache_control"]);
    }

    [Fact]
    public async Task Beta_header_only_on_a_request_with_deferred_tools()
    {
        var reply = FaultyReply.Body(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anthropic-fable-5-2.json"), Ct));
        await using var server = new FaultyProvider(reply, reply);
        var services = new ServiceCollection();
        services.AddZiarno(o =>
        {
            o.Retry.MaxRetries = 0;
            o.Providers["anthropic"] = new() { Type = AnthropicProvider.Type, Endpoint = server.Url, ApiKey = "offline-fixture", TimeoutSeconds = 10 };
            o.Models["claude"] = new() { Provider = "anthropic", Model = Model };
            o.Tasks["default"] = new() { Model = "claude" };
        }).AddAnthropic();
        await using var host = services.BuildServiceProvider();
        var chat = host.GetRequiredService<IZiarno>().Chat();
        List<ChatMessage> history = [Question("First.", "n5")];

        await chat.GetResponseAsync(history, Options("n5"), Ct);
        history.AddRange([new(ChatRole.Assistant, "A."), Question("Second.", "n1")]);
        await chat.GetResponseAsync(history, Options("n5", "n1"), Ct);

        Assert.DoesNotContain(ToolChanges.Beta, Beta(server.Requests[0]), StringComparison.Ordinal);
        Assert.Contains(ToolChanges.Beta, Beta(server.Requests[1]), StringComparison.Ordinal);

        static string Beta(FaultyRequest request) => request.Headers.TryGetValue("anthropic-beta", out var value) ? value : "";
    }
}

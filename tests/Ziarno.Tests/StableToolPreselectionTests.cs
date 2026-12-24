using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Anthropic;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// A tool set that only grows during a conversation (<c>Tools:StablePreselection</c>): the order and the record at the question, the replay after
/// serialization, and the Claude request with added tools. No model is called.
/// </summary>
public sealed class StableToolPreselectionTests
{
    private static readonly AnthropicSettings Settings = new(
        "anthropic", new Uri("https://api.anthropic.com/"), "test-key", "2026-10-21",
        PromptCaching: true, RefusalFallback: true, StrictTools: true, WebSearchMaxUses: 5, MaxPauseContinuations: 5,
        TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AIFunctionDeclaration Tool(string name) => AIFunctionFactory.CreateDeclaration(
        name, $"Description of {name}.", JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]}""").RootElement.Clone());

    private sealed class Selector(params string[]?[] turns) : IToolSelector
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyCollection<string>> SelectAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<AITool> tools, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyCollection<string>>(turns[Calls++] ?? throw new InvalidOperationException("selector failure"));
    }

    private static ToolPreselectionChatClient Layer(IToolSelector selector) =>
        new(new EmptyChatClient(), selector, preselectAbove: 3) { Stable = true };

    private static ChatOptions Options(string model = "claude-haiku-5-5") =>
        new() { ModelId = model, Tools = [.. Enumerable.Range(0, 8).Select(i => (AITool)Tool($"n{i}")), new HostedWebSearchTool()] };

    private static string[] Names(ChatOptions? options) => [.. options!.Tools!.Select(t => t.Name)];

    [Fact]
    public async Task Next_turn_adds_tools_at_the_end_also_after_the_conversation_is_stored()
    {
        var web = new HostedWebSearchTool().Name;
        var layer = Layer(new Selector(["n5", "n2"], ["n1", "n5"]));
        List<ChatMessage> history = [new(ChatRole.User, "First question.")];
        Assert.Equal([web, "n2", "n5"], Names(await layer.NarrowAsync(history, Options(), Ct)));

        history.Add(new(ChatRole.Assistant, "Answer."));
        history = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        history.Add(new(ChatRole.User, "Second question."));
        Assert.Equal([web, "n2", "n5", "n1"], Names(await layer.NarrowAsync(history, Options(), Ct)));

        // The same turn restored again (for example after a tool approval): the choice is stored with the question, so the selector is not called a third time.
        var restored = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        Assert.Equal([web, "n2", "n5", "n1"], Names(await layer.NarrowAsync(restored, Options(), Ct)));
    }

    [Fact]
    public async Task Selector_failure_adds_the_rest_of_the_catalog_and_keeps_the_beginning()
    {
        var layer = Layer(new Selector(["n5"], null, ["n0"]));
        List<ChatMessage> history = [new(ChatRole.User, "First.")];
        await layer.NarrowAsync(history, Options(), Ct);
        history.AddRange([new(ChatRole.Assistant, "A."), new(ChatRole.User, "Second.")]);
        var second = Names(await layer.NarrowAsync(history, Options(), Ct));
        Assert.Equal(9, second.Length);
        Assert.Equal("n5", second[1]);

        history.AddRange([new(ChatRole.Assistant, "B."), new(ChatRole.User, "Third.")]);
        Assert.Equal(second, Names(await layer.NarrowAsync(history, Options(), Ct)));
    }

    [Fact]
    public async Task Claude_gets_new_tools_after_the_question_and_the_beginning_of_the_request_stays()
    {
        var layer = Layer(new Selector(["n5", "n2"], ["n1"], ["n2"]));
        List<ChatMessage> history = [new(ChatRole.User, "First.")];
        var first = AnthropicRequest.Build(history, await layer.NarrowAsync(history, Options(), Ct), Settings, stream: false, useFallback: false);
        Assert.DoesNotContain("defer_loading", first.ToJsonString(), StringComparison.Ordinal);
        Assert.Single(first["messages"]!.AsArray());

        history.AddRange([new(ChatRole.Assistant, "A."), new(ChatRole.User, "Second.")]);
        var second = AnthropicRequest.Build(history, await layer.NarrowAsync(history, Options(), Ct), Settings, stream: false, useFallback: false);
        Assert.Equal(["user", "assistant", "user", "system"], second["messages"]!.AsArray().Select(m => (string)m!["role"]!));
        Assert.Equal("""[{"type":"tool_addition","tool":{"type":"tool_reference","name":"n1"}}]""", second["messages"]![3]!["content"]!.ToJsonString());
        Assert.Equal(["n1"], second["tools"]!.AsArray().Where(t => ToolChanges.IsDeferred(t)).Select(t => (string)t!["name"]!));
        Assert.Equal(first["tools"]!.AsArray().Select(t => t!.ToJsonString()), second["tools"]!.AsArray().Take(3).Select(t => t!.ToJsonString()));
        Assert.Equal(AnthropicThinkingBinding.Fingerprint(first), AnthropicThinkingBinding.Fingerprint(second));

        // The third turn adds nothing, and the entry of the second one stays in the same place.
        history.AddRange([new(ChatRole.Assistant, "B."), new(ChatRole.User, "Third.")]);
        var third = AnthropicRequest.Build(history, await layer.NarrowAsync(history, Options(), Ct), Settings, stream: false, useFallback: false);
        Assert.Equal(["user", "assistant", "user", "system", "assistant", "user"], third["messages"]!.AsArray().Select(m => (string)m!["role"]!));
        Assert.True(JsonNode.DeepEquals(second["tools"], third["tools"]));
    }

    [Fact]
    public async Task Older_Claude_and_a_task_without_the_option_get_no_tool_messages()
    {
        var layer = Layer(new Selector(["n5"], ["n1"]));
        List<ChatMessage> history = [new(ChatRole.User, "First.")];
        await layer.NarrowAsync(history, Options(), Ct);
        history.AddRange([new(ChatRole.Assistant, "A."), new(ChatRole.User, "Second.")]);
        var options = await layer.NarrowAsync(history, Options("claude-sonnet-4-6"), Ct);
        Assert.DoesNotContain("tool_addition", AnthropicRequest.Build(history, options, Settings, false, false).ToJsonString(), StringComparison.Ordinal);

        // The same history in a task without preselection: the record at the question changes nothing.
        Assert.DoesNotContain("tool_addition", AnthropicRequest.Build(history, Options(), Settings, false, false).ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_later_tool_does_not_take_strict_from_earlier_ones()
    {
        var layer = Layer(new Selector(["n5", "n6"], ["n1"]));
        var options = Options();
        options.AdditionalProperties = new() { [ZiarnoKeys.StrictTools] = true, [ZiarnoKeys.MaxStrictTools] = 2, [ZiarnoKeys.StrictToolPriority] = "n1" };
        List<ChatMessage> history = [new(ChatRole.User, "First.")];
        await layer.NarrowAsync(history, options, Ct);
        history.AddRange([new(ChatRole.Assistant, "A."), new(ChatRole.User, "Second.")]);
        var body = AnthropicRequest.Build(history, await layer.NarrowAsync(history, options, Ct), Settings, false, false);
        Assert.Equal(["n5", "n6"], body["tools"]!.AsArray().Where(t => (bool?)t!["strict"] == true).Select(t => (string)t!["name"]!));
    }

    [Fact]
    public async Task A_turn_without_new_tools_does_not_select_again_after_a_restore()
    {
        var selector = new Selector(["n5"], ["n5"], ["n5", "n7"]);
        var layer = Layer(selector);
        List<ChatMessage> history = [new(ChatRole.User, "First.")];
        await layer.NarrowAsync(history, Options(), Ct);
        history.AddRange([new(ChatRole.Assistant, "A."), new(ChatRole.User, "Second.")]);
        var second = Names(await layer.NarrowAsync(history, Options(), Ct));

        var restored = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        Assert.Equal(second, Names(await layer.NarrowAsync(restored, Options(), Ct)));
        Assert.Equal(2, selector.Calls);
    }

    [Fact]
    public async Task A_forced_tool_call_without_a_selection_stores_the_full_catalog()
    {
        var layer = Layer(new Selector([], ["n1"]));
        var forced = Options();
        forced.ToolMode = ChatToolMode.RequireAny;
        List<ChatMessage> history = [new(ChatRole.User, "First.")];
        var first = Names(await layer.NarrowAsync(history, forced, Ct));
        history.AddRange([new(ChatRole.Assistant, "A."), new(ChatRole.User, "Second.")]);
        Assert.Equal(9, first.Length);
        Assert.Equal(first, Names(await layer.NarrowAsync(history, Options(), Ct)));
    }

    [Fact]
    public async Task Empty_messages_do_not_move_the_tool_entry()
    {
        var layer = Layer(new Selector(["n5"], ["n1"], ["n1"]));
        List<ChatMessage> history = [new(ChatRole.User, "First.")];
        await layer.NarrowAsync(history, Options(), Ct);
        history.AddRange([new(ChatRole.Assistant, "A."), new(ChatRole.User, "Second.")]);
        await layer.NarrowAsync(history, Options(), Ct);

        // An answer interrupted before it produced anything: two questions stand next to each other, and the system entry only at the end.
        history.AddRange([new(ChatRole.Assistant, ""), new(ChatRole.User, "Third.")]);
        var body = AnthropicRequest.Build(history, await layer.NarrowAsync(history, Options(), Ct), Settings, stream: false, useFallback: false);
        Assert.Equal(["user", "assistant", "user", "system"], body["messages"]!.AsArray().Select(m => (string)m!["role"]!));
    }

    private sealed class EmptyChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

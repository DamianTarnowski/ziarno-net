using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Testing;
using Ziarno.Tools;
using static Ziarno.Tests.ScriptedRounds;

#pragma warning disable ZIARNO009, ZIARNO010, ZIARNO011

namespace Ziarno.Tests;

/// <summary>Nothing that needs an approval runs without one, and one approval runs one call.</summary>
public sealed class ApprovalRulesTests
{
    private readonly List<string> _ran = [];

    private AIFunction Tool(string name) => AIFunctionFactory.Create((string? id = null) =>
    {
        lock (_ran)
        {
            _ran.Add(name + id);
        }

        return "done";
    }, name);

    private ChatOptions Approvable(string name) => new() { Tools = [new ApprovalRequiredAIFunction(Tool(name)), Tool("find")] };

    private static AIContent[] Text() => [new TextContent("Answer.")];

    private static IEnumerable<T> Contents<T>(ChatResponse response) => response.Messages.SelectMany(m => m.Contents).OfType<T>();

    [Theory]
    [InlineData(false, ToolErrorMode.Model)]
    [InlineData(true, ToolErrorMode.Model)]
    [InlineData(false, ToolErrorMode.Fail)]
    [InlineData(true, ToolErrorMode.Fail)]
    public async Task Write_from_a_group_loaded_in_this_turn_asks_for_an_approval(bool streaming, ToolErrorMode errors)
    {
        var session = new OnDemandToolCatalog([new ToolGroup("reading", "Reads", ["find"]), new ToolGroup("changes", "Closes tickets", ["close"])],
            new OnDemandToolOptions { InitialGroups = ["reading"] }).CreateSession([Tool("find"), new ApprovalRequiredAIFunction(Tool("close"))]);
        var rounds = new ScriptedRounds(() => [Call("load_tool_group", "c1", ("group", "changes"))], () => [Call("close", "c2", ("id", "7"))], Text);

        List<ChatMessage> history = [new(ChatRole.User, "Close ticket 7.")];
        var turn = await RunAsync(rounds.Loop(errors), session.Apply(), streaming, history);

        Assert.Empty(_ran);
        var request = Assert.Single(Contents<ToolApprovalRequestContent>(turn));
        Assert.Equal(2, rounds.Calls);

        history.AddRange(turn.Messages);
        history.Add(new(ChatRole.User, [request.CreateResponse(true)]));
        await RunAsync(new ScriptedRounds(Text).Loop(errors), session.Apply(), streaming, history);
        Assert.Equal(["close7"], _ran);
    }

    [Theory]
    [InlineData("yes yes", 1, false)]
    [InlineData("yes yes", 1, true)]
    [InlineData("yes no", 0, false)]
    [InlineData("no yes", 0, true)]
    [InlineData("yes|yes", 1, false)]
    [InlineData("yes|no", 0, true)]
    public async Task Repeated_answers_to_one_request_count_once_and_a_rejection_wins(string answers, int writes, bool saved)
    {
        List<ChatMessage> history = [new(ChatRole.User, "Pay 5.")];
        var turn = await RunAsync(new ScriptedRounds(() => [Call("pay", "c1", ("id", "5"))]).Loop(), Approvable("pay"), streaming: false, history);
        var request = Assert.Single(Contents<ToolApprovalRequestContent>(turn));
        history.AddRange(turn.Messages);
        history.AddRange(answers.Split('|').Select(m => new ChatMessage(ChatRole.User, [.. m.Split(' ').Select(a => (AIContent)request.CreateResponse(a == "yes"))])));
        if (saved)
        {
            history = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
        }

        var count = history.Count;
        var rounds = new ScriptedRounds(Text);
        await RunAsync(rounds.Loop(), Approvable("pay"), streaming: false, history);

        Assert.Equal(writes, _ran.Count);
        Assert.Single(rounds.LastRequest.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.Equal(count, history.Count);
    }

    [Fact]
    public async Task The_same_answer_added_twice_runs_the_call_once()
    {
        List<ChatMessage> history = [new(ChatRole.User, "Pay 5.")];
        var turn = await RunAsync(new ScriptedRounds(() => [Call("pay", "c1", ("id", "5"))]).Loop(), Approvable("pay"), streaming: false, history);
        history.AddRange(turn.Messages);
        AIContent answer = Assert.Single(Contents<ToolApprovalRequestContent>(turn)).CreateResponse(true);
        history.Add(new(ChatRole.User, [answer, answer]));
        history.Add(history[^1]);

        await RunAsync(new ScriptedRounds(Text).Loop(), Approvable("pay"), streaming: false, history);

        Assert.Equal(["pay5"], _ran);
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    public async Task Approval_after_a_message_runs_only_when_the_model_has_not_answered_that_message(bool answered, bool onlyTextSaved, int writes)
    {
        List<ChatMessage> history = [new(ChatRole.User, "Pay 5.")];
        var turn = await RunAsync(new ScriptedRounds(() => [Call("pay", "c1", ("id", "5"))]).Loop(), Approvable("pay"), streaming: false, history);
        history.AddRange(turn.Messages);
        history.Add(new(ChatRole.User, "It is for the electrician."));
        if (answered)
        {
            // An application reads the conversation from its database for every request, so the objects are not the same ones.
            var loaded = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions), AIJsonUtilities.DefaultOptions)!;
            var answer = await RunAsync(new ScriptedRounds(Text).Loop(), Approvable("pay"), streaming: false, loaded);
            history.AddRange(onlyTextSaved ? [new(ChatRole.Assistant, answer.Text)] : answer.Messages);
        }

        history.Add(new(ChatRole.User, [Assert.Single(Contents<ToolApprovalRequestContent>(turn)).CreateResponse(true)]));
        var rounds = new ScriptedRounds(Text);
        await RunAsync(rounds.Loop(), Approvable("pay"), streaming: false, history);

        Assert.Equal(writes, _ran.Count);
        var result = Assert.Single(rounds.LastRequest.SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.Equal(answered, result.Result?.ToString()?.Contains("wrote a new message", StringComparison.Ordinal));
    }

    /// <summary>An application that keeps only the end of a conversation, or one that sends only the answers.</summary>
    [Theory]
    [InlineData("yes yes", 1)]
    [InlineData("yes no", 0)]
    [InlineData("no yes", 0)]
    public async Task Answers_without_their_request_in_the_history_count_once_too(string answers, int writes)
    {
        var turn = await RunAsync(new ScriptedRounds(() => [Call("pay", "c1", ("id", "5"))]).Loop(), Approvable("pay"), streaming: false, [new(ChatRole.User, "Pay 5.")]);
        var request = Assert.Single(Contents<ToolApprovalRequestContent>(turn));

        await RunAsync(new ScriptedRounds(Text).Loop(), Approvable("pay"), streaming: false,
            [.. answers.Split(' ').Select(a => new ChatMessage(ChatRole.User, [request.CreateResponse(a == "yes")]))]);

        Assert.Equal(writes, _ran.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Message_written_instead_of_an_answer_rejects_the_call_and_the_conversation_goes_on(bool streaming)
    {
        List<ChatMessage> history = [new(ChatRole.User, "Pay 5.")];
        history.AddRange((await RunAsync(new ScriptedRounds(() => [Call("pay", "c1", ("id", "5"))]).Loop(), Approvable("pay"), streaming, history)).Messages);
        history.Add(new(ChatRole.User, "Wait, how much is it?"));

        for (var turn = 0; turn < 2; turn++)
        {
            var rounds = new ScriptedRounds(Text);
            var response = await RunAsync(rounds.Loop(), Approvable("pay"), streaming, history);

            Assert.Equal("Answer.", response.Text);
            Assert.Empty(_ran);
            Assert.Single(rounds.LastRequest.SelectMany(m => m.Contents).OfType<FunctionCallContent>());
            Assert.Contains("wrote a new message", Assert.Single(rounds.LastRequest.SelectMany(m => m.Contents).OfType<FunctionResultContent>()).Result?.ToString(), StringComparison.Ordinal);
            history.AddRange(response.Messages);
            history.Add(new(ChatRole.User, "And now?"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tool_that_keeps_failing_ends_with_an_answer_and_not_with_its_exception(bool streaming)
    {
        var failing = AIFunctionFactory.Create(string () => throw new TimeoutException("db1.internal"), "find");
        AIContent[] Again() => [Call("find", Guid.NewGuid().ToString("N"))];
        var rounds = new ScriptedRounds(Again, Again, Again, Again, Again, Again, Text);

        Assert.Equal("Answer.", (await RunAsync(rounds.Loop(), new ChatOptions { Tools = [failing] }, streaming)).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Call_after_the_last_round_does_not_break_the_next_turn(bool streaming)
    {
        List<ChatMessage> history = [new(ChatRole.User, "Find it.")];
        var turn = await RunAsync(new ScriptedRounds(() => [Call("find", "c1")], () => [Call("find", "c2")], () => [Call("find", "c3")]).Loop(maxRounds: 1),
            Approvable("pay"), streaming, history);
        history.AddRange(turn.Messages);
        history.Add(new(ChatRole.User, "So?"));

        var next = new ScriptedRounds(Text);
        await RunAsync(next.Loop(), Approvable("pay"), streaming, history);

        var sent = next.LastRequest.SelectMany(m => m.Contents).ToList();
        Assert.Equal(
            sent.OfType<FunctionCallContent>().Select(c => c.CallId).Order(), sent.OfType<FunctionResultContent>().Select(r => r.CallId).Order());
        Assert.Single(_ran);
    }
}

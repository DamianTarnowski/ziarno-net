using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Tools;

namespace Ziarno.Tests;

/// <summary>
/// Plumbing under the tool loop: returns the given contents round by round (the last round repeats), whole or as a stream with the finish
/// reason at the end. It says nothing about models, only what the loop does with contents of this shape.
/// </summary>
internal sealed class ScriptedRounds(params Func<AIContent[]>[] rounds) : IChatClient
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The conversation sent in the last round.</summary>
    public IReadOnlyList<ChatMessage> LastRequest { get; private set; } = [];

    public ChatFinishReason Finish { get; init; } = ChatFinishReason.ToolCalls;

    /// <summary>The Ziarno loop on this client, stacked as in the real pipeline.</summary>
    public ToolLoopChatClient Loop(ToolErrorMode errors = ToolErrorMode.Model, int maxRounds = 10, int? maxCalls = null, IServiceProvider? services = null) =>
        new(new ToolRoundChatClient(this, NullLogger.Instance),
            new ToolLoopSettings("task", maxRounds, maxCalls, Strict: errors == ToolErrorMode.Fail), null, services);

    public static FunctionCallContent Call(string name, string id, params (string Name, object? Value)[] arguments) =>
        new(id, name, arguments.ToDictionary(a => a.Name, a => a.Value));

    public static async Task<ChatResponse> RunAsync(IChatClient chat, ChatOptions options, bool streaming, params IEnumerable<ChatMessage> history)
    {
        var ct = TestContext.Current.CancellationToken;
        List<ChatMessage> messages = [.. history];
        if (messages.Count == 0)
        {
            messages.Add(new ChatMessage(ChatRole.User, "Go."));
        }

        return streaming
            ? await chat.GetStreamingResponseAsync(messages, options, ct).ToChatResponseAsync(ct)
            : await chat.GetResponseAsync(messages, options, ct);
    }

    private AIContent[] Next() => rounds[Math.Min(Interlocked.Increment(ref _calls), rounds.Length) - 1]();

    private ChatFinishReason FinishOf(AIContent[] contents) => contents.Any(c => c is FunctionCallContent) ? Finish : ChatFinishReason.Stop;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        LastRequest = [.. messages];
        var contents = Next();
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, contents)) { FinishReason = FinishOf(contents) });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        LastRequest = [.. messages];
        var contents = Next();
        foreach (var content in contents)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
        }

        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, FinishReason = FinishOf(contents) };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

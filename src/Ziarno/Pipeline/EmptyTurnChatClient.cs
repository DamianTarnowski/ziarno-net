using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Ziarno.Pipeline;

/// <summary>
/// An empty turn after tools: the model received the tool results and finished without text and without another call, so the user would
/// see an empty answer (observed with Gemini Flash). This layer, below the tool loop, repeats such a round once with a request for an
/// answer. The empty turn does not go into the history (an empty assistant message breaks the next request with some providers); its cost
/// is still in the usage records, because those are written below this layer. Truncation by the limit
/// (<see cref="ChatFinishReason.Length"/>) and the content filter are not nudged: they are a signal for the application.
/// </summary>
internal sealed partial class EmptyTurnChatClient(IChatClient innerClient, string nudge, ILogger logger) : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = messages as IList<ChatMessage> ?? [.. messages];
        var response = await base.GetResponseAsync(history, options, cancellationToken).ConfigureAwait(false);
        if (!AfterToolResults(history) || !IsEmptyTurn(response.Messages.SelectMany(m => m.Contents), response.FinishReason))
        {
            return response;
        }

        LogNudge(logger);
        var nudged = await base.GetResponseAsync(WithNudge(history), options, cancellationToken).ConfigureAwait(false);
        if (response.Usage is { } empty)
        {
            // Add the empty turn's tokens to the response: the cost (CallCost, from the usage records) covers both turns, so the tokens must too.
            (nudged.Usage ??= new UsageDetails()).Add(empty);
        }

        return nudged;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = messages as IList<ChatMessage> ?? [.. messages];
        if (!AfterToolResults(history))
        {
            await foreach (var update in base.GetStreamingResponseAsync(history, options, cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }

            yield break;
        }

        // Updates are held until the first content (text or a tool call), so an empty turn does not reach the caller and the first text chunk
        // is passed on immediately.
        var held = new List<ChatResponseUpdate>();
        var started = false;
        ChatFinishReason? finish = null;
        await foreach (var update in base.GetStreamingResponseAsync(history, options, cancellationToken).ConfigureAwait(false))
        {
            if (started)
            {
                yield return update;
                continue;
            }

            held.Add(update);
            finish = update.FinishReason ?? finish;
            if (HasAnswer(update.Contents))
            {
                started = true;
                foreach (var waiting in held)
                {
                    yield return waiting;
                }

                held.Clear();
            }
        }

        if (started)
        {
            yield break;
        }

        if (!IsEmptyTurn([], finish))
        {
            foreach (var waiting in held)
            {
                yield return waiting;
            }

            yield break;
        }

        LogNudge(logger);
        ChatResponseUpdate? last = null;
        await foreach (var update in base.GetStreamingResponseAsync(WithNudge(history), options, cancellationToken).ConfigureAwait(false))
        {
            last = update;
            yield return update;
        }

        // The empty turn's tokens go last, in the same message as the answer (no separate empty assistant message in the history).
        var heldUsage = new UsageDetails();
        var any = false;
        foreach (var usage in held.SelectMany(u => u.Contents).OfType<UsageContent>())
        {
            heldUsage.Add(usage.Details);
            any = true;
        }

        if (any)
        {
            yield return new ChatResponseUpdate(last?.Role ?? ChatRole.Assistant, [new UsageContent(heldUsage)])
            {
                MessageId = last?.MessageId, ResponseId = last?.ResponseId, ModelId = last?.ModelId,
            };
        }
    }

    /// <summary>The last message of the history carries tool results: the model should now answer or make further calls.</summary>
    internal static bool AfterToolResults(IList<ChatMessage> history) =>
        history.Count > 0 && history[^1].Contents.Any(c => c is FunctionResultContent);

    /// <summary>Content that counts as an answer: non-empty text, a file or another tool call (reasoning alone does not).</summary>
    internal static bool HasAnswer(IEnumerable<AIContent> contents) =>
        contents.Any(c => c is FunctionCallContent or DataContent or UriContent || (c is TextContent text && !string.IsNullOrWhiteSpace(text.Text)));

    /// <summary>A turn without an answer that ended normally (not by the limit and not by the content filter).</summary>
    internal static bool IsEmptyTurn(IEnumerable<AIContent> contents, ChatFinishReason? finish) =>
        !HasAnswer(contents) && (finish is null || finish == ChatFinishReason.Stop);

    private List<ChatMessage> WithNudge(IList<ChatMessage> history) => [.. history, new ChatMessage(ChatRole.User, nudge)];

    [LoggerMessage(Level = LogLevel.Warning, Message = "empty turn after tool results; repeating the round with a request for an answer")]
    private static partial void LogNudge(ILogger logger);
}

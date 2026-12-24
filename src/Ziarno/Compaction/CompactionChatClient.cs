using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Ziarno.Compaction;

/// <summary>
/// Compaction layer, directly below the call cost layer and above the tool loop. It compacts the application's request once per call,
/// before the first round starts; tool rounds of that turn already run on the compacted history and are not compacted. The primary model,
/// the fallbacks and hedging get the same request (the summary is plain text, independent of the provider). The compaction description
/// goes to <c>AdditionalProperties</c> of the response or, in a stream, of the last update.
/// </summary>
internal sealed class CompactionChatClient(IChatClient innerClient, ChatCompactor compactor) : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var compacted = await compactor.CompactAsync(messages, options, cancellationToken).ConfigureAwait(false);
        var response = await base.GetResponseAsync(compacted.Messages, options, cancellationToken).ConfigureAwait(false);
        compacted.Info.WriteTo(response.AdditionalProperties ??= []);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var compacted = await compactor.CompactAsync(messages, options, cancellationToken).ConfigureAwait(false);
        await foreach (var update in base.GetStreamingResponseAsync(compacted.Messages, options, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }

        var properties = new AdditionalPropertiesDictionary();
        compacted.Info.WriteTo(properties);
        yield return new ChatResponseUpdate { AdditionalProperties = properties };
    }
}

/// <summary>
/// A task's compaction as a Microsoft.Extensions.AI <see cref="IChatReducer"/>, for applications that want to inspect or send the
/// compacted list themselves (their own pipeline with <c>UseChatReducer</c>, a preview in a panel). It uses the same plan, store and
/// summary task as <c>ai.Chat(task)</c>; the payer comes from the current flow (<c>LlmBudget.For</c>, <c>ZiarnoContext</c>).
/// The application must keep the full history: the result is a request to send, not a new history (saved in place of the full one, it would
/// lead to summarizing a summary and break the keys of later steps). <c>ai.Chat(task)</c> compacts on its own and needs no reducer in
/// front of it.
/// </summary>
public sealed class ZiarnoChatReducer : IChatReducer
{
    private readonly ChatCompactor _compactor;

    internal ZiarnoChatReducer(ChatCompactor compactor) => _compactor = compactor;

    /// <summary>The task whose compaction it applies.</summary>
    public string Task => _compactor.Task;

    public async Task<IEnumerable<ChatMessage>> ReduceAsync(IEnumerable<ChatMessage> messages, CancellationToken cancellationToken) =>
        (await CompactAsync(messages, null, cancellationToken).ConfigureAwait(false)).Messages;

    /// <summary>
    /// Waits until the summaries computed in the background for this task finish; for tests, measurements and graceful shutdown.
    /// The conversation itself never waits for them.
    /// </summary>
    public Task WaitForBackgroundAsync(CancellationToken cancellationToken = default) => _compactor.WaitForBackgroundAsync(cancellationToken);

    /// <summary>Compaction with a description (estimate before and after, summary cost); <paramref name="options"/> supplies the payer and the call's instructions.</summary>
    public Task<CompactionResult> CompactAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return _compactor.CompactAsync(messages, options, cancellationToken);
    }
}

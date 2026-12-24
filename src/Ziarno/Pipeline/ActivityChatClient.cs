using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Ziarno.Activities;

namespace Ziarno.Pipeline;

#pragma warning disable ZIARNO026 // Internal integration with the experimental activity registry.

/// <summary>Keeps the accepted activity alive for the whole turn, including tools and settlement.</summary>
internal sealed class ActivityChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        AiActivity.Current is { } activity
            ? GetTrackedResponseAsync(activity, messages, options, cancellationToken)
            : base.GetResponseAsync(messages, options, cancellationToken);

    private async Task<ChatResponse> GetTrackedResponseAsync(
        AiActivity activity, IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
    {
        var work = activity.RetainWork();
        try
        {
            using var scope = work.Use();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, activity.CancellationToken);
            linked.Token.ThrowIfCancellationRequested();
            return await base.GetResponseAsync(messages, options, linked.Token).ConfigureAwait(false);
        }
        finally { await work.DisposeForPipelineAsync().ConfigureAwait(false); }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (AiActivity.Current is not { } activity)
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken)
                .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }

            yield break;
        }

        var work = activity.RetainWork();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, activity.CancellationToken);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            var updates = work.Invoke(() => base.GetStreamingResponseAsync(messages, options, token).GetAsyncEnumerator(token));
            try
            {
                // The consumer gets its own context back after yield. The pipeline is resumed under the same participation.
                while (await work.Invoke(updates.MoveNextAsync).ConfigureAwait(false)) yield return updates.Current;
            }
            finally { await work.Invoke(updates.DisposeAsync).ConfigureAwait(false); }
        }
        finally { await work.DisposeForPipelineAsync().ConfigureAwait(false); }
    }
}

using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Ziarno.Activities;
using Ziarno.Budgets;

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

    /// <summary>The payer is read when the stream is requested: <c>using LlmBudget.For(…)</c> may be closed before anyone reads the stream.</summary>
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        StreamAsync(messages, options, LlmBudget.Subject, cancellationToken);

    private async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options, BudgetSubject? payerAtCall,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (AiActivity.Current is not { } activity)
        {
            await foreach (var update in Start(cancellationToken)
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
            var updates = work.Invoke(() => Start(token).GetAsyncEnumerator(token));
            try
            {
                // The consumer gets its own context back after yield. The pipeline is resumed under the same participation.
                while (await work.Invoke(updates.MoveNextAsync).ConfigureAwait(false)) yield return updates.Current;
            }
            finally { await work.Invoke(updates.DisposeAsync).ConfigureAwait(false); }
        }
        finally { await work.DisposeForPipelineAsync().ConfigureAwait(false); }

        IAsyncEnumerable<ChatResponseUpdate> Start(CancellationToken token)
        {
            using (LlmBudget.ForOrClear(LlmBudget.Subject ?? payerAtCall))
            {
                return base.GetStreamingResponseAsync(messages, options, token);
            }
        }
    }
}

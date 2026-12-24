using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Pipeline;

internal sealed class LiteLlmDataClassChatClient(IChatClient innerClient, LiteLlmDataClassPolicy classes)
    : DelegatingChatClient(innerClient)
{
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        StreamAsync(messages, options, classes.CurrentRank(), LiteLlmDataClassPolicy.BoundText(), Budgets.LlmBudget.Subject, cancellationToken);

    private async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options, int rank, ClassifiedTextProof? proof, Budgets.BudgetSubject? payerAtCall, [EnumeratorCancellation] CancellationToken ct)
    {
        IAsyncEnumerator<ChatResponseUpdate> stream;
        using (PreserveScope())
        using (Budgets.LlmBudget.ForOrClear(payerAtCall ?? Budgets.LlmBudget.Subject))
            stream = base.GetStreamingResponseAsync(messages, options, ct).GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                ChatResponseUpdate update;
                using (PreserveScope())
                {
                    if (!await stream.MoveNextAsync().ConfigureAwait(false)) yield break;
                    update = stream.Current;
                }
                yield return update;
            }
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }

        IDisposable? PreserveScope()
        {
            if (proof is not null && proof != LiteLlmDataClassPolicy.BoundText())
                throw LiteLlmDataClassPolicy.Refused("The admission must stay active until the stream has been read to the end.");
            proof?.RequireCurrent(classes);
            return classes.AtLeast(rank);
        }
    }
}

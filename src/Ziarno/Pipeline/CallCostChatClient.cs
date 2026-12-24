using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Ziarno.Budgets;
using Ziarno.Tools;

namespace Ziarno.Pipeline;

/// <summary>
/// The outermost layer: sums the cost of the whole call (all tool rounds, a possible failover) and writes it to the response
/// (<see cref="ZiarnoExtensions.GetCost"/>). When streaming, it appends an empty update with the cost at the end, so after
/// <c>ToChatResponseAsync()</c> the cost is in the response's <c>AdditionalProperties</c>.
/// </summary>
internal sealed class CallCostChatClient(IChatClient innerClient) : DelegatingChatClient(innerClient)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var observer = DraftTurnObserver.Find(options?.Tools);
        observer?.Begin();
        var completed = false;
        try
        {
            ChatResponse response;
            using (LlmBudget.ForOrClear(Payer(options)))
            using (var scope = UsageScope.BeginCall())
            {
                response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
                var properties = response.AdditionalProperties ??= [];
                if (Total(scope) is { } total)
                {
                    properties[ZiarnoKeys.Cost] = total.Cost;
                    properties[ZiarnoKeys.Currency] = total.Currency;
                }

                // The tool loop assembles the response from many rounds; the model and provider come from the last chat round (not from the record of
                // an abandoned hedging loser or of a guard decision in this turn).
                if (scope.Records.LastOrDefault(r => r.Success && r.Operation == "chat") is { } last)
                {
                    properties[ZiarnoKeys.Model] = last.Model;
                    properties[ZiarnoKeys.Provider] = last.Provider;
                }
            }

            if (observer is not null) cancellationToken.ThrowIfCancellationRequested();
            completed = true;
            return response;
        }
        finally
        {
            observer?.End(completed);
        }
    }

    /// <summary>
    /// The payer is the one from the moment of the call: an endpoint that returns the stream has already closed its
    /// <c>using LlmBudget.For(…)</c> when ASP.NET Core begins to read it. Only a stream requested without a payer takes the one of its reader.
    /// </summary>
    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        StreamAsync(messages, options, LlmBudget.Subject, cancellationToken);

    /// <summary>
    /// The payer from <c>ChatOptions.WithBudget</c> also pays for the AI calls that tools make in this turn. An active AI switch scope is bound to
    /// the payer of the flow and would stop applying under another one, so it keeps that payer.
    /// </summary>
    private static BudgetSubject? Payer(ChatOptions? options) =>
        Activities.AiSwitchScope.Current is null ? LlmBudget.Resolve(options) : LlmBudget.Subject;

    private async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        BudgetSubject? payerAtCall,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var observer = DraftTurnObserver.Find(options?.Tools);
        observer?.Begin();
        var completed = false;
        try
        {
            // An async iterator returns to the caller's context after each yield, so an AsyncLocal set here disappears before the next step.
            // The scope is restored before every MoveNextAsync; otherwise tool rounds after the first chunk would be missing from the total cost.
            // The payer is restored too: one stream has one payer, whatever the consumer sets while reading it.
            LlmBudget.Enter(payerAtCall ?? LlmBudget.Subject);
            var payer = Payer(options);
            using (var scope = UsageScope.BeginCall())
            {
                var updates = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
                try
                {
                    while (true)
                    {
                        UsageScope.Enter(scope);
                        LlmBudget.Enter(payer);
                        if (!await updates.MoveNextAsync().ConfigureAwait(false)) break;
                        yield return updates.Current;
                    }
                }
                finally
                {
                    // The caller's "Stop" closes the stream in the caller's context. The record of the interrupted round must reach this scope and the
                    // application's scopes (UsageScope.Rounds), so the scope is restored for the time of closing as well.
                    UsageScope.Enter(scope);
                    LlmBudget.Enter(payer);
                    await updates.DisposeAsync().ConfigureAwait(false);
                }

                var properties = new AdditionalPropertiesDictionary();
                if (Total(scope) is { } total)
                {
                    properties[ZiarnoKeys.Cost] = total.Cost;
                    properties[ZiarnoKeys.Currency] = total.Currency;
                }

                if (scope.Records.LastOrDefault(r => r.Success && r.Operation == "chat") is { } last)
                {
                    properties[ZiarnoKeys.Model] = last.Model;
                    properties[ZiarnoKeys.Provider] = last.Provider;
                }

                if (properties.Count > 0) yield return new ChatResponseUpdate { AdditionalProperties = properties };
            }

            // The cost/compaction tail must also be read before MoveNext(false), and cleanup must succeed.
            if (observer is not null) cancellationToken.ThrowIfCancellationRequested();
            completed = true;
        }
        finally
        {
            observer?.End(completed);
        }
    }

    /// <summary>
    /// Total cost of the call. When rounds were settled in different currencies (failover between providers with pricing in USD and PLN),
    /// they are not summed; the cost per currency stays in <see cref="UsageScope.CostByCurrency"/>. The total is unknown too while a cancelled
    /// attempt of a hedged call is still closing.
    /// </summary>
    internal static (decimal Cost, string? Currency)? Total(UsageScope scope)
    {
        var priced = scope.Records.Where(r => r.Success || r.Operation == "abandoned").ToList();
        if (scope.CostIncomplete || priced.Count == 0 || priced.Any(r => r.Cost is null)
            || priced.Select(r => r.Currency).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
        {
            return null;
        }

        return (priced.Sum(r => r.Cost!.Value), priced[0].Currency);
    }
}

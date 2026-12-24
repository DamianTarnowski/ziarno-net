using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Ziarno.Audit;
using Ziarno.Budgets;
using Ziarno.Providers;

namespace Ziarno.Pipeline;

internal sealed class LiteLlmBudgetChatClient(IChatClient primary, IChatClient? local, string? localAlias, string task, LiteLlmDataClassPolicy classes,
    ILiteLlmBudgetPolicy authorizer, AiAuditEmitter? audit) : DelegatingChatClient(primary)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (origin, rank) = CurrentScope();
        var route = await DecideAsync(origin, rank, null, cancellationToken).ConfigureAwait(false);
        if (route == LiteLlmBudgetDecision.Local)
            return await LocalResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        try { return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false); }
        catch (LlmException error) when (IsBudget(error))
        {
            if (await DecideAsync(origin, rank, error, cancellationToken).ConfigureAwait(false) != LiteLlmBudgetDecision.Local)
                throw;
            return await LocalResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (origin, rank) = CurrentScope();
        var route = await DecideAsync(origin, rank, null, cancellationToken).ConfigureAwait(false);
        if (route != LiteLlmBudgetDecision.Local)
        {
            LlmException? refused = null;
            await using (var stream = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken))
            {
                var delivered = false;
                while (true)
                {
                    try
                    {
                        if (!await stream.MoveNextAsync().ConfigureAwait(false)) yield break;
                    }
                    catch (LlmException error) when (!delivered && IsBudget(error))
                    {
                        refused = error;
                        break;
                    }
                    delivered = true;
                    RequireScope(origin, rank);
                    yield return stream.Current;
                }
            }
            if (await DecideAsync(origin, rank, refused, cancellationToken).ConfigureAwait(false) != LiteLlmBudgetDecision.Local)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refused!);
        }
        IAsyncEnumerator<ChatResponseUpdate> localStream;
        using (LiteLlmBudgetRoutingScope.Use(localAlias!))
            localStream = local!.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        await using (localStream.ConfigureAwait(false))
        {
            while (true)
            {
                RequireScope(origin, rank);
                using (LiteLlmBudgetRoutingScope.Use(localAlias!))
                    if (!await localStream.MoveNextAsync().ConfigureAwait(false)) yield break;
                yield return localStream.Current;
            }
        }
    }

    private async Task<ChatResponse> LocalResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken ct)
    {
        using var scope = LiteLlmBudgetRoutingScope.Use(localAlias!);
        return await local!.GetResponseAsync(messages, options, ct).ConfigureAwait(false);
    }

    private (AiAuditContext Origin, int Rank) CurrentScope()
    {
        if (AiAuditContext.Current is not { User: not null, Scope: not null } origin)
            throw LiteLlmDataClassPolicy.Refused("Budget evaluation requires a tenant, user and case context.");
        return (origin, classes.CurrentRank());
    }

    private void RequireScope(AiAuditContext origin, int rank)
    {
        if (AiAuditContext.Current != origin || classes.CurrentRank() < rank)
            throw LiteLlmDataClassPolicy.Refused("The context of the budget decision has changed.");
    }

    private async ValueTask<LiteLlmBudgetDecision> DecideAsync(AiAuditContext origin, int rank, LlmException? error, CancellationToken ct)
    {
        RequireScope(origin, rank);
        var decision = await authorizer.VerifyAsync(origin, task, error, ct).ConfigureAwait(false);
        RequireScope(origin, rank);
        if (!Enum.IsDefined(decision) || decision == LiteLlmBudgetDecision.Local && local is null)
            decision = LiteLlmBudgetDecision.Stop;
        if (audit is { Enabled: true } && (decision is LiteLlmBudgetDecision.Warn or LiteLlmBudgetDecision.Local
            || error is null && decision == LiteLlmBudgetDecision.Stop))
            await audit.BudgetPolicyAsync(origin, task, decision, error is not null).ConfigureAwait(false);
        RequireScope(origin, rank);
        if (decision == LiteLlmBudgetDecision.Stop && error is null)
            throw new LlmException(LlmErrorKind.BudgetExceeded, "AI paused: budget.") { ChatRecovery = ChatRecoveryMode.Stop };
        return decision;
    }

    private static bool IsBudget(LlmException error) => error.Kind == LlmErrorKind.BudgetExceeded
        && error.ProviderCode != LlmException.TransportAttemptLimitCode;
}

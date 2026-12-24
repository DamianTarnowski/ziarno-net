using System.Diagnostics.CodeAnalysis;
using Ziarno.Audit;

namespace Ziarno.Budgets;

/// <summary>The application's decision after checking the budgets of all relevant scopes.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public enum LiteLlmBudgetDecision { Allow, Warn, Local, Stop }

/// <summary>The application's current consent to a cost, or to switching to local processing.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public interface ILiteLlmBudgetPolicy
{
    /// <summary>
    /// Checks the permissions and counters of the user, team, organization and key.
    /// A gateway refusal is a signal to check the scope again. The Local decision requires a confirmed scope of exhaustion,
    /// an active permission for the local route and the ability to use its separate key.
    /// </summary>
    ValueTask<LiteLlmBudgetDecision> VerifyAsync(AiAuditContext origin, string task, LlmException? gatewayRefusal,
        CancellationToken cancellationToken);
}

using Ziarno.Audit;

namespace Ziarno.Providers;

internal sealed record LiteLlmBudgetRoutingScope(string Alias)
{
    internal static IDisposable Use(string alias) =>
        AiAuditAmbient<LiteLlmBudgetRoutingScope>.Use(new(alias));

    internal static void RequireApproved(LiteLlmDataClassPolicy.Deployment selected)
    {
        if (AiAuditAmbient<LiteLlmBudgetRoutingScope>.Current is { } scope
            && (selected.Zone != LiteLlmDataZone.Local || selected.Pin.Alias != scope.Alias))
            throw LiteLlmDataClassPolicy.Refused("The budget decision allows only the designated local deployment.");
    }
}

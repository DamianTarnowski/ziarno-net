using Ziarno.Budgets;

namespace Ziarno.Audit;

public sealed partial class AiAuditEvent
{
    /// <summary>
    /// Creates an event for access denied in the application layer. The operation and the code are labels of API rules.
    /// The context contains a person's identifier only after that person has been authenticated.
    /// </summary>
    public static AiAuditEvent AccessDenied(AiAuditContext origin, string operation, string rule) =>
        Denied(origin, "application.access.denied", operation, rule);

    /// <summary>A limit refusal recorded before any work is sent to the model.</summary>
    public static AiAuditEvent LimitExceeded(AiAuditContext origin, string operation, string rule) =>
        Denied(origin, "limit.exceeded", operation, rule);

    private static AiAuditEvent Denied(AiAuditContext origin, string type, string operation, string rule)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!IsLabel(operation, 64)) throw new ArgumentException("Use a technical operation identifier.", nameof(operation));
        if (!IsLabel(rule, 64)) throw new ArgumentException("Use a technical refusal identifier.", nameof(rule));

        using var binding = origin.Use();
        var context = AiAuditContext.Current!;
        var correlation = AiOperationScope.CurrentTenant == context.Tenant && LlmBudget.Subject is { } payer
            && (payer.Tenant, payer.User, payer.Scope) == (context.Tenant, context.User, context.Scope)
            ? AiOperationScope.Current?.Id : null;
        return AiAuditEmitter.CreateEvent(type, DateTimeOffset.UtcNow,
            new(context.Tenant, context.User, context.Scope, correlation, null, context.ObjectId, context),
            json =>
            {
                json.WriteConstant("outcome", "denied");
                json.WriteString("operation", operation);
                json.WriteString("code", rule);
            });
    }
}

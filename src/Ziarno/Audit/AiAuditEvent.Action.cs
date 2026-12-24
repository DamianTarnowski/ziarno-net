using Ziarno.Tools;
using Ziarno.Tools.Execution;

namespace Ziarno.Audit;

public sealed partial class AiAuditEvent
{
    internal static AiAuditEvent ActionConsentIssued(AiAuditContext issuer, string actionHash, string consentId,
        AiActionPolicy policy, IReadOnlyList<string> approvers) =>
        ActionDecision("application.action.consent.issued", "recorded", issuer, actionHash, consentId, policy, approvers);

    internal static AiAuditEvent ActionAuthorized(AiAuditContext executor, string actionHash, string consentId,
        AiActionPolicy policy, IReadOnlyList<string> approvers) =>
        ActionDecision("application.action.authorized", "allowed", executor, actionHash, consentId, policy, approvers);

    internal static AiAuditEvent ActionReconciled(AiAuditContext actor, string actionHash, string consentId,
        AiActionPolicy policy, IReadOnlyList<string> approvers) =>
        ActionDecision("application.action.reconciled", "reconciled", actor, actionHash, consentId, policy, approvers, "effect_lookup");

    private static AiAuditEvent ActionDecision(string type, string outcome, AiAuditContext actor, string actionHash,
        string consentId, AiActionPolicy policy, IReadOnlyList<string> approvers, string? action = null)
    {
        using var binding = actor.Use();
        var context = AiAuditContext.Current!;
        return AiAuditEmitter.CreateEvent(type, DateTimeOffset.UtcNow,
            new(context.Tenant, context.User, context.Scope, actionHash, null, context.ObjectId, context),
            json =>
            {
                json.WriteConstant("outcome", outcome);
                json.WriteString("consent_id", consentId);
                json.WriteString("policy_version", policy.Version);
                json.WriteString("action_hash", "sha256:" + actionHash);
                json.WriteConstant("action", action ?? (policy.Mode == ToolWriteMode.AutoExecute ? "automatic_execution" : "approved_execution"));
                json.WriteStartArray("approvers");
                foreach (var actor in approvers) json.WriteStringValue(actor);
                json.WriteEndArray();
            });
    }
}

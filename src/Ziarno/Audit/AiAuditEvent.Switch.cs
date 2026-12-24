using System.Globalization;
using Ziarno.Activities;

namespace Ziarno.Audit;

public sealed partial class AiAuditEvent
{
    /// <summary>AI switch change event with the administrator's identity and the scope of the rule.</summary>
    public static AiAuditEvent SwitchChanged(AiAuditContext author, AiSwitchScope target, bool enabled, long revision)
    {
        ArgumentNullException.ThrowIfNull(author);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        return Event("ai.switch.changed", author, "ai-switch-" + revision.ToString(CultureInfo.InvariantCulture), json =>
            {
                json.WriteConstant("outcome", enabled ? "enabled" : "disabled");
                json.WriteNumber("settings_revision", revision);
                WriteTarget(json, target);
            });
    }

    /// <summary>
    /// Event for an administrator's release of a permit that the executor never returned. The permit entry disappears from the registry,
    /// so this event is the only trace that remains.
    /// </summary>
    /// <param name="author">Administrator who releases the permit.</param>
    /// <param name="permitId">Permit identifier.</param>
    /// <param name="target">Scope in which the work was admitted.</param>
    /// <param name="admittedAt">Time of the admission.</param>
    /// <param name="roles">Roles used for the admission, when the executor gave a list of them. Without them the event does not show which rule applied.</param>
    public static AiAuditEvent SwitchPermitReleased(AiAuditContext author, Guid permitId, AiSwitchScope target, DateTimeOffset admittedAt,
        IReadOnlyList<string>? roles = null)
    {
        ArgumentNullException.ThrowIfNull(author);
        ArgumentNullException.ThrowIfNull(target);
        return Event("ai.switch.permit.released", author, "ai-switch-permit-" + permitId.ToString("N"), json =>
            {
                json.WriteConstant("outcome", "released");
                json.WriteString("permit_id", permitId);
                json.WriteString("admitted_at", admittedAt.ToUniversalTime());
                if (roles is not null)
                {
                    json.WriteStartArray("permit_roles");
                    foreach (var role in roles) json.WriteStringValue(role);
                    json.WriteEndArray();
                }
                WriteTarget(json, target);
            });
    }

    private static AiAuditEvent Event(string type, AiAuditContext author, string correlation, Action<AuditJsonWriter> detail)
    {
        if (!AiAuditContext.IsLabel(author.User) || !AiAuditContext.IsLabel(author.Role))
            throw new ArgumentException("Changing an AI switch requires the administrator's identifier and role.", nameof(author));
        using var binding = author.Use();
        var normalized = AiAuditContext.Current!;
        return AiAuditEmitter.CreateEvent(type, DateTimeOffset.UtcNow,
            new(normalized.Tenant, normalized.User, normalized.Scope, correlation, null, normalized.ObjectId, normalized), detail);
    }

    private static void WriteTarget(AuditJsonWriter json, AiSwitchScope target)
    {
        json.WriteStartObject("rule_scope");
        Label(json, "tenant", target.Tenant);
        Label(json, "module", target.Module);
        Label(json, "function", target.Function);
        Label(json, "agent", target.Agent);
        Label(json, "role", target.Role);
        Label(json, "team", target.Team);
        Label(json, "category", target.Category);
        json.WriteEndObject();
    }

    private static void Label(AuditJsonWriter json, string key, string? value)
    {
        if (value is not null) json.WriteString(key, value);
    }
}

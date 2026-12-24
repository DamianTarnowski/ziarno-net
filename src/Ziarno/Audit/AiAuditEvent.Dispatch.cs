namespace Ziarno.Audit;

public sealed partial class AiAuditEvent
{
    /// <summary>Admission of an attempt by the application API. Links the dispatch journal to the application operation.</summary>
    public static AiAuditEvent DispatchAdmitted(AiAuditContext origin, string operation, Guid attempt,
        string protocol, string alias, DateTimeOffset admittedAt)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!AiAuditContext.IsLabel(origin.Scope))
            throw new ArgumentException("The admission audit requires a case identifier (scope).", nameof(origin));
        if (!AiAuditContext.IsLabel(operation) || !AiAuditContext.IsLabel(alias) || attempt == Guid.Empty
            || protocol is not ("chat" or "embeddings" or "responses" or "messages"))
            throw new ArgumentException("Dispatch admission requires valid identifiers and a valid protocol.");
        using var binding = origin.Use();
        var context = AiAuditContext.Current!;
        return AiAuditEmitter.CreateEvent("application.dispatch.admitted", admittedAt,
            new(context.Tenant, context.User, context.Scope, operation, null, context.ObjectId, context),
            writer =>
            {
                writer.WriteConstant("outcome", "allowed");
                writer.WriteString("operation", operation);
                writer.WriteString("attempt_id", attempt.ToString("N"));
                writer.WriteString("protocol", protocol);
                writer.WriteStartObject("model");
                writer.WriteString("alias", alias);
                writer.WriteEndObject();
            });
    }
}

namespace Ziarno.Audit;

public sealed partial class AiAuditEvent
{
    /// <summary>
    /// Creates an event for a fragment excluded after the visibility check. The event contains only the technical rule code, the location
    /// and the SHA-256 of the source. The context must identify the user, the case (scope) and the document.
    /// </summary>
    /// <returns>A record to be saved through the application store's <see cref="IAiAuditSink"/>.</returns>
    public static AiAuditEvent DocumentHiddenContent(AiAuditContext origin, string documentSha256, string rule, string location,
        int? page = null, int? occurrences = null)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!AiAuditContext.IsLabel(origin.Tenant) || !AiAuditContext.IsLabel(origin.User)
            || !AiAuditContext.IsLabel(origin.Scope) || !AiAuditContext.IsLabel(origin.ObjectId))
            throw new ArgumentException("A document audit requires a tenant, user, case (scope) and object.", nameof(origin));
        if (documentSha256 is not { Length: 64 } || !documentSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("A document audit requires the SHA-256 hash of the source.", nameof(documentSha256));
        if (!IsLabel(rule, 64) || !IsLabel(location, 512) || page is <= 0 || occurrences is < 2 or > 100_000)
            throw new ArgumentException("Invalid technical rule code or content location.");

        using var scope = origin.Use();
        var normalized = AiAuditContext.Current!;
        return AiAuditEmitter.CreateEvent("document.hidden_content", DateTimeOffset.UtcNow,
            new(normalized.Tenant, normalized.User, normalized.Scope, AiOperationScope.Current?.Id ?? normalized.ObjectId,
                null, normalized.ObjectId, normalized),
            json =>
            {
                json.WriteConstant("outcome", "fragment_excluded");
                json.WriteString("rule", rule);
                json.WriteString("location", location);
                json.WriteString("document_hash", "sha256:" + documentSha256.ToLowerInvariant());
                if (page is { } number) json.WriteNumber("page", number);
                if (occurrences is { } count) json.WriteNumber("fragment_count", count);
            });
    }

    private static bool IsLabel(string? value, int maxLength) => value is { Length: > 0 } && value.Length <= maxLength
        && char.IsAsciiLetterLower(value[0]) && value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is ':' or '.' or '-' or '_');
}

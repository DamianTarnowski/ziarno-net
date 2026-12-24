using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;

namespace Ziarno.Audit;

/// <summary>Metadata record of an AI activity in the versioned JSON format of the journal.</summary>
/// <remarks>
/// <para>
/// <see cref="Document"/> has one of two schemas, identified by its version field. <see cref="AiAuditSchema.Version"/>
/// (<c>Ziarno:AuditSchema</c>) selects the schema when the event is created, independently of <see cref="ZiarnoTexts.Language"/>. Event types and the order of fields are the same in both. Values passed by the
/// application, and names of .NET enum members, are written unchanged.
/// </para>
/// <para>
/// <b>Schema 2</b> (default, <c>schema_version: 2</c>) uses English names and values. Every event has <c>id</c>, <c>schema_version</c>,
/// <c>time</c>, <c>type</c> and <c>correlation</c>, and, when known, <c>tenant</c>, <c>user</c>, <c>scope</c>, <c>run</c>, <c>role</c>,
/// <c>address</c> and <c>object</c>. The remaining fields depend on the type. Most events have <c>outcome</c> (for example <c>success</c>,
/// <c>error</c>, <c>denied</c>, <c>content_blocked</c>) and <c>code</c>. The <c>agent.run</c> event has a <c>result</c> object instead of
/// <c>outcome</c>.
/// </para>
/// <para>
/// <b>Schema 1</b> (<c>wersja_schematu: 1</c>) is written when <see cref="AiAuditSchema"/> is set to 1. It uses Polish names and values, for
/// applications that already store such a journal: <c>czas</c>, <c>typ</c>, <c>korelacja</c>, <c>spolka</c>, <c>uzytkownik</c>,
/// <c>postepowanie</c>, <c>uruchomienie</c>, <c>rola</c>, <c>adres</c>, <c>obiekt</c>, then <c>wynik</c> (for example <c>sukces</c>,
/// <c>błąd</c>, <c>odmowa</c>, <c>blokada treści</c>) and <c>kod</c>. In <c>agent.run</c> the object is also named <c>wynik</c>.
/// </para>
/// <para>
/// Schema 2 separates some meanings that share a name in schema 1: <c>wersja</c> is <c>version</c> or <c>model_revision</c>,
/// <c>id_zgody</c> is <c>approval_id</c> or <c>consent_id</c>, <c>id_wywolania</c> is <c>call_id</c> or <c>attempt_id</c>,
/// <c>skrot_tresci</c> is <c>content_hash</c> or <c>document_hash</c>, and <c>kroki</c> is <c>steps</c> or <c>steps_completed</c>.
/// </para>
/// <para>
/// A reader of a journal that contains both schemas should check for <c>schema_version</c> first and then for <c>wersja_schematu</c>.
/// </para>
/// </remarks>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed partial class AiAuditEvent
{
    internal AiAuditEvent(Guid id, string type, DateTimeOffset time, string? tenant, string? scope, JsonElement document)
    {
        Id = id;
        Type = type;
        Timestamp = time;
        Tenant = tenant;
        Scope = scope;
        Document = document;
    }

    public Guid Id { get; }
    public string Type { get; }
    public DateTimeOffset Timestamp { get; }
    public string? Tenant { get; }
    public string? Scope { get; }

    /// <summary>The full event as a JSON object, in schema 2 or schema 1 (see the remarks on this type).</summary>
    public JsonElement Document { get; }
}

/// <summary>
/// Audit metadata sink, registered as a singleton. Calls may run concurrently.
/// The sink sets the write timeout. Durable acceptance of the event is the responsibility of the application's store.
/// </summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public interface IAiAuditSink
{
    ValueTask RecordAsync(AiAuditEvent auditEvent, CancellationToken cancellationToken);
}

/// <summary>A documented source from the verified application context. The name is the document's identifier within the case.</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiAuditSource(string Document, int? Page, string Sha256)
{
    /// <summary>Number of the published knowledge base version.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PublishedVersion { get; init; }

    /// <summary>Identifier of the approved indexing run.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? IndexedRevision { get; init; }
}

/// <summary>Sources and object of a given run, passed explicitly in the request that creates it.</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed class AiAuditRunOrigin
{
    public AiAuditRunOrigin(string? objectId, IReadOnlyList<AiAuditSource> sources)
    {
        if (objectId is not null && !AiAuditContext.IsLabel(objectId))
            throw new ArgumentException("Invalid object identifier.", nameof(objectId));
        ArgumentNullException.ThrowIfNull(sources);
        var copy = sources.ToArray();
        if (copy.Length > 256 || copy.Any(source => source is null || !AiAuditContext.IsLabel(source.Document) || source.Page is <= 0
                || source.Sha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)
                || (source.PublishedVersion is null) != (source.IndexedRevision is null)
                || source.PublishedVersion is not null && !AiAuditContext.IsLabel(source.PublishedVersion)
                || source.IndexedRevision == Guid.Empty))
            throw new ArgumentException("An audit source requires an identifier, a SHA-256 hash and a positive page number if the page is known.", nameof(sources));
        ObjectId = objectId;
        Sources = Array.AsReadOnly(copy);
    }

    public string? ObjectId { get; }
    public IReadOnlyList<AiAuditSource> Sources { get; }
}

/// <summary>
/// Authenticated metadata of the application request. It is used when the payer or the owner of the activity has the same tenant, user
/// and scope. In a worker, the application sets these values from its own verified context.
/// </summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed record AiAuditContext(string Tenant, string? User = null, string? Scope = null)
{
    public string? Role { get; init; }

    /// <summary>Roles the actor holds after authentication. The role shown in reports is the single role of the operation.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Roles { get; init; }

    /// <summary>Identifier of the actor's team, determined when the operation starts.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Team { get; init; }

    public string? SourceAddress { get; init; }
    public string? ObjectId { get; init; }
    public string? DataClass { get; init; }

    /// <summary>Makes the metadata available until the end of the current <c>using</c> scope.</summary>
    public IDisposable Use()
    {
        IPAddress? address = null;
        if (Roles is { Count: > 32 })
            throw new ArgumentException("The audit context accepts at most 32 roles.");
        var roles = Roles?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (roles is not null && (roles.Any(role => !IsLabel(role) || role.Length > 128)
            || Role is not null && !roles.Contains(Role, StringComparer.Ordinal)))
            throw new ArgumentException("The actor's roles and the operation role require valid, consistent identifiers.");
        if (!IsLabel(Tenant) || !IsOptionalLabel(User) || !IsOptionalLabel(Scope) || !IsOptionalLabel(Role)
            || !IsOptionalLabel(Team) || !IsOptionalLabel(ObjectId) || !IsOptionalLabel(DataClass)
            || SourceAddress is not null && !IPAddress.TryParse(SourceAddress, out address))
            throw new ArgumentException("The audit context requires valid identifiers and a valid IP address.");
        return AiAuditAmbient<AiAuditContext>.Use(this with
        {
            SourceAddress = address is null ? null : new IPAddress(address.GetAddressBytes()).ToString(),
            Roles = roles is { Length: > 0 } ? Array.AsReadOnly(roles) : null,
        });
    }

    internal static AiAuditContext? Current => AiAuditAmbient<AiAuditContext>.Current;

    internal static AiAuditContext? For(string? tenant, string? user, string? scope) =>
        Current is { } current && (current.Tenant, current.User, current.Scope) == (tenant, user, scope) ? current : null;

    internal static bool IsLabel(string? value) => value is { Length: > 0 and <= 256 }
        && !char.IsWhiteSpace(value[0]) && !char.IsWhiteSpace(value[^1]) && !value.Any(char.IsControl);

    private static bool IsOptionalLabel(string? value) => value is null || IsLabel(value);
}

internal static class AiAuditAmbient<T> where T : class
{
    private static readonly AsyncLocal<Frame?> Ambient = new();

    internal static T? Current => Ambient.Value is { Closed: false } frame ? frame.Value : null;

    internal static IDisposable Use(T value)
    {
        var frame = new Frame(value, Ambient.Value is { Closed: false } active ? active : null);
        Ambient.Value = frame;
        return frame;
    }

    private static Frame? Active(Frame? frame)
    {
        while (frame is { Closed: true }) frame = frame.Previous;
        return frame;
    }

    private sealed class Frame(T value, Frame? previous) : IDisposable
    {
        private int _closed;
        internal T Value { get; } = value;
        internal Frame? Previous { get; } = previous;
        internal bool Closed => Volatile.Read(ref _closed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0 && ReferenceEquals(Ambient.Value, this))
                Ambient.Value = Active(Previous);
        }
    }
}

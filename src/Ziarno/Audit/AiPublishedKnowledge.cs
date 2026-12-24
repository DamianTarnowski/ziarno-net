using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ziarno.Audit;

/// <summary>Binds the sources of a RAG answer to a specific message in the request to LiteLLM.</summary>
[Experimental(ZiarnoDiagnostics.Evidence)]
public sealed class AiPublishedKnowledge : IDisposable
{
    private const int MaxBodyBytes = 1024 * 1024;
    private readonly AiAuditContext _origin;
    private readonly byte[] _messageHash;
    private bool _confirmed;
    private IDisposable? _restore;

    private AiPublishedKnowledge(AiAuditContext origin, byte[] messageHash, IReadOnlyList<AiAuditSource> sources)
    {
        _origin = origin;
        _messageHash = messageHash;
        Sources = sources;
    }

    internal IReadOnlyList<AiAuditSource> Sources { get; }

    /// <summary>Enables observation of the given text in a verified case context (tenant and scope).</summary>
    public static AiPublishedKnowledge? Use(string tenant, string scope, string messageText, IReadOnlyList<AiAuditSource> sources)
    {
        if (AiAuditContext.Current is not { User: not null } origin || (origin.Tenant, origin.Scope) != (tenant, scope)
            || !SameCaller(origin))
        {
            if (IsActive)
                throw new InvalidOperationException("A nested knowledge read requires a verified scope.");
            return null;
        }

        var validated = new AiAuditRunOrigin(null, sources).Sources;
        if (validated.Count == 0 || validated.Any(source => source.IndexedRevision is null) || string.IsNullOrEmpty(messageText))
            throw new ArgumentException("A source audit requires a message, a version and an approved indexing run.");

        var observation = new AiPublishedKnowledge(origin, SHA256.HashData(Encoding.UTF8.GetBytes(messageText)), validated);
        observation._restore = AiAuditAmbient<AiPublishedKnowledge>.Use(observation);
        return observation;
    }

    /// <summary>Requires a confirmed write before the application's response is released.</summary>
    public void RequireConfirmation()
    {
        if (!Volatile.Read(ref _confirmed))
            throw new LlmException(LlmErrorKind.Unavailable, "There is no confirmed record of published knowledge use.")
            { ChatRecovery = ChatRecoveryMode.Stop };
    }

    public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Dispose();

    internal static bool IsActive => AiAuditAmbient<AiPublishedKnowledge>.Current is { } observation
        && Volatile.Read(ref observation._restore) is not null;

    internal bool IsCurrent() => Volatile.Read(ref _restore) is not null
        && ReferenceEquals(AiAuditAmbient<AiPublishedKnowledge>.Current, this)
        && AiAuditContext.Current == _origin && SameCaller(_origin);

    internal void Confirm() => Volatile.Write(ref _confirmed, true);

    internal static async Task<AiPublishedKnowledge?> MatchAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (AiAuditAmbient<AiPublishedKnowledge>.Current is not { } proof || !proof.IsCurrent()
            || request.RequestUri is not { } uri || request.Content is not { } content
            || content.Headers.ContentLength is 0 or > MaxBodyBytes)
            return null;
        var path = uri.AbsolutePath;
        if (!(path.EndsWith("/chat/completions", StringComparison.Ordinal)
            || path.EndsWith("/messages", StringComparison.Ordinal) || path.EndsWith("/responses", StringComparison.Ordinal)))
            return null;

        try
        {
            await content.LoadIntoBufferAsync(MaxBodyBytes, ct).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (!root.TryGetProperty("messages", out var messages) && !root.TryGetProperty("input", out messages))
                return null;
            if (messages.ValueKind == JsonValueKind.String)
                return Matches(messages.GetString(), proof._messageHash) ? proof : null;
            if (messages.ValueKind != JsonValueKind.Array)
                return null;

            for (var index = messages.GetArrayLength() - 1; index >= 0; index--)
            {
                var message = messages[index];
                if (TryString(message, "role") != "user")
                    continue;
                if (!message.TryGetProperty("content", out var body))
                    return null;
                var text = body.ValueKind == JsonValueKind.String ? body.GetString() : SingleTextBlock(body);
                return Matches(text, proof._messageHash) ? proof : null;
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool SameCaller(AiAuditContext origin) => ZiarnoContext.Capture() is { } caller &&
        (caller.Tenant, caller.User, caller.Scope) == (origin.Tenant, origin.User, origin.Scope);

    private static string? SingleTextBlock(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() != 1)
            return null;
        var block = body[0];
        return TryString(block, "type") is "text" or "input_text" ? TryString(block, "text") : null;
    }

    private static string? TryString(JsonElement body, string key) => body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Matches(string? text, ReadOnlySpan<byte> expected) => text is not null
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(text)), expected);
}

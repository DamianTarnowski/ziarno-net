using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Audit;
using Ziarno.Providers;

namespace Ziarno.Tools;

/// <summary>Revisions of the permissions, sources and filter of the current case, verified by the application.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record AiCacheVersions(string Permissions, string Sources, string Filter);

/// <summary>Bounded application cache for protected responses and local embeddings through LiteLLM.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed class AiProtectedResultCache : IDisposable
{
    private const int MaxEntries = 4096;
    private readonly ZiarnoClient _client;
    private readonly TimeProvider _time;
    private readonly TimeSpan _lifetime;
    private readonly int _byteLimit;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _byKey = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _recent = new();
    private readonly ITimer _expiryTimer;
    private long _bytes;
    private bool _disposed;

    public AiProtectedResultCache(IZiarno ai, int byteLimit = 8 * 1024 * 1024,
        TimeSpan? lifetime = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLimit);
        _lifetime = lifetime ?? TimeSpan.FromMinutes(2);
        if (_lifetime <= TimeSpan.Zero || _lifetime.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        _client = ai as ZiarnoClient ?? throw LiteLlmDataClassPolicy.Refused("The cache requires a Ziarno client.");
        _time = timeProvider ?? TimeProvider.System;
        _byteLimit = byteLimit;
        _expiryTimer = _time.CreateTimer(static state => ((AiProtectedResultCache)state!).Expire(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Returns the protected text or the arguments of a single read, without raw protocol data.
    /// The application restores the values from the current map after the read.</summary>
    public async Task<(ChatResponse Reply, bool Cached)> ReadReplyAsync(string task, AiPseudonymizationSession session,
        AiClassificationResult classification, string protectedText,
        Func<CancellationToken, ValueTask<AiCacheVersions?>> authorize,
        AIFunctionDeclaration? declaration = null, AIFunction? readTool = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(classification);
        if ((declaration is null) != (readTool is null) || declaration?.AdditionalProperties is { Count: > 0 })
            throw new ArgumentException("Caching a tool call requires a plain declaration and an approved read.");
        var actor = Actor();
        var versions = await AuthorizeAsync(actor, authorize, cancellationToken).ConfigureAwait(false);
        var input = session.CacheInput(protectedText);
        using var protection = session.UseForRequest(classification, protectedText, declaration, readTool);
        string key;
        IChatClient chat;
        await using (var permit = await _client.EnterProtectedCacheAsync(cancellationToken).ConfigureAwait(false))
        {
            var (primary, boundChat) = _client.BindProtectedCacheChat(task);
            chat = boundChat;
            var (deployment, effectiveClass) = await _client.ConfirmProtectedCacheRouteAsync(primary.Provider,
                primary.ModelId, embedding: false, cancellationToken).ConfigureAwait(false);
            key = Key("chat", task, input.Hash, effectiveClass, actor, versions, deployment, null, declaration);
            await ReauthorizeAsync(actor, versions, authorize, cancellationToken).ConfigureAwait(false);
            _ = _client.BindProtectedCacheChat(task);
            session.ValidateCacheText(protectedText);
            if (TryRead(key) is ReplyEntry hit)
            {
                try { return (hit.Reply(session, input, deployment.Pin.UpstreamModel), true); }
                catch (LlmException)
                {
                    session.ValidateCacheText(protectedText);
                    Forget(key, hit);
                }
            }
        }

        if (!ReferenceEquals(chat, _client.BindProtectedCacheChat(task).Client))
            throw LiteLlmDataClassPolicy.Refused("The deployment changed before sending.");
        session.ValidateCacheText(protectedText);
        var options = declaration is null ? null : new ChatOptions
        {
            Tools = [declaration],
            ToolMode = ChatToolMode.RequireSpecific(declaration.Name),
            AllowMultipleToolCalls = false,
        };
        var answer = await chat.GetResponseAsync(
            [new ChatMessage(ChatRole.User, protectedText)], options, cancellationToken).ConfigureAwait(false);
        await using var completion = await _client.EnterProtectedCacheAsync(cancellationToken).ConfigureAwait(false);
        var (currentModel, currentChat) = _client.BindProtectedCacheChat(task);
        var (current, currentClass) = await _client.ConfirmProtectedCacheRouteAsync(currentModel.Provider,
            currentModel.ModelId, embedding: false, cancellationToken).ConfigureAwait(false);
        await ReauthorizeAsync(actor, versions, authorize, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(chat, currentChat) || key != Key("chat", task, input.Hash, currentClass, actor, versions, current, null, declaration))
            throw LiteLlmDataClassPolicy.Refused("The deployment changed during the read.");
        _ = _client.BindProtectedCacheChat(task);
        session.ValidateCacheText(protectedText);
        var entry = CaptureReply(session, input, answer, declaration);
        var reply = entry.Reply(session, input, current.Pin.UpstreamModel);
        if (answer.Usage is { } usage)
            reply.Usage = new()
            {
                InputTokenCount = usage.InputTokenCount,
                OutputTokenCount = usage.OutputTokenCount,
                TotalTokenCount = usage.TotalTokenCount,
                CachedInputTokenCount = usage.CachedInputTokenCount,
                ReasoningTokenCount = usage.ReasoningTokenCount,
            };
        Store(key, entry, entry.EstimatedBytes);
        return (reply, false);
    }

    /// <summary>Returns the embedding of a protected field from a pinned local vector space.</summary>
    public async Task<(ReadOnlyMemory<float> Vector, bool Cached)> EmbedAsync(string name, AiPseudonymizationSession session,
        AiClassificationResult classification, string protectedText,
        Func<CancellationToken, ValueTask<AiCacheVersions?>> authorize, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(classification);
        // Embeddings and their configuration use the same catalog, captured when the client was created.
        var route = _client.EmbeddingConfiguration(name);
        if (route.Dimensions is not > 0)
            throw LiteLlmDataClassPolicy.Refused("The embedding cache requires a pinned dimension.");
        var actor = Actor();
        var versions = await AuthorizeAsync(actor, authorize, cancellationToken).ConfigureAwait(false);
        var (inputHash, dataClass) = session.UseForCacheEmbedding(classification, protectedText);
        using var protection = dataClass;
        string key;
        await using (var permit = await _client.EnterProtectedCacheAsync(cancellationToken).ConfigureAwait(false))
        {
            var (deployment, effectiveClass) = await _client.ConfirmProtectedCacheRouteAsync(route.Provider, route.ModelId,
                embedding: true, cancellationToken).ConfigureAwait(false);
            key = Key("embedding", name, inputHash, effectiveClass, actor, versions, deployment, route.Dimensions, null);
            await ReauthorizeAsync(actor, versions, authorize, cancellationToken).ConfigureAwait(false);
            session.ValidateCacheText(protectedText);
            if (TryRead(key) is float[] hit)
                return (hit.ToArray(), true);
        }

        session.ValidateCacheText(protectedText);

        var results = await _client.Embeddings(name).GenerateAsync([protectedText], cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (results.Count != 1 || results[0].Vector.Length != route.Dimensions)
            throw LiteLlmDataClassPolicy.Refused("The result has the wrong embedding dimension.");
        var vector = results[0].Vector.ToArray();
        if (vector.Any(value => !float.IsFinite(value)))
            throw LiteLlmDataClassPolicy.Refused("The embedding contains invalid coordinates.");
        await using var completion = await _client.EnterProtectedCacheAsync(cancellationToken).ConfigureAwait(false);
        var (current, currentClass) = await _client.ConfirmProtectedCacheRouteAsync(route.Provider, route.ModelId,
            embedding: true, cancellationToken).ConfigureAwait(false);
        await ReauthorizeAsync(actor, versions, authorize, cancellationToken).ConfigureAwait(false);
        if (key != Key("embedding", name, inputHash, currentClass, actor, versions, current, route.Dimensions, null))
            throw LiteLlmDataClassPolicy.Refused("The deployment changed during the read.");
        session.ValidateCacheText(protectedText);
        Store(key, vector, (long)vector.Length * sizeof(float));
        return (vector.ToArray(), false);
    }

    private static AiAuditContext Actor()
        => AiAuditContext.Current is { } actor && Valid(actor.User) && Valid(actor.Scope)
            ? actor : throw LiteLlmDataClassPolicy.Refused("The cache requires an identity and a case scope.");

    private static async ValueTask<AiCacheVersions> AuthorizeAsync(AiAuditContext actor,
        Func<CancellationToken, ValueTask<AiCacheVersions?>> authorize, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(authorize);
        ct.ThrowIfCancellationRequested();
        var versions = await authorize(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (Actor() != actor || versions is null || !Valid(versions.Permissions)
            || !Valid(versions.Sources) || !Valid(versions.Filter))
            throw LiteLlmDataClassPolicy.Refused("No current permission for the result in this case.");
        return versions;
    }

    private static async ValueTask ReauthorizeAsync(AiAuditContext actor, AiCacheVersions versions,
        Func<CancellationToken, ValueTask<AiCacheVersions?>> authorize, CancellationToken ct)
    {
        if (await AuthorizeAsync(actor, authorize, ct).ConfigureAwait(false) != versions)
            throw LiteLlmDataClassPolicy.Refused("Permissions or sources changed during the read.");
    }

    private static bool Valid(string? value) => value is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(value);

    private static string Key(string kind, string task, string inputHash, string classification, AiAuditContext actor,
        AiCacheVersions versions, LiteLlmDataClassPolicy.Deployment route, int? dimensions, AIFunctionDeclaration? tool)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var pin = route.Pin;
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var value in new[] { kind, task, inputHash, classification, actor.Tenant, actor.User, actor.Scope,
                actor.ObjectId, actor.Role, actor.Team, versions.Permissions, versions.Sources, versions.Filter,
                pin.Alias, pin.DeploymentId, pin.UpstreamModel, pin.ModelRevision, pin.GatewayVersion, pin.ConfigurationRevision, route.ApiBase })
                json.WriteStringValue(value);
            json.WriteStartArray();
            foreach (var role in (actor.Roles ?? []).Order(StringComparer.Ordinal))
                json.WriteStringValue(role);
            json.WriteEndArray();
            if (dimensions is int dimension) json.WriteNumberValue(dimension);
            else json.WriteNullValue();
            if (tool is null) json.WriteNullValue();
            else
            {
                json.WriteStartArray();
                json.WriteStringValue(tool.Name);
                json.WriteStringValue(tool.Description);
                LiteLlmCatalogEntry.Canonical(json, tool.JsonSchema);
                if (tool.ReturnJsonSchema is { } outputSchema) LiteLlmCatalogEntry.Canonical(json, outputSchema);
                else json.WriteNullValue();
                json.WriteEndArray();
            }
            json.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    internal static ReplyEntry CaptureReply(AiPseudonymizationSession session, ProtectedCacheInput input, ChatResponse answer,
        AIFunctionDeclaration? declaration)
    {
        if (answer.Messages is not [var message] || message.Role != ChatRole.Assistant)
            throw LiteLlmDataClassPolicy.Refused("A protected read requires a single assistant response.");
        if (answer.FinishReason == ChatFinishReason.Length)
            throw new LlmException(LlmErrorKind.OutputTruncated, "The protected response was truncated.");
        if (answer.FinishReason == ChatFinishReason.ContentFilter
            || message.AdditionalProperties?.TryGetValue(ZiarnoKeys.Refusal, out var refusal) == true && refusal is true)
            throw new LlmException(LlmErrorKind.ContentFiltered, "Refusal in the protected response.");
        var contents = message.Contents.Where(content => content is not (UsageContent or TextReasoningContent)).ToArray();
        if (declaration is null && contents is [TextContent text] && answer.FinishReason == ChatFinishReason.Stop
            && session.CacheText(text.Text, input) is { } plain)
            return new(plain, null);
        if (contents is not [FunctionCallContent call] || answer.FinishReason != ChatFinishReason.ToolCalls
            || declaration is null || call.Name != declaration.Name || call.InformationalOnly
            || call.Arguments is null || !ToolArguments.IsValidForCapture(declaration, call))
            throw LiteLlmDataClassPolicy.Refused("The response contains neither allowed protected text nor an allowed call.");
        var arguments = ZiarnoJson.SerializeArguments(call.Arguments);
        using var args = JsonDocument.Parse(arguments);
        session.ValidateCacheWire(args.RootElement, input);
        // Markers consist only of ASCII letters and brackets. Inserting a marker does not change the JSON structure.
        return session.CacheText(arguments, input) is { } protectedArgs ? new(protectedArgs, declaration.Name)
            : throw LiteLlmDataClassPolicy.Refused("The protected arguments do not match the current text.");
    }

    private void ThrowIfDisposed()
    {
        lock (_sync)
            ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private object? TryRead(string key)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_byKey.TryGetValue(key, out var item))
                return null;
            if (_time.GetElapsedTime(item.Value.StoredAt) >= _lifetime)
            {
                Remove(item);
                return null;
            }
            _recent.Remove(item);
            _recent.AddLast(item);
            return item.Value.Value;
        }
    }

    private void Store(string key, object value, long bytes)
    {
        bytes += 160;
        lock (_sync)
        {
            if (_disposed || bytes > _byteLimit)
                return;
            if (_byKey.TryGetValue(key, out var prior))
            {
                if (_time.GetElapsedTime(prior.Value.StoredAt) < _lifetime)
                    return;
                Remove(prior);
            }
            while (_recent.First is { } oldest && (bytes > _byteLimit - _bytes || _byKey.Count >= MaxEntries))
                Remove(oldest);
            var first = _recent.Count == 0;
            _byKey.Add(key, _recent.AddLast(new Entry(key, value, bytes, _time.GetTimestamp())));
            _bytes += bytes;
            if (first)
                ScheduleExpiry(_lifetime);
        }
    }

    private void Forget(string key, object value)
    {
        lock (_sync)
            if (_byKey.TryGetValue(key, out var item) && ReferenceEquals(item.Value.Value, value))
                Remove(item);
    }

    private void Expire()
    {
        lock (_sync)
        {
            if (_disposed) return;
            var nextRun = Timeout.InfiniteTimeSpan;
            for (var item = _recent.First; item is not null;)
            {
                var next = item.Next;
                var remaining = _lifetime - _time.GetElapsedTime(item.Value.StoredAt);
                if (remaining <= TimeSpan.Zero) Remove(item);
                else if (nextRun == Timeout.InfiniteTimeSpan || remaining < nextRun) nextRun = remaining;
                item = next;
            }
            ScheduleExpiry(nextRun);
        }
    }

    private void ScheduleExpiry(TimeSpan due)
    {
        var minimum = TimeSpan.FromMilliseconds(1);
        _expiryTimer.Change(due != Timeout.InfiniteTimeSpan && due < minimum ? minimum : due, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _byKey.Clear();
            _recent.Clear();
            _bytes = 0;
        }
        _expiryTimer.Dispose();
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _byKey.Remove(node.Value.Key);
        _recent.Remove(node);
        _bytes -= node.Value.Bytes;
    }

    private sealed record Entry(string Key, object Value, long Bytes, long StoredAt);

    internal sealed record ReplyEntry(ProtectedCacheText Content, string? Tool)
    {
        internal long EstimatedBytes => Content.EstimatedBytes + (long)(Tool?.Length ?? 0) * sizeof(char);

        internal ChatResponse Reply(AiPseudonymizationSession session, ProtectedCacheInput input, string model)
        {
            var value = Content.Bind(input);
            if (Tool is null)
            {
                session.ValidateCacheText(value);
                return new(new ChatMessage(ChatRole.Assistant, value)) { FinishReason = ChatFinishReason.Stop, ModelId = model };
            }
            session.ValidateCacheText(Tool);
            using var document = JsonDocument.Parse(value);
            session.CheckWire(document.RootElement);
            var arguments = document.RootElement.EnumerateObject()
                .ToDictionary(field => field.Name, field => (object?)field.Value.Clone(), StringComparer.Ordinal);
            return new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(Guid.NewGuid().ToString("N"), Tool, arguments)]))
            {
                FinishReason = ChatFinishReason.ToolCalls, ModelId = model,
            };
        }
    }
}

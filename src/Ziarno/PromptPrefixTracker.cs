using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Ziarno.Providers;

namespace Ziarno;

/// <summary>Reasons why the prompt prefix cache was invalidated between consecutive calls of the same conversation.</summary>
[Flags]
public enum PromptPrefixDriftKind
{
    /// <summary>The prefix is fully stable: the current request only appended messages at the end of the conversation.</summary>
    None = 0,

    /// <summary>The system instructions changed (<see cref="ChatOptions.Instructions"/> or messages with the system/developer role).</summary>
    SystemChanged = 1,

    /// <summary>The list, order or definition of tools, the tool mode or the response schema changed.</summary>
    ToolsChanged = 2,

    /// <summary>At least one earlier message of the conversation history changed (before the end of the previous turn).</summary>
    HistoryModified = 4,

    /// <summary>The conversation history became shorter than in the previous turn (e.g. compaction or a sliding window).</summary>
    HistoryTruncated = 8,
}

/// <summary>
/// Leak-free fingerprint of a chat request prefix (SHA-256 hashes only, no conversation content and no PII).
/// It serves to detect early the application bugs that silently destroy the prompt cache (e.g. a dynamic timestamp in the system
/// instructions, a random tool order or overwriting of earlier messages).
/// </summary>
public sealed record PromptPrefixFingerprint
{
    private readonly string[] _messageHashes;

    internal PromptPrefixFingerprint(
        string systemHash,
        string toolsHash,
        string staticPrefixHash,
        string[] messageHashes,
        int toolCount)
    {
        SystemHash = systemHash;
        ToolsHash = toolsHash;
        StaticPrefixHash = staticPrefixHash;
        _messageHashes = messageHashes;
        MessageHashes = messageHashes.Length == 0 ? Array.Empty<string>() : Array.AsReadOnly(messageHashes);
        ToolCount = toolCount;
    }

    /// <summary>SHA-256 hash (lowercase hex) of the system instruction block (<see cref="ChatOptions.Instructions"/> + system/developer messages).</summary>
    public string SystemHash { get; }

    /// <summary>SHA-256 hash (lowercase hex) of the tool declarations, their order, the tool mode and the response format.</summary>
    public string ToolsHash { get; }

    /// <summary>Combined SHA-256 hash of the constant beginning of the request (<see cref="SystemHash"/> + <see cref="ToolsHash"/>).</summary>
    public string StaticPrefixHash { get; }

    /// <summary>SHA-256 hashes of the consecutive non-system messages of the conversation (in sending order).</summary>
    public IReadOnlyList<string> MessageHashes { get; }

    /// <summary>Number of tools in the request.</summary>
    public int ToolCount { get; }

    /// <summary>Number of non-system messages in the request.</summary>
    public int MessageCount => _messageHashes.Length;

    public bool Equals(PromptPrefixFingerprint? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null
            || ToolCount != other.ToolCount
            || _messageHashes.Length != other._messageHashes.Length
            || !string.Equals(SystemHash, other.SystemHash, StringComparison.Ordinal)
            || !string.Equals(ToolsHash, other.ToolsHash, StringComparison.Ordinal)
            || !string.Equals(StaticPrefixHash, other.StaticPrefixHash, StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < _messageHashes.Length; i++)
        {
            if (!string.Equals(_messageHashes[i], other._messageHashes[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(SystemHash, StringComparer.Ordinal);
        hash.Add(ToolsHash, StringComparer.Ordinal);
        hash.Add(StaticPrefixHash, StringComparer.Ordinal);
        hash.Add(ToolCount);
        for (var i = 0; i < _messageHashes.Length; i++)
        {
            hash.Add(_messageHashes[i], StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }
}

/// <summary>Result of comparing two consecutive request fingerprints of the same conversation (<see cref="PromptPrefixTracker.Compare"/>).</summary>
public sealed record PromptPrefixComparison(
    PromptPrefixDriftKind Drift,
    int SharedPrefixMessages,
    int PreviousMessageCount,
    int CurrentMessageCount,
    int? FirstDivergentMessageIndex)
{
    /// <summary>Whether the prefix is fully stable (the same system instructions, the same tools and no changes in earlier history).</summary>
    public bool IsAppendOnly => Drift == PromptPrefixDriftKind.None;

    /// <summary>Concise, leak-free description of the comparison result (no conversation content and no PII).</summary>
    public string Describe()
    {
        var ic = CultureInfo.InvariantCulture;
        if (IsAppendOnly)
        {
            return string.Create(ic, $"stable (shared={SharedPrefixMessages}/{PreviousMessageCount}, current={CurrentMessageCount})");
        }

        var divergence = FirstDivergentMessageIndex is { } idx
            ? string.Create(ic, $", firstDivergent={idx}")
            : "";
        return string.Create(ic, $"drift={Drift} (shared={SharedPrefixMessages}/{PreviousMessageCount}, current={CurrentMessageCount}{divergence})");
    }
}

/// <summary>Result of observing one conversation turn in <see cref="PromptPrefixTracker.Observe"/>.</summary>
public sealed record PromptPrefixObservation(
    int TurnNumber,
    PromptPrefixFingerprint Fingerprint,
    PromptPrefixComparison? Comparison)
{
    /// <summary>Whether prefix drift from the previous turn of this conversation was detected.</summary>
    public bool HasDrift => Comparison is { IsAppendOnly: false };
}

/// <summary>
/// Thread-safe, PII-free observer of prompt prefix stability for conversations.
/// It stores only the SHA-256 hashes of the last fingerprint in a bounded LRU buffer (up to 1024 conversations by default), so an
/// application immediately detects silent invalidation of the prompt cache (e.g. a timestamp in the instructions, unstable tool ordering or
/// rewriting of earlier messages).
/// </summary>
public sealed class PromptPrefixTracker
{
    /// <summary>Default maximum number of conversations remembered at the same time.</summary>
    public const int DefaultMaxConversations = 1024;

    private const int MaxCanonicalJsonDepth = 64;
    private const int MaxNestedContentDepth = 4;

    private readonly Lock _sync = new();
    private readonly int _maxConversations;
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();

    public PromptPrefixTracker(int maxConversations = DefaultMaxConversations)
    {
        if (maxConversations < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConversations), maxConversations, "MaxConversations must be at least 1.");
        }

        _maxConversations = maxConversations;
    }

    /// <summary>Number of conversations currently tracked in the buffer.</summary>
    public int TrackedConversations
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Computes a deterministic, leak-free SHA-256 fingerprint of the request prefix.</summary>
    public static PromptPrefixFingerprint Fingerprint(IEnumerable<ChatMessage> messages, ChatOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(messages);

        using var systemHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (options?.Instructions is { Length: > 0 } instructions)
        {
            AppendToken(systemHasher, "opt_instructions");
            AppendToken(systemHasher, instructions);
        }

        var messageHashes = new List<string>();
        foreach (var message in messages)
        {
            if (message is null)
            {
                continue;
            }

            if (message.Role == ChatRole.System || string.Equals(message.Role.Value, "developer", StringComparison.OrdinalIgnoreCase))
            {
                AppendToken(systemHasher, "sys_msg");
                AppendToken(systemHasher, message.Role.Value.ToLowerInvariant());
                AppendMessageContents(systemHasher, message);
            }
            else
            {
                using var msgHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                AppendToken(msgHasher, message.Role.Value.ToLowerInvariant());
                AppendMessageContents(msgHasher, message);
                messageHashes.Add(ToHex(msgHasher));
            }
        }

        var systemHash = ToHex(systemHasher);

        using var toolsHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var toolCount = AppendToolsAndFormat(toolsHasher, options);
        var toolsHash = ToHex(toolsHasher);

        using var staticHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendToken(staticHasher, systemHash);
        AppendToken(staticHasher, toolsHash);
        var staticPrefixHash = ToHex(staticHasher);

        return new PromptPrefixFingerprint(systemHash, toolsHash, staticPrefixHash, [.. messageHashes], toolCount);
    }

    /// <summary>Compares two consecutive fingerprints of the same conversation and reports the exact reasons for cache invalidation.</summary>
    public static PromptPrefixComparison Compare(PromptPrefixFingerprint previous, PromptPrefixFingerprint current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);

        var drift = PromptPrefixDriftKind.None;
        if (!string.Equals(previous.SystemHash, current.SystemHash, StringComparison.Ordinal))
        {
            drift |= PromptPrefixDriftKind.SystemChanged;
        }

        if (!string.Equals(previous.ToolsHash, current.ToolsHash, StringComparison.Ordinal))
        {
            drift |= PromptPrefixDriftKind.ToolsChanged;
        }

        var minCount = Math.Min(previous.MessageCount, current.MessageCount);
        var shared = 0;
        while (shared < minCount
            && string.Equals(previous.MessageHashes[shared], current.MessageHashes[shared], StringComparison.Ordinal))
        {
            shared++;
        }

        int? firstDivergent = null;
        if (shared < previous.MessageCount)
        {
            firstDivergent = shared;
            if (shared < current.MessageCount)
            {
                drift |= PromptPrefixDriftKind.HistoryModified;
            }

            if (current.MessageCount < previous.MessageCount)
            {
                drift |= PromptPrefixDriftKind.HistoryTruncated;
            }
        }

        return new PromptPrefixComparison(drift, shared, previous.MessageCount, current.MessageCount, firstDivergent);
    }

    /// <summary>
    /// Records the next turn of the conversation <paramref name="conversationKey"/> and compares its prefix with the previous turn.
    /// For the first turn <see cref="PromptPrefixObservation.Comparison"/> is <see langword="null"/>.
    /// </summary>
    public PromptPrefixObservation Observe(string conversationKey, IEnumerable<ChatMessage> messages, ChatOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationKey);
        ArgumentNullException.ThrowIfNull(messages);

        var key = HashConversationKey(conversationKey);
        var current = Fingerprint(messages, options);
        PromptPrefixFingerprint? previous = null;
        int turnNumber;

        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                previous = node.Value.Fingerprint;
                turnNumber = node.Value.TurnNumber + 1;
                node.Value = new Entry(key, turnNumber, current);
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
            else
            {
                turnNumber = 1;
                if (_entries.Count >= _maxConversations && _lru.Last is { } evicted)
                {
                    _entries.Remove(evicted.Value.Key);
                    _lru.RemoveLast();
                }

                var created = new LinkedListNode<Entry>(new Entry(key, turnNumber, current));
                _lru.AddFirst(created);
                _entries[key] = created;
            }
        }

        var comparison = previous is null ? null : Compare(previous, current);
        return new PromptPrefixObservation(turnNumber, current, comparison);
    }

    /// <summary>Returns the last remembered fingerprint of the conversation <paramref name="conversationKey"/>, if it is in the buffer.</summary>
    public bool TryGetLast(string conversationKey, out PromptPrefixFingerprint? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(conversationKey))
        {
            fingerprint = null;
            return false;
        }

        var key = HashConversationKey(conversationKey);
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                fingerprint = node.Value.Fingerprint;
                return true;
            }
        }

        fingerprint = null;
        return false;
    }

    /// <summary>Removes the remembered state of a conversation (e.g. after the session ends or on a GDPR request).</summary>
    public bool Remove(string conversationKey)
    {
        if (string.IsNullOrWhiteSpace(conversationKey))
        {
            return false;
        }

        var key = HashConversationKey(conversationKey);
        lock (_sync)
        {
            if (_entries.Remove(key, out var node))
            {
                _lru.Remove(node);
                return true;
            }
        }

        return false;
    }

    /// <summary>Clears all remembered conversation fingerprints.</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _lru.Clear();
        }
    }

    private static string HashConversationKey(string conversationKey)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(conversationKey.Trim()), digest);
        return Convert.ToHexStringLower(digest);
    }

    private static int AppendToolsAndFormat(IncrementalHash hasher, ChatOptions? options)
    {
        var count = 0;
        if (options?.Tools is { Count: > 0 } tools)
        {
            for (var i = 0; i < tools.Count; i++)
            {
                var tool = tools[i];
                if (tool is null)
                {
                    continue;
                }

                count++;
                switch (tool)
                {
                    case AIFunctionDeclaration fn:
                        AppendToken(hasher, "fn");
                        AppendToken(hasher, fn.Name);
                        AppendToken(hasher, fn.Description);
                        AppendToken(hasher, fn.JsonSchema.ValueKind == JsonValueKind.Undefined ? "" : fn.JsonSchema.GetRawText());
                        if (fn.AdditionalProperties.TryGetValue(ZiarnoKeys.StrictToolPriority, out var prio) && IsTruthy(prio))
                        {
                            AppendToken(hasher, "strict_prio=1");
                        }
                        break;
                    case HostedWebSearchTool:
                        AppendToken(hasher, "hosted_web_search");
                        break;
                    default:
                        AppendToken(hasher, "tool_other");
                        AppendToken(hasher, tool.GetType().FullName ?? tool.GetType().Name);
                        AppendToken(hasher, tool.Name);
                        break;
                }
            }
        }

        AppendToken(hasher, "tool_mode");
        switch (options?.ToolMode)
        {
            case NoneChatToolMode:
                AppendToken(hasher, "none");
                break;
            case AutoChatToolMode:
                AppendToken(hasher, "auto");
                break;
            case RequiredChatToolMode req:
                AppendToken(hasher, "required");
                AppendToken(hasher, req.RequiredFunctionName ?? "*");
                break;
            default:
                AppendToken(hasher, "default");
                break;
        }

        if (options?.AllowMultipleToolCalls is { } multi)
        {
            AppendToken(hasher, multi ? "multi=1" : "multi=0");
        }

        AppendToken(hasher, "format");
        switch (options?.ResponseFormat)
        {
            case ChatResponseFormatJson json:
                AppendToken(hasher, "json");
                AppendToken(hasher, json.SchemaName);
                AppendToken(hasher, json.SchemaDescription);
                AppendToken(hasher, json.Schema is { } schema && schema.ValueKind != JsonValueKind.Undefined ? schema.GetRawText() : "");
                break;
            case ChatResponseFormatText:
                AppendToken(hasher, "text");
                break;
            default:
                AppendToken(hasher, "default");
                break;
        }

        if (options?.AdditionalProperties is { } props)
        {
            if (props.TryGetValue(ZiarnoKeys.StrictTools, out var strict) && TryParseBool(strict, out var strictFlag))
            {
                AppendToken(hasher, strictFlag ? "strict_tools=1" : "strict_tools=0");
            }

            if (props.TryGetValue(ZiarnoKeys.MaxStrictTools, out var maxStrict) && TryParseInt32(maxStrict, out var maxStrictCount))
            {
                AppendToken(hasher, "max_strict_tools");
                AppendToken(hasher, maxStrictCount.ToString(CultureInfo.InvariantCulture));
            }

            if (props.TryGetValue(ZiarnoKeys.StrictToolPriority, out var priorityList))
            {
                var names = ExtractPriorityNames(priorityList);
                if (names.Count > 0)
                {
                    AppendToken(hasher, "strict_priority_list");
                    AppendToken(hasher, names.Count.ToString(CultureInfo.InvariantCulture));
                    for (var i = 0; i < names.Count; i++)
                    {
                        AppendToken(hasher, names[i]);
                    }
                }
            }

            if (props.TryGetValue(ZiarnoKeys.PromptCacheTtl, out var ttl)
                && string.Equals(ZiarnoKeys.AsText(ttl), "1h", StringComparison.OrdinalIgnoreCase))
            {
                AppendToken(hasher, "cache_ttl=1h");
            }
            else if (string.Equals(ZiarnoKeys.AsText(ttl), "off", StringComparison.OrdinalIgnoreCase))
            {
                AppendToken(hasher, "cache_ttl=off");
            }
        }

        return count;
    }

    private static void AppendMessageContents(IncrementalHash hasher, ChatMessage message)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        for (var i = 0; i < message.Contents.Count; i++)
        {
            AppendContent(hasher, message.Contents[i], digest, depth: 0);
        }
    }

    private static void AppendContent(IncrementalHash hasher, AIContent? content, Span<byte> digest, int depth)
    {
        if (content is null)
        {
            return;
        }

        switch (content)
        {
            case UsageContent or ErrorContent or ToolApprovalRequestContent or ToolApprovalResponseContent:
                // Diagnostic metadata and approvals are not sent over the wire to the provider, so they must not cause false drift.
                return;
            case TextContent text:
                AppendToken(hasher, "text");
                AppendToken(hasher, text.Text);
                if (HasCacheBreakpoint(text))
                {
                    AppendToken(hasher, "bp=1");
                }
                break;
            case FunctionCallContent call:
                AppendToken(hasher, "call");
                AppendToken(hasher, call.CallId);
                AppendToken(hasher, call.Name);
                AppendCanonicalArguments(hasher, call.Arguments);
                break;
            case FunctionResultContent result:
                AppendToken(hasher, "result");
                AppendToken(hasher, result.CallId);
                AppendFunctionResultValue(hasher, result.Result, digest, depth);
                if (result.Exception is not null)
                {
                    AppendToken(hasher, "err");
                    AppendToken(hasher, result.Exception.GetType().Name);
                }
                break;
            case DataContent data:
                AppendToken(hasher, "data");
                AppendToken(hasher, data.MediaType);
                SHA256.HashData(data.Data.Span, digest);
                AppendBytes(hasher, digest);
                if (HasCacheBreakpoint(data))
                {
                    AppendToken(hasher, "bp=1");
                }
                break;
            case UriContent uri:
                AppendToken(hasher, "uri");
                AppendToken(hasher, uri.MediaType);
                AppendToken(hasher, uri.Uri.IsAbsoluteUri ? uri.Uri.AbsoluteUri : uri.Uri.ToString());
                if (HasCacheBreakpoint(uri))
                {
                    AppendToken(hasher, "bp=1");
                }
                break;
            case TextReasoningContent reasoning:
                AppendToken(hasher, "reasoning");
                AppendToken(hasher, reasoning.Text);
                AppendToken(hasher, reasoning.ProtectedData);
                break;
            default:
                AppendToken(hasher, "other");
                AppendToken(hasher, content.GetType().FullName ?? content.GetType().Name);
                break;
        }
    }

    private static void AppendFunctionResultValue(IncrementalHash hasher, object? value, Span<byte> digest, int depth)
    {
        switch (value)
        {
            case null:
                AppendToken(hasher, "res_null");
                break;
            case string text:
                AppendToken(hasher, "res_str");
                AppendToken(hasher, text);
                break;
            case TextContent text:
                AppendToken(hasher, "res_str");
                AppendToken(hasher, text.Text);
                break;
            case JsonElement element:
                AppendToken(hasher, "res_json");
                AppendCanonicalJsonElement(hasher, element);
                break;
            case JsonNode node:
                AppendToken(hasher, "res_json");
                AppendCanonicalJsonNode(hasher, node);
                break;
            case AIContent item:
                if (depth >= MaxNestedContentDepth)
                {
                    AppendToken(hasher, "res_depth_limit");
                    break;
                }

                AppendToken(hasher, "res_content");
                AppendContent(hasher, item, digest, depth + 1);
                break;
            case IEnumerable<AIContent> items:
                if (depth >= MaxNestedContentDepth)
                {
                    AppendToken(hasher, "res_depth_limit");
                    break;
                }

                AppendToken(hasher, "res_contents");
                foreach (var item in items)
                {
                    AppendContent(hasher, item, digest, depth + 1);
                }
                break;
            case bool flag:
                AppendToken(hasher, flag ? "res_bool:1" : "res_bool:0");
                break;
            case int number:
                AppendToken(hasher, string.Create(CultureInfo.InvariantCulture, $"res_int:{number}"));
                break;
            case long number:
                AppendToken(hasher, string.Create(CultureInfo.InvariantCulture, $"res_long:{number}"));
                break;
            case double number:
                AppendToken(hasher, string.Create(CultureInfo.InvariantCulture, $"res_dbl:{number:R}"));
                break;
            case float number:
                AppendToken(hasher, string.Create(CultureInfo.InvariantCulture, $"res_flt:{number:R}"));
                break;
            case decimal number:
                AppendToken(hasher, string.Create(CultureInfo.InvariantCulture, $"res_dec:{number}"));
                break;
            default:
                AppendToken(hasher, "res_other");
                AppendToken(hasher, ZiarnoJson.ToolResultToString(value));
                break;
        }
    }

    private static void AppendCanonicalArguments(IncrementalHash hasher, IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            AppendToken(hasher, "{}");
            return;
        }

        using var doc = JsonDocument.Parse(ZiarnoJson.SerializeArguments(arguments));
        AppendCanonicalJsonElement(hasher, doc.RootElement);
    }

    private static void AppendCanonicalJsonElement(IncrementalHash hasher, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            AppendToken(hasher, "");
            return;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonicalElement(writer, element, depth: 0);
        }

        AppendBytes(hasher, buffer.WrittenSpan);
    }

    private static void AppendCanonicalJsonNode(IncrementalHash hasher, JsonNode? node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonicalNode(writer, node, depth: 0);
        }

        AppendBytes(hasher, buffer.WrittenSpan);
    }

    private static void WriteCanonicalElement(Utf8JsonWriter writer, JsonElement element, int depth)
    {
        if (depth >= MaxCanonicalJsonDepth)
        {
            writer.WriteStringValue("__ziarno_max_depth__");
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var props = new List<JsonProperty>();
                foreach (var prop in element.EnumerateObject())
                {
                    props.Add(prop);
                }

                props.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
                writer.WriteStartObject();
                for (var i = 0; i < props.Count; i++)
                {
                    writer.WritePropertyName(props[i].Name);
                    WriteCanonicalElement(writer, props[i].Value, depth + 1);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalElement(writer, item, depth + 1);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteCanonicalNode(Utf8JsonWriter writer, JsonNode? node, int depth)
    {
        if (node is null)
        {
            writer.WriteNullValue();
            return;
        }

        if (depth >= MaxCanonicalJsonDepth)
        {
            writer.WriteStringValue("__ziarno_max_depth__");
            return;
        }

        switch (node)
        {
            case JsonObject obj:
                var entries = new List<KeyValuePair<string, JsonNode?>>(obj.Count);
                foreach (var kv in obj)
                {
                    entries.Add(kv);
                }

                entries.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
                writer.WriteStartObject();
                for (var i = 0; i < entries.Count; i++)
                {
                    writer.WritePropertyName(entries[i].Key);
                    WriteCanonicalNode(writer, entries[i].Value, depth + 1);
                }

                writer.WriteEndObject();
                break;
            case JsonArray arr:
                writer.WriteStartArray();
                for (var i = 0; i < arr.Count; i++)
                {
                    WriteCanonicalNode(writer, arr[i], depth + 1);
                }

                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    private static bool HasCacheBreakpoint(AIContent content) =>
        content.AdditionalProperties?.TryGetValue(ZiarnoKeys.CacheBreakpoint, out var value) == true
        && value is true or JsonElement { ValueKind: JsonValueKind.True };

    private static bool IsTruthy(object? value) => TryParseBool(value, out var flag) && flag;

    private static bool TryParseBool(object? value, out bool flag)
    {
        switch (value)
        {
            case bool b:
                flag = b;
                return true;
            case JsonElement { ValueKind: JsonValueKind.True }:
                flag = true;
                return true;
            case JsonElement { ValueKind: JsonValueKind.False }:
                flag = false;
                return true;
            default:
                if (ZiarnoKeys.AsText(value) is { } text && bool.TryParse(text, out var parsed))
                {
                    flag = parsed;
                    return true;
                }

                flag = false;
                return false;
        }
    }

    private static bool TryParseInt32(object? value, out int result)
    {
        switch (value)
        {
            case int number:
                result = number;
                return true;
            case long number:
                result = (int)Math.Clamp(number, int.MinValue, int.MaxValue);
                return true;
            case JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out var number):
                result = number;
                return true;
            default:
                var text = ZiarnoKeys.AsText(value) ?? value?.ToString();
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    result = parsed;
                    return true;
                }

                result = 0;
                return false;
        }
    }

    private static List<string> ExtractPriorityNames(object? value)
    {
        IEnumerable<string?> names = value switch
        {
            string text => text.Split(','),
            JsonElement { ValueKind: JsonValueKind.String } element => (element.GetString() ?? "").Split(','),
            JsonElement { ValueKind: JsonValueKind.Array } element => element.EnumerateArray()
                .Select(static e => e.ValueKind == JsonValueKind.String ? e.GetString() : null),
            IEnumerable<string> list => list,
            _ => [],
        };

        var result = new List<string>();
        foreach (var name in names)
        {
            if (name?.Trim() is { Length: > 0 } trimmed && !result.Contains(trimmed, StringComparer.Ordinal))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static void AppendToken(IncrementalHash hasher, string? value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? "");
        AppendBytes(hasher, bytes);
    }

    private static void AppendBytes(IncrementalHash hasher, ReadOnlySpan<byte> bytes)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, bytes.Length);
        hasher.AppendData(len);
        if (!bytes.IsEmpty)
        {
            hasher.AppendData(bytes);
        }
    }

    private static string ToHex(IncrementalHash hasher)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        hasher.GetHashAndReset(hash);
        return Convert.ToHexStringLower(hash);
    }

    private readonly record struct Entry(string Key, int TurnNumber, PromptPrefixFingerprint Fingerprint);
}

/// <summary>
/// <see cref="DelegatingChatClient"/> middleware that plugs <see cref="PromptPrefixTracker"/> directly into an <see cref="IChatClient"/>
/// pipeline (regular and streaming). When it detects prefix drift, it invokes an optional callback and writes a leak-free warning to the log
/// (without conversation content or the conversation key).
/// </summary>
public sealed partial class PromptPrefixAuditChatClient : DelegatingChatClient
{
    private readonly PromptPrefixTracker _tracker;
    private readonly Func<IReadOnlyList<ChatMessage>, ChatOptions?, string?> _conversationKeySelector;
    private readonly Action<PromptPrefixObservation>? _onDrift;
    private readonly ILogger? _logger;

    public PromptPrefixAuditChatClient(
        IChatClient innerClient,
        PromptPrefixTracker tracker,
        Func<IReadOnlyList<ChatMessage>, ChatOptions?, string?> conversationKeySelector,
        Action<PromptPrefixObservation>? onDrift = null,
        ILogger? logger = null)
        : base(innerClient)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        ArgumentNullException.ThrowIfNull(conversationKeySelector);
        _tracker = tracker;
        _conversationKeySelector = conversationKeySelector;
        _onDrift = onDrift;
        _logger = logger;
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<ChatResponse>(cancellationToken);
        }

        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        Audit(list, options);
        return base.GetResponseAsync(list, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return StreamCoreAsync(messages, options, cancellationToken);
    }

    private async IAsyncEnumerable<ChatResponseUpdate> StreamCoreAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var list = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        Audit(list, options);
        await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    private void Audit(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        var key = _conversationKeySelector(messages, options);
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var observation = _tracker.Observe(key, messages, options);
        if (observation.Comparison is { IsAppendOnly: false } comparison)
        {
            if (_logger is not null)
            {
                LogPrefixDrift(
                    _logger,
                    observation.TurnNumber,
                    comparison.Drift,
                    comparison.SharedPrefixMessages,
                    comparison.PreviousMessageCount,
                    comparison.CurrentMessageCount,
                    comparison.FirstDivergentMessageIndex);
            }

            _onDrift?.Invoke(observation);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Prompt prefix drift in turn {TurnNumber} ({Drift}; shared messages: {SharedPrefixMessages}/{PreviousMessageCount}, current: {CurrentMessageCount}, first difference: {FirstDivergentMessageIndex}); the prompt cache may be invalidated.")]
    private static partial void LogPrefixDrift(
        ILogger logger,
        int turnNumber,
        PromptPrefixDriftKind drift,
        int sharedPrefixMessages,
        int previousMessageCount,
        int currentMessageCount,
        int? firstDivergentMessageIndex);
}

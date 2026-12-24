using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Explicit Vertex context cache (<c>cachedContents</c>) for long instructions and tool definitions: created once per (model, prefix
/// content) with a lifetime, after which requests carry only its name and the conversation. In measurements the implicit Vertex cache gave
/// 2–50% hits; the explicit one is predictable, at the price of storage (billed per hour). Enabled with the provider setting
/// <c>CacheInstructionsAboveChars</c>. The second kind is a document: a large part marked by the caller
/// (<c>ZiarnoKeys.CacheBreakpoint</c>, e.g. a PDF read in page windows) is cached on the second request with the same file. The first
/// request goes without a cache, so a document read in a single call does not pay for storage.
/// </summary>
internal sealed partial class GeminiContextCache(VertexSettings settings, GoogleAccessTokens tokens, IHttpClientFactory httpClientFactory, ILogger? logger = null)
{
    /// <summary>Marker of a part to cache in a request built by <c>GeminiRequest</c>; never sent to Vertex.</summary>
    public const string DocumentMarker = "ziarno_cache";

    // A smaller prefix does not pay off (and Vertex rejects a cache below a minimum number of tokens).
    private const int MinDocumentChars = 50_000;

    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan NegativeFor = TimeSpan.FromMinutes(10);

    /// <summary>Pause after a failure (timeout, dropped connection). Shorter than after a refusal, because a failure usually passes by itself.</summary>
    private static readonly TimeSpan FailedFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan SeenFor = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, Lazy<Task<Entry>>> _entries = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seenDocuments = new();
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    /// <summary>
    /// Whether the model accepts an explicit context cache (<c>cachedContents</c>). The Gemini 4 family (<c>gemini-4-carbon</c>, <c>gemini-4-argon</c>)
    /// answers <c>/cachedContents</c> with a 400 "does not support explicit context caching" and uses only the implicit cache.
    /// </summary>
    public static bool SupportsExplicitCache(string model) => !GeminiRequest.IsGemini4(model);

    /// <summary>
    /// Replaces the instructions and tools in the request with a reference to a cache (creating it on first use). Returns the cache name,
    /// or null when the prefix is too short, the cache is disabled or it could not be created.
    /// </summary>
    public async Task<string?> ApplyAsync(string model, JsonObject body, CancellationToken cancellationToken)
    {
        if (!SupportsExplicitCache(model) || settings.CacheInstructionsAboveChars is not { } threshold || body["systemInstruction"] is not { } system)
        {
            return null;
        }

        var systemJson = system.ToJsonString();
        var toolsJson = body["tools"]?.ToJsonString();
        var toolConfigJson = body["toolConfig"]?.ToJsonString();
        if (systemJson.Length + (toolsJson?.Length ?? 0) < threshold)
        {
            return null;
        }

        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{model}\u0001{systemJson}\u0001{toolsJson}\u0001{toolConfigJson}")));

        // The prefix is copied before the entry is created: the factory must not read a request that is about to be modified.
        var prefix = new Prefix(system.DeepClone(), body["tools"]?.DeepClone(), body["toolConfig"]?.DeepClone(), null);
        PurgeExpired();
        var entry = await GetOrCreateAsync(key, model, prefix, cancellationToken).ConfigureAwait(false);
        if (entry.Name is not { } name)
        {
            return null;
        }

        // With a cache, the request must not repeat the instructions or tools, because the cache contains them.
        body.Remove("systemInstruction");
        body.Remove("tools");
        body.Remove("toolConfig");
        body["cachedContent"] = name;
        return name;
    }

    /// <summary>
    /// A document marked with <see cref="DocumentMarker"/> in the first message: on the second request with the same prefix (instructions,
    /// tools, message parts up to and including the document) creates a cache and leaves only the rest of the conversation in the request.
    /// Always removes the markers. Returns the cache name or null.
    /// </summary>
    public async Task<string?> ApplyDocumentAsync(string model, JsonObject body, CancellationToken cancellationToken)
    {
        if (body["contents"] is not JsonArray contents || contents.Count == 0 || contents[0] is not JsonObject first
            || first["parts"] is not JsonArray parts)
        {
            return null;
        }

        var marked = -1;
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i] is JsonObject part && part.Remove(DocumentMarker))
            {
                marked = i;
            }
        }

        // Something must remain after the document (a prompt or the rest of the conversation), because Vertex rejects a request with empty "contents".
        if (!SupportsExplicitCache(model) || marked < 0 || body["cachedContent"] is not null || (marked == parts.Count - 1 && contents.Count == 1))
        {
            return null;
        }

        // The key is computed incrementally from the JSON of the parts, without joining or cloning several copies of a large file for every window.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var length = 0L;
        void Add(string? text)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(text ?? ""));
            hash.AppendData([1]);
        }

        Add(model);
        Add(body["systemInstruction"]?.ToJsonString());
        Add(body["tools"]?.ToJsonString());
        Add(body["toolConfig"]?.ToJsonString());
        for (var i = 0; i <= marked; i++)
        {
            var json = parts[i]?.ToJsonString();
            length += json?.Length ?? 0;
            Add(json);
        }

        if (length < MinDocumentChars)
        {
            return null;
        }

        var key = "doc:" + Convert.ToHexStringLower(hash.GetHashAndReset());

        // The first request with a file goes without a cache; only the second one proves that the file comes back. Every use refreshes this
        // marker, so after the cache expires or is invalidated the next request creates a new one right away.
        var now = DateTimeOffset.UtcNow;
        var known = _entries.ContainsKey(key) || (_seenDocuments.TryGetValue(key, out var seen) && seen > now);
        _seenDocuments[key] = now + SeenFor;
        if (!known)
        {
            PurgeSeen(now);
            return null;
        }

        var prefixParts = new JsonArray();
        for (var i = 0; i <= marked; i++)
        {
            prefixParts.AddNode(parts[i]?.DeepClone());
        }

        var prefix = new Prefix(body["systemInstruction"]?.DeepClone(), body["tools"]?.DeepClone(), body["toolConfig"]?.DeepClone(),
            new JsonArray().AddNode(new JsonObject { ["role"] = "user", ["parts"] = prefixParts }));
        PurgeExpired();
        var entry = await GetOrCreateAsync(key, model, prefix, cancellationToken).ConfigureAwait(false);
        if (entry.Name is not { } name)
        {
            return null;
        }

        body.Remove("systemInstruction");
        body.Remove("tools");
        body.Remove("toolConfig");
        var rest = new JsonArray();
        for (var i = marked + 1; i < parts.Count; i++)
        {
            rest.AddNode(parts[i]?.DeepClone());
        }

        if (rest.Count > 0)
        {
            first["parts"] = rest;
        }
        else
        {
            contents.RemoveAt(0);
        }

        body["cachedContent"] = name;
        return name;
    }

    /// <summary>Whether the request has a part marked for the document cache.</summary>
    public static bool HasMarkers(JsonObject body) =>
        body["contents"] is JsonArray contents
        && contents.OfType<JsonObject>().Select(c => c["parts"]).OfType<JsonArray>().SelectMany(p => p).OfType<JsonObject>()
            .Any(part => part.ContainsKey(DocumentMarker));

    /// <summary>Removes the document markers from the request (sending without a cache).</summary>
    public static void StripMarkers(JsonObject body)
    {
        if (body["contents"] is not JsonArray contents)
        {
            return;
        }

        foreach (var part in contents.OfType<JsonObject>().Select(c => c["parts"]).OfType<JsonArray>().SelectMany(p => p).OfType<JsonObject>())
        {
            part.Remove(DocumentMarker);
        }
    }

    private void PurgeSeen(DateTimeOffset now)
    {
        if (_seenDocuments.Count < 256)
        {
            return;
        }

        foreach (var (key, until) in _seenDocuments)
        {
            if (until <= now)
            {
                _seenDocuments.TryRemove(new KeyValuePair<string, DateTimeOffset>(key, until));
            }
        }
    }

    /// <summary>Forgets a cache (e.g. it expired or the provider rejected it); the next request creates a new one.</summary>
    public void Invalidate(string name)
    {
        foreach (var (key, lazy) in _entries)
        {
            if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully && lazy.Value.Result.Name == name)
            {
                _entries.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Removes expired entries, so keys nobody asks for any more do not stay in memory forever.</summary>
    private void PurgeExpired()
    {
        if (_entries.Count < 64)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var (key, lazy) in _entries)
        {
            if (lazy.IsValueCreated && lazy.Value.IsCompleted && (!lazy.Value.IsCompletedSuccessfully || lazy.Value.Result.ValidUntil <= now))
            {
                _entries.TryRemove(new KeyValuePair<string, Lazy<Task<Entry>>>(key, lazy));
            }
        }
    }

    private async Task<Entry> GetOrCreateAsync(string key, string model, Prefix prefix, CancellationToken cancellationToken)
    {
        while (true)
        {
            var lazy = _entries.GetOrAdd(key, _ => new Lazy<Task<Entry>>(() => CreateAsync(model, prefix)));
            Entry entry;
            try
            {
                entry = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded
                && string.Equals(ex.ProviderCode, LlmException.TransportAttemptLimitCode, StringComparison.Ordinal))
            {
                _entries.TryRemove(new KeyValuePair<string, Lazy<Task<Entry>>>(key, lazy));
                throw;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The cache endpoint is silent, drops the connection or returns something unreadable. Without a pause every request would wait for it again.
                var failed = new Entry(null, DateTimeOffset.UtcNow + FailedFor);
                if (_entries.TryUpdate(key, new Lazy<Task<Entry>>(Task.FromResult(failed)), lazy))
                {
                    LogCacheFailed(_logger, model, ex is LlmException llm ? llm.Kind.ToString() : ex.GetType().Name);
                }

                return failed;
            }

            if (entry.ValidUntil > DateTimeOffset.UtcNow)
            {
                return entry;
            }

            // Expired: replace it (only if nobody has replaced it in the meantime) and create a new one.
            _entries.TryRemove(new KeyValuePair<string, Lazy<Task<Entry>>>(key, lazy));
        }
    }

    private async Task<Entry> CreateAsync(string model, Prefix prefix)
    {
        var ttl = Math.Max(120, settings.CacheTtlSeconds);
        var request = new JsonObject
        {
            ["model"] = settings.ModelResource(model),
            ["ttl"] = string.Create(CultureInfo.InvariantCulture, $"{ttl}s"),
        };
        if (prefix.SystemInstruction is { } system)
        {
            request["systemInstruction"] = system.DeepClone();
        }

        if (prefix.Contents is { } contents)
        {
            request["contents"] = contents.DeepClone();
        }
        if (prefix.Tools is { } tools)
        {
            request["tools"] = tools.DeepClone();
        }

        if (prefix.ToolConfig is { } toolConfig)
        {
            request["toolConfig"] = toolConfig.DeepClone();
        }

        var uri = settings.CachedContentsUri;
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        using var message = await settings.CreateRequestAsync(tokens, uri, request.ToJsonString(), CancellationToken.None).ConfigureAwait(false);
        using var response = await ProviderHttp.SendAsync(http, message, settings.HeadersTimeout, settings.ProviderName, model, CancellationToken.None)
            .ConfigureAwait(false);
        var payload = await ProviderHttp.ReadStringAsync(response, settings.HeadersTimeout, settings.ProviderName, model, CancellationToken.None)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // Prefix too short, a model without a cache, or missing permissions: do not try again for a while.
            LogCacheUnavailable(_logger, model, (int)response.StatusCode, ProviderHttp.Shorten(payload));
            return new Entry(null, DateTimeOffset.UtcNow + NegativeFor);
        }

        using var document = JsonDocument.Parse(payload);
        var name = document.RootElement.GetProperty("name").GetString()!;
        LogCacheCreated(_logger, model, name, ttl);
        return new Entry(name, DateTimeOffset.UtcNow + TimeSpan.FromSeconds(ttl) - Margin);
    }

    private sealed record Entry(string? Name, DateTimeOffset ValidUntil);

    private sealed record Prefix(JsonNode? SystemInstruction, JsonNode? Tools, JsonNode? ToolConfig, JsonNode? Contents);

    [LoggerMessage(Level = LogLevel.Information, Message = "Gemini: context cache {Name} for {Model}, lifetime {Ttl} s")]
    private static partial void LogCacheCreated(ILogger logger, string model, string name, int ttl);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Gemini: could not create a context cache for {Model} (HTTP {Status}: {Reason}); no cache for 10 min")]
    private static partial void LogCacheUnavailable(ILogger logger, string model, int status, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Gemini: creating a context cache for {Model} failed ({Error}); no cache for 2 min")]
    private static partial void LogCacheFailed(ILogger logger, string model, string error);
}

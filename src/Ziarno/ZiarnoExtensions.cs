using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Ziarno;

/// <summary>Shortcuts for call settings and for reading Ziarno data from a response.</summary>
public static class ZiarnoExtensions
{
    /// <summary>Reasoning effort for this call (overrides the task setting; the model's lower bound still applies).</summary>
    public static ChatOptions WithReasoning(this ChatOptions options, ReasoningEffort effort)
    {
        ArgumentNullException.ThrowIfNull(options);
        (options.Reasoning ??= new ReasoningOptions()).Effort = effort;
        options.AdditionalProperties?.Remove(ZiarnoKeys.Effort);
        return options;
    }

    /// <summary>
    /// The highest reasoning effort, <c>max</c>: for Anthropic on models with this level (Fable and Mythos 5.x, Opus 5.5, 5,
    /// 4.8, 4.7 and 4.6, Sonnet 5.5, 5 and 4.6, Haiku 5.5); on other Claude models and other providers it corresponds to
    /// <see cref="ReasoningEffort.ExtraHigh"/> (<c>xhigh</c>, or <c>high</c> where it does not exist). <c>max</c> lengthens reasoning and raises the cost.
    /// </summary>
    public static ChatOptions WithMaxEffort(this ChatOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        (options.Reasoning ??= new ReasoningOptions()).Effort = ReasoningEffort.ExtraHigh;
        (options.AdditionalProperties ??= [])[ZiarnoKeys.Effort] = "max";
        return options;
    }

    /// <summary>
    /// Speed mode of the call (<c>fast</c> or <c>standard</c>). <c>fast</c> sends Anthropic <c>speed: "fast"</c> only to models with a fast
    /// mode (others run in standard mode, with a warning in the log); <c>standard</c> means no <c>speed</c> field.
    /// </summary>
    public static ChatOptions WithSpeed(this ChatOptions options, string speed)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(speed);
        (options.AdditionalProperties ??= [])[ZiarnoKeys.Speed] = speed.Trim().ToLowerInvariant();
        return options;
    }

    /// <summary>Prefix cache key (OpenAI <c>prompt_cache_key</c>): calls with the same key hit the cache more often.</summary>
    public static ChatOptions WithPromptCacheKey(this ChatOptions options, string key)
    {
        ArgumentNullException.ThrowIfNull(options);
        (options.AdditionalProperties ??= [])["prompt_cache_key"] = key;
        return options;
    }

    /// <summary>
    /// Prompt cache lifetime for this call (<see cref="ZiarnoKeys.PromptCacheTtl"/>: <c>5m</c>, <c>1h</c>
    /// or <c>off</c>, which means no cache write, for single-use prompts).
    /// For Anthropic, <c>1h</c> sets <c>ttl: "1h"</c> on the <c>cache_control</c> points (useful in long sessions
    /// with pauses above 5 min). <c>OpenAICompatible</c> honors this value when <c>ForwardCacheBreakpoints</c> is enabled.
    /// </summary>
    public static ChatOptions WithPromptCacheTtl(this ChatOptions options, string ttl)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(ttl);
        var normalized = ttl.Trim().ToLowerInvariant();
        if (normalized is not ("5m" or "1h" or "off"))
        {
            throw new ArgumentException($"Unknown cache lifetime '{ttl}': allowed values are '5m', '1h' or 'off'.", nameof(ttl));
        }

        (options.AdditionalProperties ??= [])[ZiarnoKeys.PromptCacheTtl] = normalized;
        return options;
    }

    /// <summary>
    /// Turns the explicit rolling cache point on the conversation history on or off for this call
    /// (<see cref="ZiarnoKeys.CacheConversationPrefix"/>). For Anthropic it places an additional <c>cache_control</c> marker
    /// on the last cacheable block before the current turn (within the limit of 4 points); other providers ignore the key.
    /// </summary>
    public static ChatOptions WithConversationPrefixCaching(this ChatOptions options, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(options);
        (options.AdditionalProperties ??= [])[ZiarnoKeys.CacheConversationPrefix] = enabled;
        return options;
    }

    /// <summary>
    /// Wraps a chat client in <see cref="PromptPrefixAuditChatClient"/>, which monitors the stability of the prompt prefix
    /// between conversation turns. It detects silent cache invalidation without storing conversation content or PII.
    /// </summary>
    public static IChatClient WithPromptPrefixAudit(
        this IChatClient client,
        PromptPrefixTracker tracker,
        Func<IReadOnlyList<ChatMessage>, ChatOptions?, string?> conversationKeySelector,
        Action<PromptPrefixObservation>? onDrift = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        return new PromptPrefixAuditChatClient(client, tracker, conversationKeySelector, onDrift, logger);
    }

    /// <summary>
    /// Stable user pseudonym for the provider's safety systems (OpenAI <c>safety_identifier</c>). Pass a hash
    /// (for example HMAC), not an e-mail address or a database identifier.
    /// </summary>
    public static ChatOptions WithSafetyIdentifier(this ChatOptions options, string identifier)
    {
        ArgumentNullException.ThrowIfNull(options);
        (options.AdditionalProperties ??= [])["safety_identifier"] = identifier;
        return options;
    }

    /// <summary>
    /// Cost of the call according to the configured pricing. Null when it is not known: the model has no pricing, the rounds were settled in different
    /// currencies, or a cancelled attempt of a hedged call was still closing. A response from a cache still has the cost of the call that made it.
    /// </summary>
    public static decimal? GetCost(this ChatResponse response) =>
        response.AdditionalProperties?.TryGetValue(ZiarnoKeys.Cost, out var value) != true ? null
        : value is decimal cost ? cost
        : value is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } saved && saved.TryGetDecimal(out var read) ? read
        : null;

    /// <summary>Currency of <see cref="GetCost(ChatResponse)"/>, for example <c>USD</c>; null when the cost is not known.</summary>
    public static string? GetCurrency(this ChatResponse response) =>
        response.GetCost() is not null && response.AdditionalProperties!.TryGetValue(ZiarnoKeys.Currency, out var value) ? ZiarnoKeys.AsText(value) : null;

    /// <summary>Configured alias of the model that answered (the fallback after a failover).</summary>
    public static string? GetModelAlias(this ChatResponse response) =>
        response.AdditionalProperties?.TryGetValue(ZiarnoKeys.Model, out var value) == true ? ZiarnoKeys.AsText(value) : null;

    /// <summary>
    /// Reads the phase of an assistant message (<see cref="ZiarnoKeys.MessagePhase"/>, for example <c>commentary</c> or <c>final_answer</c>),
    /// also after the history is deserialized from JSON (<see cref="System.Text.Json.JsonElement"/>). Null when no phase was given.
    /// </summary>
    public static string? GetMessagePhase(this TextContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return content.AdditionalProperties?.TryGetValue(ZiarnoKeys.MessagePhase, out var value) == true
            ? ZiarnoKeys.AsText(value)
            : null;
    }

    /// <summary>Whether the provider executed the response in fast mode (<c>usage.speed == "fast"</c>).</summary>
    public static bool IsFastSpeed(this ChatResponse response) =>
        (response.AdditionalProperties?.TryGetValue(ZiarnoKeys.Speed, out var value) == true
            && string.Equals(ZiarnoKeys.AsText(value), "fast", StringComparison.OrdinalIgnoreCase))
        || (response.Usage?.AdditionalCounts?.TryGetValue(ZiarnoKeys.FastSpeed, out var count) == true && count > 0);

    /// <summary>
    /// Conversation compaction in this call: whether the request was sent with a summary, the token estimate before and after, and the cost
    /// of the summary. Null for a task without <c>Compaction</c>.
    /// </summary>
    public static Compaction.CompactionInfo? GetCompaction(this ChatResponse response) =>
        Compaction.CompactionInfo.ReadFrom(response.AdditionalProperties);

    /// <summary>Diagnostic description of the effective route of a chat task, without an exception for an unknown task.</summary>
    public static bool TryDescribeRoute(this IZiarno ai, string task, [NotNullWhen(true)] out EffectiveTaskRoute? route)
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentNullException.ThrowIfNull(task);
        if (ai.TryRoute(task, out var matched))
        {
            route = ai.DescribeRoute(matched.Task);
            return true;
        }

        route = null;
        return false;
    }

    /// <summary>Route of a speech synthesis task, without an exception for an unknown task.</summary>
    public static bool TryTextToSpeechRoute(this IZiarno ai, string task, [NotNullWhen(true)] out TextToSpeechTaskRoute? route)
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentNullException.ThrowIfNull(task);
        if (FindName(ai.TextToSpeechTasks, task) is { } matched)
        {
            route = ai.TextToSpeechRoute(matched);
            return true;
        }

        route = null;
        return false;
    }

    /// <summary>Route of a speech transcription task, without an exception for an unknown task.</summary>
    public static bool TrySpeechToTextRoute(this IZiarno ai, string task, [NotNullWhen(true)] out SpeechToTextTaskRoute? route)
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentNullException.ThrowIfNull(task);
        if (FindName(ai.SpeechToTextTasks, task) is { } matched)
        {
            route = ai.SpeechToTextRoute(matched);
            return true;
        }

        route = null;
        return false;
    }

    /// <summary>Route of a realtime voice task, without an exception for an unknown task.</summary>
    public static bool TryRealtimeRoute(this IZiarno ai, string task, [NotNullWhen(true)] out RealtimeTaskRoute? route)
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentNullException.ThrowIfNull(task);
        if (FindName(ai.RealtimeTasks, task) is { } matched)
        {
            route = ai.RealtimeRoute(matched);
            return true;
        }

        route = null;
        return false;
    }

    /// <summary>Route of an image task, without an exception for an unknown task.</summary>
    public static bool TryImagesRoute(this IZiarno ai, string task, [NotNullWhen(true)] out ImageTaskRoute? route)
    {
        ArgumentNullException.ThrowIfNull(ai);
        ArgumentNullException.ThrowIfNull(task);
        if (FindName(ai.ImageTasks, task) is { } matched)
        {
            route = ai.ImagesRoute(matched);
            return true;
        }

        route = null;
        return false;
    }

    /// <summary>
    /// Whether the chat task exists in the configuration and has at least one model with credentials (a state other than
    /// <see cref="ModelState.NotConfigured"/>). Useful with <see cref="ZiarnoOptions.FailOnMissingCredentials"/> = false.
    /// </summary>
    public static bool IsTaskConfigured(this IZiarno ai, string task) =>
        (ai ?? throw new ArgumentNullException(nameof(ai))).TryRoute(task ?? throw new ArgumentNullException(nameof(task)), out var route)
        && HasConfiguredModel(ai, route.Candidates.Select(c => c.ModelAlias));

    /// <summary>Whether the speech synthesis task exists and has at least one model with credentials.</summary>
    public static bool IsTextToSpeechConfigured(this IZiarno ai, string task) =>
        ai.TryTextToSpeechRoute(task, out var route)
        && HasConfiguredModel(ai, route.Candidates.Select(c => c.ModelAlias));

    /// <summary>Whether the speech transcription task exists and has at least one model with credentials.</summary>
    public static bool IsSpeechToTextConfigured(this IZiarno ai, string task) =>
        ai.TrySpeechToTextRoute(task, out var route)
        && HasConfiguredModel(ai, route.Candidates.Select(c => c.ModelAlias));

    /// <summary>Whether the realtime voice task exists and has at least one model with credentials.</summary>
    public static bool IsRealtimeConfigured(this IZiarno ai, string task) =>
        ai.TryRealtimeRoute(task, out var route)
        && HasConfiguredModel(ai, route.Candidates.Select(c => c.ModelAlias));

    /// <summary>Whether the image task exists and has at least one model with credentials.</summary>
    public static bool IsImagesConfigured(this IZiarno ai, string task) =>
        ai.TryImagesRoute(task, out var route)
        && HasConfiguredModel(ai, route.Candidates.Select(c => c.ModelAlias));

    private static string? FindName(IReadOnlyCollection<string> names, string task)
    {
        foreach (var name in names)
        {
            if (string.Equals(name, task, StringComparison.OrdinalIgnoreCase))
            {
                return name;
            }
        }

        return null;
    }

    private static bool HasConfiguredModel(IZiarno ai, IEnumerable<string> aliases)
    {
        var notConfigured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var status in ai.ModelStatuses())
        {
            if (status.State == ModelState.NotConfigured)
            {
                notConfigured.Add(status.Model);
            }
        }

        foreach (var alias in aliases)
        {
            if (!notConfigured.Contains(alias))
            {
                return true;
            }
        }

        return false;
    }
}

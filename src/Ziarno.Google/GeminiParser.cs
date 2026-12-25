using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Pipeline;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary><c>generateContent</c> response → <see cref="ChatResponse"/> with the whole turn stored for replay in the next round.</summary>
internal static class GeminiParser
{
    private static readonly HashSet<string> SafetyReasons = new(StringComparer.Ordinal)
    {
        "SAFETY", "PROHIBITED_CONTENT", "BLOCKLIST", "SPII", "RECITATION", "IMAGE_RECITATION", "IMAGE_SAFETY", "IMAGE_PROHIBITED_CONTENT",
    };

    public static ChatResponse Parse(JsonElement root, string provider, string model, bool preserveUsagePresence = true)
    {
        var usage = Object(root, "usageMetadata") is { } metadata ? ProfileUsage(metadata, preserveUsagePresence) : null;
        ThrowIfError(root, provider, model, usage);
        try
        {
            return Parse(root, usage, provider, model);
        }
        catch (Exception ex) when (ex is not LlmException)
        {
            BilledUsage.Attach(ex, usage);   // a part of an unexpected shape was generated and charged for as well
            throw;
        }
    }

    private static ChatResponse Parse(JsonElement root, UsageDetails? usage, string provider, string model)
    {
        var candidate = Candidate(root);
        if (candidate is null)
        {
            // Neither an answer nor a refusal; an empty successful response would hide the failure from retries and failover.
            throw Billed(
                new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the response has no candidate.", provider, model), usage, provider, model);
        }

        var parts = Object(candidate.Value, "content") is { } content && content.TryGetProperty("parts", out var p) && p.ValueKind == JsonValueKind.Array ? p : default;
        var finish = candidate is { } fc ? Str(fc, "finishReason") : null;
        if (IsInterrupted(finish))
        {
            throw Malformed(provider, model, finish, usage);
        }

        var counter = 0;
        var localScope = NewLocalCallScope();
        var contents = new List<AIContent>();
        var hasCalls = false;
        if (parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (Content(part, ref counter, localScope) is { } item)
                {
                    hasCalls |= item is FunctionCallContent;
                    contents.Add(item);
                }
            }
        }

        if (candidate is { } g && Citations(g) is { Count: > 0 } citations)
        {
            contents.Add(new TextContent("") { Annotations = citations });
        }

        Withhold(finish, contents);
        if (candidate is { } s && SearchQueries(s) is { Count: > 0 } queries)
        {
            contents.Add(new WebSearchToolCallContent(SearchCallId(Str(root, "responseId"), localScope)) { Queries = [.. queries] });
        }

        var id = Str(root, "responseId") ?? "gemini-" + Guid.NewGuid().ToString("N");
        var created = Created(root);
        var message = new ChatMessage(ChatRole.Assistant, contents)
        {
            MessageId = id,
            CreatedAt = created,
            AdditionalProperties = Recorded(parts.ValueKind == JsonValueKind.Array ? parts.GetRawText() : "[]", provider, model, SafetyDetails(candidate, finish)),
        };

        return new ChatResponse(message)
        {
            ResponseId = id,
            ModelId = Str(root, "modelVersion") ?? model,
            CreatedAt = created,
            FinishReason = FinishReason(finish, hasCalls, provider, model, usage),
            Usage = usage,
            RawRepresentation = root.Clone(),
        };
    }

    internal static AdditionalPropertiesDictionary Recorded(string partsJson, string provider, string model, ContentFilterDetails? filter = null)
    {
        var properties = new AdditionalPropertiesDictionary
        {
            [GeminiRequest.ContentKey] = partsJson,
            [GeminiRequest.ContentModelKey] = model,
            [GeminiRequest.ContentProviderKey] = provider,
        };
        if (filter is not null)
        {
            properties[ZiarnoKeys.ContentFilter] = filter.ToJson();
        }

        return properties;
    }

    /// <summary>
    /// Safety ratings of a candidate stopped by the filter (<c>finishReason</c> in <see cref="SafetyReasons"/>), and only then, so that
    /// ordinary responses do not carry ratings in the history. Recorded in November 2026: <c>gemini-3.6-flash</c> with
    /// <c>BLOCK_LOW_AND_ABOVE</c> thresholds gives a candidate without content, <c>SAFETY</c>, <c>HARM_CATEGORY_HARASSMENT</c> with <c>blocked: true</c>.
    /// </summary>
    internal static ContentFilterDetails? SafetyDetails(JsonElement? candidate, string? finish) =>
        candidate is { } c && finish is not null && SafetyReasons.Contains(finish)
            ? ContentFilterDetails.FromGemini(c.TryGetProperty("safetyRatings", out var ratings) ? ratings : default, ContentFilterSource.Completion, finish)
            : null;

    /// <summary>
    /// Random component of the local call identifiers of one response. A Gemini <c>functionCall</c> without an <c>id</c> gets the identifier
    /// <c>ziarno-call-{scope}-{n}</c>, unique within the response (counter) and across responses, turns and users (scope), so nothing keyed
    /// by <c>CallId</c> (binding of widget envelopes, journals, UI) confuses calls from different turns. When a turn is replayed, these
    /// identifiers are not sent to Gemini (<see cref="GeminiRequest.LocalCallPrefix"/>); <c>functionResponse</c> is matched by name and order.
    /// </summary>
    internal static string NewLocalCallScope()
    {
        Span<byte> bytes = stackalloc byte[6];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    /// <summary>One response part → MEAI content (thoughts as reasoning, text, function call, file).</summary>
    internal static AIContent? Content(JsonElement part, ref int counter, string localScope)
    {
        var isThought = part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True;
        if (Str(part, "text") is { } text)
        {
            if (isThought)
            {
                return text.Length > 0 ? new TextReasoningContent(text) : null;
            }

            return text.Length > 0 ? new TextContent(text) : null;
        }

        if (Object(part, "functionCall") is { } call)
        {
            counter++;
            var id = Str(call, "id") ?? GeminiRequest.LocalCallPrefix + localScope + "-" + counter.ToString(CultureInfo.InvariantCulture);
            var args = call.TryGetProperty("args", out var a) ? a : default;
            return ZiarnoJson.CreateFunctionCall(id, Str(call, "name") ?? "", args);
        }

        if (part.TryGetProperty("inlineData", out var inline) && Str(inline, "data") is { } data && Str(inline, "mimeType") is { } mime)
        {
            return new DataContent(Convert.FromBase64String(data), mime);
        }

        return null;
    }

    internal static List<AIAnnotation>? Citations(JsonElement candidate)
    {
        if (Object(candidate, "groundingMetadata") is not { } grounding
            || !grounding.TryGetProperty("groundingChunks", out var chunks)
            || chunks.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<AIAnnotation>? citations = null;
        foreach (var chunk in chunks.EnumerateArray())
        {
            if (Object(chunk, "web") is { } web && Str(web, "uri") is { } uri && Uri.TryCreate(uri, UriKind.Absolute, out var url))
            {
                (citations ??= []).Add(new CitationAnnotation { Url = url, Title = Str(web, "title"), ToolName = "google_search" });
            }
        }

        return citations;
    }

    /// <summary>Prefix of a Google search identifier; Gemini does not assign one, so Ziarno does.</summary>
    internal const string SearchCallPrefix = "google_search-";

    /// <summary>Search identifier of one response: from <c>responseId</c>, or without it from the random scope of the response.</summary>
    internal static string SearchCallId(string? responseId, string localScope) => SearchCallPrefix + (responseId ?? localScope);

    /// <summary>
    /// Google search queries from <c>groundingMetadata.webSearchQueries</c>. They are present also when the model searched but gave no sources
    /// (no <c>groundingChunks</c>; recorded in November 2026: Gemini 3.8 Flash searched and immediately called a tool), so the search signal
    /// must not depend on citations. Null means no search in this chunk.
    /// </summary>
    internal static List<string>? SearchQueries(JsonElement candidate)
    {
        if (Object(candidate, "groundingMetadata") is not { } grounding
            || !grounding.TryGetProperty("webSearchQueries", out var queries)
            || queries.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string>? result = null;
        foreach (var query in queries.EnumerateArray())
        {
            if (query.ValueKind == JsonValueKind.String && query.GetString() is { Length: > 0 } text && result?.Contains(text) != true)
            {
                (result ??= []).Add(text);
            }
        }

        return result;
    }

    internal static UsageDetails Usage(JsonElement usage)
    {
        var prompt = Long(usage, "promptTokenCount") ?? 0;
        var toolPrompt = Long(usage, "toolUsePromptTokenCount") ?? 0;
        var candidates = Long(usage, "candidatesTokenCount") ?? 0;
        var thoughts = Long(usage, "thoughtsTokenCount") ?? 0;
        return WithAudio(usage, new UsageDetails
        {
            // Gemini counts thoughts separately from the answer; they are billed as output (MEAI convention: output includes reasoning).
            InputTokenCount = prompt + toolPrompt,
            OutputTokenCount = candidates + thoughts,
            ReasoningTokenCount = thoughts,
            CachedInputTokenCount = Long(usage, "cachedContentTokenCount"),
            TotalTokenCount = Long(usage, "totalTokenCount"),
        });
    }

    /// <summary>Audio in the prompt has its own rate, so its tokens are given separately; the rest of the input counts as text.</summary>
    private static UsageDetails WithAudio(JsonElement usage, UsageDetails result)
    {
        if (GeminiTextToSpeechClient.Modality(usage, "promptTokensDetails", "AUDIO") is > 0 and var audio && audio <= result.InputTokenCount)
        {
            result.InputAudioTokenCount = audio;
            if (GeminiTextToSpeechClient.Modality(usage, "cacheTokensDetails", "AUDIO") is > 0 and var cached && result.CachedInputTokenCount is > 0 and var allCached)
            {
                (result.AdditionalCounts ??= [])[ZiarnoKeys.CachedAudioInputTokens] = Math.Min(cached, Math.Min(audio, allCached));
            }
        }

        return result;
    }

    // The chat profile is separate: Speech/Images keep their own Usage and settlement rules.
    internal static UsageDetails ChatUsage(JsonElement usage)
    {
        var prompt = ChatCount(usage, "promptTokenCount");
        var tool = ChatOptionalCount(usage, "toolUsePromptTokenCount");
        var thoughts = ChatOptionalCount(usage, "thoughtsTokenCount");

        // Google leaves out a counter equal to zero (a turn that ended while thinking); the total tells it from an unknown one.
        var candidate = ChatCount(usage, "candidatesTokenCount")
            ?? (!usage.TryGetProperty("candidatesTokenCount", out _) && ChatSum(ChatSum(prompt, tool), thoughts) is { } rest && rest == ChatCount(usage, "totalTokenCount") ? 0 : null);
        var result = new UsageDetails
        {
            InputTokenCount = ChatSum(prompt, tool), OutputTokenCount = ChatSum(candidate, thoughts),
            ReasoningTokenCount = thoughts, CachedInputTokenCount = ChatCount(usage, "cachedContentTokenCount"),
            TotalTokenCount = ChatCount(usage, "totalTokenCount"),
        };
        return PreserveChatLowerBounds(WithAudio(usage, result), ChatKnown(prompt, tool), ChatKnown(candidate, thoughts), result.CachedInputTokenCount ?? 0);
    }

    internal static UsageDetails? ProfileUsage(JsonElement usage, bool preserveUsagePresence) =>
        preserveUsagePresence ? usage.ValueKind == JsonValueKind.Object ? ChatUsage(usage) : null : Usage(usage);

    internal static UsageDetails PreserveChatLowerBounds(UsageDetails? usage, long input, long output, long cached)
    {
        usage ??= new();
        if (input > (usage.InputTokenCount ?? 0))
            (usage.AdditionalCounts ??= [])["ziarno.internal.chat_known_input_tokens"] = input;
        if (output > (usage.OutputTokenCount ?? 0))
            (usage.AdditionalCounts ??= [])["ziarno.internal.chat_known_output_tokens"] = output;
        if (cached > (usage.CachedInputTokenCount ?? 0))
            (usage.AdditionalCounts ??= [])["ziarno.internal.chat_known_cached_input_tokens"] = cached;
        return usage;
    }

    internal static long ChatKnown(UsageDetails? usage, string key, long? value) =>
        Math.Max(value ?? 0, usage?.AdditionalCounts?.TryGetValue(key, out var known) == true ? known : 0);

    private static long? ChatCount(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var count) && count >= 0 ? count : null;

    private static long? ChatOptionalCount(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && !obj.TryGetProperty(name, out _) ? 0 : ChatCount(obj, name);

    private static long? ChatSum(long? left, long? right) =>
        left is { } l && right is { } r && r <= long.MaxValue - l ? l + r : null;

    private static long ChatKnown(long? left, long? right) =>
        (right ?? 0) > long.MaxValue - (left ?? 0) ? long.MaxValue : (left ?? 0) + (right ?? 0);

    /// <summary>Whether <c>finishReason</c> is a content filter refusal (also for images: <c>IMAGE_SAFETY</c>).</summary>
    internal static bool IsSafety(string? finish) => finish is not null && SafetyReasons.Contains(finish);

    internal static ChatFinishReason FinishReason(string? finish, bool hasCalls, string provider, string model, UsageDetails? usage) => finish switch
    {
        // The output limit ended a response that contains calls: the last call or the set of calls may be incomplete, so none may run.
        // The provider bills the rejected response, so the exception carries its usage to the cost record and the budget.
        "MAX_TOKENS" when hasCalls => throw BilledUsage.Attach(new LlmException(
            LlmErrorKind.OutputTruncated,
            $"{provider} ({model}): the response was truncated by the output limit (MAX_TOKENS) in the middle of a tool call; increase MaxOutputTokens.",
            provider,
            model), usage),
        "MAX_TOKENS" => ChatFinishReason.Length,
        { } reason when SafetyReasons.Contains(reason) => ChatFinishReason.ContentFilter,
        "STOP" when hasCalls => ChatFinishReason.ToolCalls,

        // Only STOP says that the turn is complete; after any other reason, or without one, the calls may be cut off or not meant to run.
        _ when hasCalls => throw Billed(new LlmException(
            LlmErrorKind.ServerError,
            $"{provider} ({model}): a response with a tool call is not complete (finishReason {finish ?? "none"}).", provider, model, providerCode: finish),
            usage, provider, model),
        null or "STOP" or "FINISH_REASON_UNSPECIFIED" => ChatFinishReason.Stop,
        _ => new ChatFinishReason(finish),   // not known here, so not presented as a complete answer
    };

    /// <summary>The calls of a turn stopped by a filter stay in the content, so the stored turn still matches it, but only as information.</summary>
    internal static void Withhold(string? finish, IEnumerable<AIContent> contents)
    {
        if (IsSafety(finish))
        {
            foreach (var call in contents.OfType<FunctionCallContent>())
            {
                call.InformationalOnly = true;
            }
        }
    }

    /// <summary>An error or a blocked prompt instead of an answer; <paramref name="usage"/> is what the same message reported.</summary>
    internal static void ThrowIfError(JsonElement root, string provider, string model, UsageDetails? usage = null)
    {
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            // Same classification as for an HTTP response: 429 limits (daily → QuotaExhausted with QuotaResetAt, per-minute → retryDelay),
            // billing, invalid key, context too long.
            var code = Long(error, "code") is { } c ? (int)c : 500;
            throw BilledUsage.Attach(GoogleErrors.FromHttp(code, null, root.GetRawText(), provider, model), usage);
        }

        if (root.TryGetProperty("promptFeedback", out var feedback) && Str(feedback, "blockReason") is { } block)
        {
            throw BilledUsage.Attach(new LlmException(
                LlmErrorKind.ContentFiltered,
                $"{provider} ({model}): the request was blocked by the Google safety filter ({block}).",
                provider,
                model,
                providerCode: block)
            {
                // Input ratings in the same shape as the candidate's safetyRatings.
                ContentFilter = ContentFilterDetails.FromGemini(
                    feedback.TryGetProperty("safetyRatings", out var ratings) ? ratings : default, ContentFilterSource.Prompt, block),
            }, usage);
        }
    }

    /// <summary>Generation stopped without the full content, so this is not a finished response.</summary>
    internal static bool IsInterrupted([NotNullWhen(true)] string? finish) => finish is "MALFORMED_FUNCTION_CALL" or "MALFORMED_RESPONSE" or "OTHER"
        or "UNEXPECTED_TOOL_CALL" or "TOO_MANY_TOOL_CALLS" or "MISSING_THOUGHT_SIGNATURE";

    /// <summary>
    /// Gemini sometimes breaks the syntax of a function call; this is a transient error and a retry usually succeeds. The same applies to
    /// <c>MALFORMED_RESPONSE</c> and <c>OTHER</c>: generation stopped without the full content, so this is not a finished response.
    /// </summary>
    internal static LlmException Malformed(string provider, string model, string finish, UsageDetails? usage) =>
        Billed(new LlmException(LlmErrorKind.ServerError, finish == "MALFORMED_FUNCTION_CALL"
                ? $"{provider} ({model}): the model returned an invalid function call (MALFORMED_FUNCTION_CALL)."
                : $"{provider} ({model}): the model stopped before the end of the response (finishReason: {finish}).",
            provider, model, providerCode: finish), usage, provider, model);

    private static LlmException Billed(LlmException error, UsageDetails? usage, string provider, string model)
    {
        // The provider counted this response and a retry drops the exception, so the usage of every attempt goes to the cost layer separately.
        var attempt = usage is null ? null : ProviderUsageProgress.BeginInvocation(provider, model);
        attempt?.BeginHttp().Update(usage!, null, completed: true);

        // Without the chat cost layer (transcription) the exception carries the usage, and SpeechRunner takes it from there.
        return attempt is null ? BilledUsage.Attach(error, usage) : error;
    }

    internal static JsonElement? Candidate(JsonElement root) =>
        root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0
            ? candidates[0]
            : null;

    internal static DateTimeOffset? Created(JsonElement root) =>
        Str(root, "createTime") is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created)
            ? created
            : null;

    /// <summary>The object in a field; null also for a JSON <c>null</c>, which some proxies write for a missing field.</summary>
    internal static JsonElement? Object(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    internal static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static long? Long(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : null;
}

/// <summary>
/// The <c>streamGenerateContent?alt=sse</c> stream: every chunk is a fragment of the response. Text, thoughts and files are emitted
/// immediately, parts are collected in order for the stored turn, and after the end of the stream <see cref="Complete"/> gives the function
/// calls (only the finish reason says whether they are complete), usage, finish reason and the stored turn.
/// All updates share one <c>MessageId</c>, so <c>ToChatResponse()</c> joins them into one message.
/// </summary>
internal sealed class GeminiStreamState(string provider, string model, bool preserveUsagePresence = true)
{
    private readonly JsonArray _parts = [];
    private readonly List<AIAnnotation> _citations = [];
    private readonly List<string> _queries = [];
    private string? _searchCallId;
    private string? _messageId;
    private string? _responseId;
    private string? _modelVersion;
    private DateTimeOffset? _created;
    private string? _finish;
    private UsageDetails? _usage;
    private JsonElement? _reported;
    private long _knownInput, _knownOutput, _knownCached;
    private readonly List<FunctionCallContent> _calls = [];
    private int _counter;
    private readonly string _localCallScope = GeminiParser.NewLocalCallScope();
    private ContentFilterDetails? _filter;

    /// <summary>Usage reported so far, at least the highest counters seen; <see cref="Complete"/> emits the final one.</summary>
    internal UsageDetails? Received => _usage is null ? null : GeminiParser.PreserveChatLowerBounds(new()
    {
        // A part of a counter (thoughts without the answer) is only its lower bound when a total can tell the rest.
        InputTokenCount = _usage is { InputTokenCount: null, TotalTokenCount: not null } ? null : Known(_usage.InputTokenCount, _knownInput),
        OutputTokenCount = _usage is { OutputTokenCount: null, TotalTokenCount: not null } ? null : Known(_usage.OutputTokenCount, _knownOutput),
        CachedInputTokenCount = Known(_usage.CachedInputTokenCount, _knownCached), ReasoningTokenCount = _usage.ReasoningTokenCount,
        TotalTokenCount = _usage.TotalTokenCount,

        // Audio has a rate of its own, also in a stream that breaks.
        InputAudioTokenCount = _usage.InputAudioTokenCount,
        AdditionalCounts = _usage.AdditionalCounts?.TryGetValue(ZiarnoKeys.CachedAudioInputTokens, out var cachedAudio) == true
            ? new() { [ZiarnoKeys.CachedAudioInputTokens] = cachedAudio } : null,
    }, _knownInput, _knownOutput, _knownCached);

    private static long? Known(long? last, long highest) => last is null && highest == 0 ? null : Math.Max(last ?? 0, highest);

    /// <summary>The usage fields known so far: one reported later wins, one that is missing there keeps its earlier value.</summary>
    private JsonElement Merged(JsonElement later)
    {
        static bool Lacks(JsonElement usage, string name) => !usage.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;
        if (_reported is { } earlier && earlier.EnumerateObject().Any(f => Lacks(later, f.Name) && f.Value.ValueKind != JsonValueKind.Null))
        {
            var fields = JsonNode.Parse(later.GetRawText())!.AsObject();
            foreach (var field in earlier.EnumerateObject().Where(f => Lacks(later, f.Name)))
            {
                fields[field.Name] = JsonNode.Parse(field.Value.GetRawText());
            }

            using var merged = JsonDocument.Parse(fields.ToJsonString());
            _reported = merged.RootElement.Clone();
        }
        else
        {
            _reported = later.Clone();
        }

        return _reported.Value;
    }

    public IEnumerable<ChatResponseUpdate> Apply(string data)
    {
        if (data.Length == 0 || data[0] != '{')
        {
            return [];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data);
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("a stream chunk", data.Length, ex, provider, model);
        }

        using (document)
        {
            var root = document.RootElement;
            _responseId = GeminiParser.Str(root, "responseId") ?? _responseId;
            _modelVersion = GeminiParser.Str(root, "modelVersion") ?? _modelVersion;
            _created ??= GeminiParser.Created(root);
            var reported = false;
            if (GeminiParser.Object(root, "usageMetadata") is { } usage)
            {
                reported = true;
                usage = Merged(usage);
                if (!preserveUsagePresence)
                {
                    _usage = GeminiParser.Usage(usage);
                }
                else
                {
                    var next = GeminiParser.ProfileUsage(usage, preserveUsagePresence: true);
                    _knownInput = Math.Max(_knownInput, GeminiParser.ChatKnown(next, "ziarno.internal.chat_known_input_tokens", next?.InputTokenCount));
                    _knownOutput = Math.Max(_knownOutput, GeminiParser.ChatKnown(next, "ziarno.internal.chat_known_output_tokens", next?.OutputTokenCount));
                    _knownCached = Math.Max(_knownCached, GeminiParser.ChatKnown(next, "ziarno.internal.chat_known_cached_input_tokens", next?.CachedInputTokenCount));
                    _usage = GeminiParser.PreserveChatLowerBounds(next, _knownInput, _knownOutput, _knownCached);
                }
            }

            GeminiParser.ThrowIfError(root, provider, model, reported ? _usage : null);
            if (GeminiParser.Candidate(root) is not { } candidate)
            {
                return [];
            }

            // A later chunk does not make a turn that was cut off or blocked a complete one.
            if (GeminiParser.Str(candidate, "finishReason") is { Length: > 0 } and not "FINISH_REASON_UNSPECIFIED" and var finish
                && (finish != "STOP" || _finish is null))
            {
                _finish = finish;
            }

            // A chunk that repeats the reason without ratings does not erase the ratings from an earlier chunk.
            if (GeminiParser.SafetyDetails(candidate, _finish) is { } filter && (filter.Categories.Count > 0 || _filter is null))
            {
                _filter = filter;
            }
            if (GeminiParser.Citations(candidate) is { } citations)
            {
                _citations.AddRange(citations);
            }

            var contents = new List<AIContent>();
            if (GeminiParser.Object(candidate, "content") is { } content && content.TryGetProperty("parts", out var parts)
                && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    _parts.AddNode(JsonNode.Parse(part.GetRawText()));
                    if (GeminiParser.Content(part, ref _counter, _localCallScope) is { } item)
                    {
                        if (item is FunctionCallContent call)
                        {
                            _calls.Add(call);
                        }
                        else
                        {
                            contents.Add(item);
                        }
                    }
                }
            }

            if (GeminiParser.SearchQueries(candidate) is { } queries && queries.Where(q => !_queries.Contains(q)).ToList() is { Count: > 0 } added)
            {
                // The search is emitted when Gemini reports it (usually in the last chunk, with no separate start event), after the parts of that
                // chunk, so the answer text stays one content after ToChatResponse(), as without streaming. New queries from later chunks use the
                // same identifier, and MEAI merges them into one call.
                _queries.AddRange(added);
                contents.Add(new WebSearchToolCallContent(_searchCallId ??= GeminiParser.SearchCallId(_responseId, _localCallScope)) { Queries = added });
            }

            return contents.Count > 0 ? [Update(contents)] : [];
        }
    }

    /// <summary>Last update after the end of the stream; throws when the stream broke off before the end of the response.</summary>
    public ChatResponseUpdate Complete()
    {
        if (_finish is null)
        {
            throw BilledUsage.Interrupted(
                new LlmException(LlmErrorKind.Unavailable, $"{provider} ({model}): the stream ended before the response was complete.", provider, model), Received);
        }

        if (GeminiParser.IsInterrupted(_finish))
        {
            throw GeminiParser.Malformed(provider, model, _finish, _usage);
        }

        var contents = new List<AIContent>(_calls);
        GeminiParser.Withhold(_finish, contents);
        if (_usage is not null)
        {
            contents.Add(new UsageContent(_usage));
        }

        if (_citations.Count > 0)
        {
            contents.Add(new TextContent("") { Annotations = [.. _citations] });
        }

        var update = Update(contents);
        update.FinishReason = GeminiParser.FinishReason(_finish, _calls.Count > 0, provider, model, _usage);
        update.AdditionalProperties = GeminiParser.Recorded(_parts.ToJsonString(), provider, model, _filter);
        return update;
    }

    private ChatResponseUpdate Update(IList<AIContent> contents) => new(ChatRole.Assistant, contents)
    {
        ResponseId = _responseId,
        MessageId = _messageId ??= _responseId ?? "gemini-" + Guid.NewGuid().ToString("N"),
        ModelId = _modelVersion ?? model,
        CreatedAt = _created,
    };
}

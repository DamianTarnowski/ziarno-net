using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Anthropic;

/// <summary>Messages API response content (blocks) → MEAI contents, plus the stored blocks to replay in the next round.</summary>
internal static class AnthropicParser
{
    private static readonly HashSet<string> ReplayTypes = new(StringComparer.Ordinal)
    {
        "text", "thinking", "redacted_thinking", "tool_use", "server_tool_use", "web_search_tool_result", "web_fetch_tool_result",

        // The newer web search filters its results in code, and the search calls name the code that made them.
        "code_execution_tool_result", "bash_code_execution_tool_result", "text_editor_code_execution_tool_result",
    };

    /// <summary>
    /// Marker in a <c>tool_use</c> block (in memory only, never in a request): the arguments must not be used, because the block was cut off
    /// before its end or the arguments JSON is unreadable. The value is the raw argument text from the model; the block's <c>input</c> stays a
    /// valid object (needed to replay the turn: the API rejects unknown fields and an <c>input</c> that is not an object), and
    /// <see cref="ReplayBlocks"/> removes the marker. From a marked block <see cref="Content"/> creates a call with <c>Exception</c> and
    /// <see cref="ZiarnoKeys.RawToolArguments"/>, the same way for a stream and for a response assembled from segments.
    /// </summary>
    internal const string UnreadableInputKey = "ziarno_unreadable_input";

    /// <summary>
    /// Blocks to replay: without <c>fallback</c> blocks, empty texts and citations in text (the API accepts text without them), and
    /// after a server-side fallback, without the blocks (other than text) of the model that refused, i.e. those before the last switch.
    /// </summary>
    public static JsonArray ReplayBlocks(IReadOnlyList<JsonObject> blocks)
    {
        var replay = new JsonArray();
        foreach (var block in TurnBlocks(blocks))
        {
            var type = Str(block["type"]) ?? "";
            if (!ReplayTypes.Contains(type))
            {
                continue;
            }

            var copy = (JsonObject)block.DeepClone();
            copy.Remove(UnreadableInputKey);
            if (type == "text")
            {
                if (string.IsNullOrEmpty(Str(copy["text"])))
                {
                    continue;
                }

                copy.Remove("citations");
            }

            replay.AddNode(copy);
        }

        return replay;
    }

    /// <summary>
    /// The blocks that belong to the turn. After a server-side fallback in a stream, the content still holds what the refusing model wrote:
    /// the next model continues only from the text and does not read the rest, so a call from before the last switch must neither run nor be
    /// sent back (Anthropic documentation, "Send the turn back").
    /// </summary>
    internal static IEnumerable<JsonObject> TurnBlocks(IReadOnlyList<JsonObject> blocks)
    {
        var lastFallback = blocks.Count - 1;
        while (lastFallback >= 0 && Str(blocks[lastFallback]["type"]) != "fallback")
        {
            lastFallback--;
        }

        return blocks.Where((block, i) => i > lastFallback || Str(block["type"]) == "text");
    }

    /// <summary>One block → MEAI content (text with citations, thinking with a signature, tool call).</summary>
    public static AIContent? Content(JsonObject block) => Str(block["type"]) switch
    {
        "text" when Str(block["text"]) is { Length: > 0 } text => new TextContent(text) { Annotations = Citations(block["citations"] as JsonArray) },
        "thinking" => new TextReasoningContent(Str(block["thinking"])) { ProtectedData = Str(block["signature"]) },
        "redacted_thinking" => new TextReasoningContent(null) { ProtectedData = Str(block["data"]) },
        "tool_use" => ToolCall(block),
        "server_tool_use" when IsWebSearch(block) => WebSearch(block),
        _ => null,
    };

    /// <summary>Block of the server-side web search tool (<c>server_tool_use</c> named <c>web_search</c>).</summary>
    internal static bool IsWebSearch(JsonObject block) => Str(block["name"]) == "web_search";

    /// <summary>
    /// Web search performed by Anthropic, as <see cref="WebSearchToolCallContent"/> with the query from <c>input.query</c>.
    /// Informational only: the tool loop does not execute it, and a turn is replayed from the stored blocks, not from this content.
    /// </summary>
    internal static WebSearchToolCallContent WebSearch(JsonObject block) =>
        new(Str(block["id"]) ?? "")
        {
            Queries = Str((block["input"] as JsonObject)?["query"]) is { Length: > 0 } query ? [query] : null,
        };

    /// <summary>
    /// Call from a <c>tool_use</c> block. A block marked with <see cref="UnreadableInputKey"/> gives a call without arguments, with
    /// <c>Exception</c> and the raw text, never one with empty arguments and no error.
    /// </summary>
    private static FunctionCallContent ToolCall(JsonObject block)
    {
        var id = Str(block["id"]) ?? "";
        var name = Str(block["name"]) ?? "";
        if (block[UnreadableInputKey] is JsonValue marker && marker.TryGetValue<string>(out var raw))
        {
            var call = ZiarnoJson.CreateFunctionCall(id, name, raw);
            return call.Exception is not null
                ? call
                : ZiarnoJson.CreateUnreadableFunctionCall(id, name, raw, new InvalidOperationException(
                    "The tool call was cut off before the end of the tool_use block; its arguments are incomplete."));
        }

        return ZiarnoJson.CreateFunctionCall(id, name, block["input"]?.ToJsonString() ?? "{}");
    }

    /// <summary>
    /// Without streaming, the API returns only the complete fields in the <c>input</c> of a truncated call (recorded in November 2026: a
    /// required field was simply missing). That is a valid object which cannot be told apart from a complete one. When the response ended with
    /// <c>max_tokens</c> or <c>refusal</c> and the last block is <c>tool_use</c>, it is marked like a cut-off stream block (the stream
    /// knows this exactly: a block without <c>content_block_stop</c>).
    /// </summary>
    internal static void MarkCutToolUse(List<JsonObject> blocks, string? stopReason)
    {
        if (stopReason is "max_tokens" or "refusal" && blocks.Count > 0 && Str(blocks[^1]["type"]) == "tool_use"
            && !blocks[^1].ContainsKey(UnreadableInputKey))
        {
            blocks[^1][UnreadableInputKey] = blocks[^1]["input"]?.ToJsonString() ?? "";
        }
    }

    public static List<AIAnnotation>? Citations(JsonArray? citations)
    {
        if (citations is null)
        {
            return null;
        }

        List<AIAnnotation>? result = null;
        foreach (var citation in citations.OfType<JsonObject>())
        {
            if (Str(citation["url"]) is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                (result ??= []).Add(new CitationAnnotation
                {
                    Url = uri,
                    Title = Str(citation["title"]),
                    Snippet = Str(citation["cited_text"]),
                    ToolName = "web_search",
                });
            }
        }

        return result;
    }

    /// <summary>Usage: by MEAI convention, input includes the cached tokens (reads and writes) that Anthropic reports separately.</summary>
    public static UsageDetails Usage(long? input, long? cacheRead, long? cacheWrite, long? output,
        long knownInput = 0, long knownOutput = 0, long knownWrite = 0, long knownRead = 0,
        long? thinking = null, bool fastSpeed = false, long? cacheWrite1h = null, long knownWrite1h = 0)
    {
        var fullInput = SumRequired([input, cacheRead, cacheWrite]);
        var usage = new UsageDetails
        {
            InputTokenCount = fullInput,
            CachedInputTokenCount = cacheRead,
            OutputTokenCount = output,
            TotalTokenCount = SumRequired([fullInput, output]),
        };
        if (output is { } outTokens && thinking is { } thinkingTokens && thinkingTokens >= 0 && thinkingTokens <= outTokens)
        {
            usage.ReasoningTokenCount = thinkingTokens;
        }
        if (cacheWrite is > 0)
        {
            (usage.AdditionalCounts ??= [])[ZiarnoKeys.CacheWriteTokens] = cacheWrite.Value;
            if (cacheWrite1h is > 0)
            {
                (usage.AdditionalCounts ??= [])[ZiarnoKeys.CacheWrite1hTokens] = Math.Min(cacheWrite1h.Value, cacheWrite.Value);
            }
        }
        if (fastSpeed)
        {
            (usage.AdditionalCounts ??= [])[ZiarnoKeys.FastSpeed] = 1;
        }
        // Internal settlement protocol: a null sum does not discard the known parts of other segments.
        knownInput = Math.Max(knownInput, SumKnown([input, cacheRead, cacheWrite]));
        knownOutput = Math.Max(knownOutput, output ?? 0);
        if (knownInput > (fullInput ?? 0))
            (usage.AdditionalCounts ??= [])["ziarno.internal.chat_known_input_tokens"] = knownInput;
        if (knownOutput > (output ?? 0))
            (usage.AdditionalCounts ??= [])["ziarno.internal.chat_known_output_tokens"] = knownOutput;
        if (knownRead > (cacheRead ?? 0))
            (usage.AdditionalCounts ??= [])["ziarno.internal.chat_known_cached_input_tokens"] = knownRead;
        if (knownWrite > (cacheWrite ?? 0))
            (usage.AdditionalCounts ??= [])["ziarno.internal.chat_known_cache_write_tokens"] = knownWrite;
        var reported1h = usage.AdditionalCounts?.GetValueOrDefault(ZiarnoKeys.CacheWrite1hTokens) ?? 0;
        if (knownWrite1h > reported1h)
            (usage.AdditionalCounts ??= [])["ziarno.internal.chat_known_cache_write_1h_tokens"] = knownWrite1h;
        return usage;
    }

    internal static long? SumRequired(IEnumerable<long?> values)
    {
        long sum = 0;
        foreach (var value in values)
        {
            if (value is null or < 0 || value.Value > long.MaxValue - sum) return null;
            sum += value.Value;
        }
        return sum;
    }

    internal static long SumKnown(IEnumerable<long?> values)
    {
        long sum = 0;
        foreach (var value in values)
        {
            if (value is not >= 0) continue;
            if (value.Value > long.MaxValue - sum) return long.MaxValue;
            sum += value.Value;
        }
        return sum;
    }

    internal static long? UsageCount(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<long>(out var number) && number >= 0 ? number : null;

    /// <summary>
    /// Refusal details from <c>stop_details</c> in the shape of a content filter result (as for Azure and Gemini): the category as the only
    /// blocking category (common name = Anthropic name), the explanation in <see cref="ContentFilterDetails.Explanation"/>, reason
    /// <c>refusal</c>. Null when the API gave neither a category nor an explanation (per the documentation, <c>stop_details</c> is
    /// informational and can be null even on a refusal).
    /// </summary>
    internal static ContentFilterDetails? RefusalDetails(JsonObject? stopDetails)
    {
        var category = Str(stopDetails?["category"]);
        var explanation = Str(stopDetails?["explanation"]);
        if (string.IsNullOrWhiteSpace(category) && string.IsNullOrWhiteSpace(explanation))
        {
            return null;
        }

        List<ContentFilterCategory> categories = string.IsNullOrWhiteSpace(category)
            ? []
            : [new ContentFilterCategory(category, category) { Filtered = true }];
        return new ContentFilterDetails(categories)
        {
            BlockReason = "refusal",
            Explanation = string.IsNullOrWhiteSpace(explanation) ? null : explanation,
        };
    }

    public static ChatFinishReason FinishReason(string? stopReason, bool hasCalls) => stopReason switch
    {
        "max_tokens" => ChatFinishReason.Length,
        "refusal" => ChatFinishReason.ContentFilter,
        "tool_use" => ChatFinishReason.ToolCalls,
        _ when hasCalls => ChatFinishReason.ToolCalls,
        // Gets here only when there is no further continuation (the MaxPauseContinuations limit or a batch): the turn is unfinished.
        "pause_turn" => ChatFinishReason.Length,
        _ => ChatFinishReason.Stop,
    };

    /// <summary>
    /// Endings that are an error rather than a response. A turn with calls (<paramref name="hasCalls"/> covers all its segments) is accepted
    /// only when the model ended it by itself; after a <c>refusal</c> the calls stay in the content only as information.
    /// </summary>
    public static void ThrowIfFailed(string? stopReason, bool hasCalls, string provider, string model)
    {
        if (stopReason == "max_tokens" && hasCalls)
        {
            throw new LlmException(
                LlmErrorKind.OutputTruncated,
                $"{provider} ({model}): the response was truncated at max_tokens in the middle of a tool call; increase MaxOutputTokens.",
                provider,
                model);
        }

        if (stopReason == "pause_turn" && hasCalls)
        {
            throw new LlmException(
                LlmErrorKind.OutputTruncated,
                $"{provider} ({model}): the turn with a tool call was paused (pause_turn) and not continued to the end; increase MaxPauseContinuations.",
                provider,
                model);
        }

        if (stopReason == LlmException.SchemaEnforcementFailedCode)
        {
            // Models later than Claude 5.5: status 200, but the result does not match the schema; the text may be cut off or empty and tool
            // calls incomplete. Such a response must not come out as an ordinary Stop or get into the history.
            throw new LlmException(
                LlmErrorKind.ServerError,
                $"{provider} ({model}): the model could not write a response that matches the schema. Check that the instructions and the schema ask for the same thing and that a missing value can be null.",
                provider,
                model,
                providerCode: LlmException.SchemaEnforcementFailedCode);
        }

        if (stopReason == "model_context_window_exceeded")
        {
            throw new LlmException(LlmErrorKind.ContextTooLong, $"{provider} ({model}): the model's context window was exceeded.", provider, model);
        }

        if (hasCalls && stopReason is not ("tool_use" or "end_turn" or "stop_sequence" or "refusal"))
        {
            throw new LlmException(
                LlmErrorKind.ServerError, $"{provider} ({model}): a response with a tool call has no stop reason that confirms it ({stopReason ?? "none"}).", provider, model);
        }
    }

    internal static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static long Long(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
}

/// <summary>
/// One Messages API response (segment), read from JSON without streaming or assembled from SSE events. The client joins the segments of
/// one turn (after <c>pause_turn</c>).
/// </summary>
internal sealed class AnthropicSegment
{
    public List<JsonObject> Blocks { get; } = [];

    public string? StopReason { get; set; }

    /// <summary>
    /// The response's <c>stop_details</c>: the API fills it only for <c>stop_reason: refusal</c>, with <c>category</c> (e.g. <c>cyber</c>,
    /// <c>bio</c>, <c>reasoning_extraction</c>, <c>frontier_llm</c>, <c>general_harms</c> or null) and <c>explanation</c>; for other
    /// reasons it is <c>null</c>. In a stream it arrives in <c>message_delta.delta</c>.
    /// </summary>
    public JsonObject? StopDetails { get; set; }

    public string? Model { get; set; }

    public string? Id { get; set; }

    public long? Input { get; set; }

    public long? CacheRead { get; set; } = 0;

    public long? CacheWrite { get; set; } = 0;

    public long? CacheWrite1h { get; set; } = 0;

    public long? Output { get; set; }

    public long? ThinkingTokens { get; set; }

    public string? Speed { get; set; }

    /// <summary>
    /// The response's <c>input_transformations</c> (only with the beta header <c>thinking-binding-controls-2026-08-01</c>): thinking blocks
    /// that were dropped, or let through despite a mismatched beginning of the conversation. Null when the response has no such field. In a
    /// stream it is in <c>message_start.message</c>, and after a model change during the stream also in <c>message_delta</c> (that version counts).
    /// </summary>
    public JsonArray? InputTransformations { get; set; }

    public long KnownInput { get; private set; }
    public long KnownOutput { get; private set; }
    public long KnownWrite { get; private set; }
    public long KnownWrite1h { get; private set; }
    public long KnownRead { get; private set; }

    /// <summary>A complete message. A 200 body without <c>content</c> (a wrong address, an error in the shape of the gateway) is no answer.</summary>
    public static AnthropicSegment FromMessage(JsonElement root, string provider, string model) =>
        FromMessage(root, provider, model, out _);

    public static AnthropicSegment FromMessage(JsonElement root, string provider, string model, out AnthropicSegment? rejected)
    {
        rejected = null;
        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            if (content.EnumerateArray().Any(static block => block.ValueKind != JsonValueKind.Object))
            {
                throw Charged(new LlmException(LlmErrorKind.ServerError,
                    $"{provider} ({model}): invalid content block.", provider, model), root, out rejected);
            }
            return FromJson(root);
        }

        var reason = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null;
        throw Charged(
            new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): {reason ?? "the response has no content."}", provider, model) { ProviderMessage = reason }, root, out rejected);
    }

    /// <summary>Adds the usage given next to an error: an answer that cannot be used can still be charged for.</summary>
    public static LlmException Charged(LlmException error, JsonElement root, out AnthropicSegment? segment)
    {
        segment = null;
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return BilledUsage.Attach(error, null);
        }

        segment = new AnthropicSegment
        {
            StopReason = root.TryGetProperty("stop_reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null,
            StopDetails = root.TryGetProperty("stop_details", out var details) && details.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(details.GetRawText())!.AsObject() : null,
        };
        segment.ReadUsage(JsonNode.Parse(usage.GetRawText()));
        if (segment.FallbackAttempts is not null && root.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in blocks.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String && type.ValueEquals("fallback"))
                    segment.Blocks.Add(JsonNode.Parse(item.GetRawText())!.AsObject());
            }
        }
        var billed = AnthropicChatClient.SegmentUsage(segment);
        return BilledUsage.Attach(error, BilledUsage.Charged(billed) ? billed : null);
    }

    public static AnthropicSegment FromJson(JsonElement root)
    {
        var node = JsonNode.Parse(root.GetRawText())!;
        var segment = new AnthropicSegment
        {
            Id = AnthropicParser.Str(node["id"]),
            Model = AnthropicParser.Str(node["model"]),
            StopReason = AnthropicParser.Str(node["stop_reason"]),
            StopDetails = node["stop_details"] is JsonObject details ? (JsonObject)details.DeepClone() : null,
            InputTransformations = node["input_transformations"] is JsonArray transformations ? (JsonArray)transformations.DeepClone() : null,
        };
        foreach (var block in (node["content"] as JsonArray ?? []).OfType<JsonObject>())
        {
            segment.Blocks.Add((JsonObject)block.DeepClone());
        }

        foreach (var block in segment.Blocks)
        {
            // An input that is not an object (missing, null, array) is handled as in the stream: a marker with the raw text, and {} for replay.
            if (AnthropicParser.Str(block["type"]) == "tool_use" && block["input"] is not JsonObject)
            {
                block[AnthropicParser.UnreadableInputKey] = block["input"]?.ToJsonString() ?? "";
                block["input"] = new JsonObject();
            }
        }

        AnthropicParser.MarkCutToolUse(segment.Blocks, segment.StopReason);

        segment.ReadUsage(node["usage"]);
        return segment;
    }

    internal JsonArray? FallbackAttempts { get; private set; }
    internal List<JsonObject>? StreamedFallbacks { get; set; }

    public void ReadUsage(JsonNode? usage, bool finalOutput = true)
    {
        // The fields are optional and nullable (API reference), and message_delta can come more than once: a missing or null field says nothing,
        // so the counter reported earlier stays. A value that is not a valid count makes the counter unknown.
        if (usage is not JsonObject u)
        {
            return;
        }

        // Only fallback_message identifies a server fallback. A tool search also has iterations, already included in the response counters.
        if (finalOutput && u["iterations"] is JsonArray { Count: > 0 } attempts && attempts[^1] is JsonObject last
            && AnthropicParser.Str(last["type"]) == "fallback_message" && AnthropicParser.Str(last["model"]) is { } serving
            && !string.IsNullOrWhiteSpace(serving))
        {
            if (FallbackAttempts is null && (attempts.Count > 1 || Model != serving))
            {
                // In a stream message_start can still describe the model that declined.
                Input = Output = ThinkingTokens = null;
                CacheRead = CacheWrite = CacheWrite1h = 0;
                KnownInput = KnownRead = KnownWrite = KnownWrite1h = KnownOutput = 0;
                if (Model != serving) Speed = null;
            }
            Model = serving;
            FallbackAttempts = attempts;
            ReadCounters(last, finalOutput: true);
        }
        ReadCounters(u, finalOutput);
    }

    private void ReadCounters(JsonObject u, bool finalOutput)
    {
        if (u["input_tokens"] is { } input)
        {
            Input = AnthropicParser.UsageCount(input);
        }

        if (u["cache_read_input_tokens"] is { } cacheRead)
        {
            CacheRead = AnthropicParser.UsageCount(cacheRead);
        }

        if (u["cache_creation_input_tokens"] is { } cacheWrite)
        {
            CacheWrite = AnthropicParser.UsageCount(cacheWrite);
        }

        if (u.ContainsKey("cache_creation"))
        {
            if (u["cache_creation"] is JsonObject cacheCreation)
            {
                if (cacheCreation["ephemeral_1h_input_tokens"] is { } cacheWrite1h)
                {
                    CacheWrite1h = AnthropicParser.UsageCount(cacheWrite1h);
                }
            }
            else if (u["cache_creation"] is not null)
            {
                CacheWrite1h = null;
            }
        }

        var output = AnthropicParser.UsageCount(u["output_tokens"]);
        // message_start reports an initial counter, not the final one. It must not stand in for a missing message_delta.
        if (finalOutput && u["output_tokens"] is not null)
        {
            Output = output;
            var thinking = u["output_tokens_details"] is JsonObject details && details["thinking_tokens"] is { } reported
                ? AnthropicParser.UsageCount(reported)
                : ThinkingTokens;
            ThinkingTokens = thinking <= output ? thinking : null;
        }

        if (AnthropicParser.Str(u["speed"]) is { Length: > 0 } speed)
        {
            Speed = speed;
        }

        KnownInput = Math.Max(KnownInput, AnthropicParser.SumKnown([Input, CacheRead, CacheWrite]));
        KnownOutput = Math.Max(KnownOutput, output ?? 0);
        KnownWrite1h = Math.Max(KnownWrite1h, CacheWrite1h ?? 0);
        KnownWrite = Math.Max(KnownWrite, Math.Max(CacheWrite ?? 0, KnownWrite1h));
        KnownRead = Math.Max(KnownRead, CacheRead ?? 0);
    }
}

/// <summary>
/// Assembles an SSE stream into MEAI updates. Blocks are built from <c>content_block_start</c> plus deltas (text, thinking,
/// signature, input_json, citations); text and thoughts are emitted immediately, a tool call after <c>content_block_stop</c>.
/// </summary>
internal sealed class AnthropicStreamState(string provider, string model, Func<string> messageId, bool liteLlm = false)
{
    private readonly SortedDictionary<int, BlockState> _blocks = [];
    private bool _started;

    public AnthropicSegment Segment { get; } = new();

    public bool Completed { get; private set; }

    /// <summary>An error before the response starts and without reported usage has no generation cost.</summary>
    public bool RefusedAtStart { get; private set; }

    public bool ErrorReceived { get; private set; }

    public IEnumerable<ChatResponseUpdate> Apply(string data)
    {
        if (data.Length == 0 || data[0] != '{')
        {
            return [];
        }

        JsonNode? evt;
        try
        {
            evt = JsonNode.Parse(data);
        }
        catch (JsonException ex)
        {
            throw ProviderHttp.InvalidJson("a stream event", data.Length, ex, provider, model);
        }

        if (evt is not JsonObject obj)
        {
            return [];
        }

        switch (AnthropicParser.Str(obj["type"]))
        {
            case "message_start":
                _started = true;
                Segment.Id = AnthropicParser.Str(obj["message"]?["id"]);
                Segment.Model = AnthropicParser.Str(obj["message"]?["model"]);
                Segment.ReadUsage(obj["message"]?["usage"], finalOutput: false);
                if (obj["message"]?["input_transformations"] is JsonArray started)
                {
                    Segment.InputTransformations = (JsonArray)started.DeepClone();
                }

                return [];

            case "content_block_start" when Int(obj["index"]) is { } index && obj["content_block"] is JsonObject block:
                _started = true;
                _blocks[index] = new BlockState((JsonObject)block.DeepClone());
                if (AnthropicParser.Str(block["type"]) == "fallback") (Segment.StreamedFallbacks ??= []).Add(block);
                // Announce the start of a web search right away, so the application can show "searching the web" before the results arrive.
                // The query comes in input_json deltas and is emitted after content_block_stop under the same identifier.
                return AnthropicParser.Str(block["type"]) == "server_tool_use" && AnthropicParser.IsWebSearch(block)
                    ? [Update(new WebSearchToolCallContent(AnthropicParser.Str(block["id"]) ?? ""))]
                    : [];

            case "content_block_delta" when Int(obj["index"]) is { } index && _blocks.TryGetValue(index, out var state):
                return Delta(state, obj["delta"] as JsonObject);

            case "content_block_stop" when Int(obj["index"]) is { } index && _blocks.TryGetValue(index, out var state):
                var finished = state.Finish(closed: true);
                return AnthropicParser.Str(finished["type"]) switch
                {
                    // A tool call waits for message_stop: only the stop reason says whether the calls of this response may run.
                    "thinking" or "redacted_thinking" or "server_tool_use" when AnthropicParser.Content(Strip(finished)) is { } content =>
                        [Update(content)],
                    "text" when AnthropicParser.Citations(finished["citations"] as JsonArray) is { Count: > 0 } citations =>
                        [Update(new TextContent("") { Annotations = citations })],
                    _ => [],
                };

            case "message_delta":
                Segment.StopReason = AnthropicParser.Str(obj["delta"]?["stop_reason"]) ?? Segment.StopReason;
                if (obj["delta"]?["stop_details"] is JsonObject stopDetails)
                {
                    Segment.StopDetails = (JsonObject)stopDetails.DeepClone();
                }

                Segment.ReadUsage(obj["usage"]);
                if (obj["input_transformations"] is JsonArray final)
                {
                    Segment.InputTransformations = (JsonArray)final.DeepClone();
                }

                return [];

            case "message_stop":
                Completed = true;
                List<ChatResponseUpdate> calls = [];
                foreach (var (_, block) in _blocks)
                {
                    // On max_tokens (and on an overflowed context window) BuildResponse ends the response with an error, as without streaming,
                    // and no call is emitted (otherwise ToolErrors: Fail mode would turn OutputTruncated into ToolCallException). On any other
                    // ending (e.g. refusal) the calls are emitted, a block without content_block_stop with an error and the raw text, exactly as
                    // in a response assembled from the segment, so the stored turn matches the content.
                    var done = block.Finish(closed: false);
                    Segment.Blocks.Add(done);
                    if (Segment.StopReason is not ("max_tokens" or "model_context_window_exceeded" or LlmException.SchemaEnforcementFailedCode)
                        && block.Type == "tool_use"
                        && AnthropicParser.Content(done) is { } content)
                    {
                        calls.Add(Update(content));
                    }
                }

                return calls;

            case "error":
                var failure = (liteLlm ? AnthropicLiteLlm.Map(null, null, data, provider, model) : null)
                    ?? AnthropicErrors.FromStreamError(AnthropicParser.Str(obj["error"]?["type"]),
                        AnthropicParser.Str(obj["error"]?["message"]), provider, model);
                var reported = new AnthropicSegment();
                reported.ReadUsage(obj["usage"]);
                UsageDetails? billed = null;
                if (reported.KnownInput > 0 || reported.KnownOutput > 0)
                {
                    // An error may report just the final counters. Keep earlier input and cache counts.
                    Segment.ReadUsage(obj["usage"]);
                    billed = AnthropicChatClient.SegmentUsage(Segment);
                }

                ErrorReceived = true;
                RefusedAtStart = !liteLlm && !_started && billed is null && Segment.KnownInput == 0 && Segment.KnownOutput == 0;
                throw BilledUsage.Attach(failure, billed);

            default:
                return [];
        }
    }

    /// <summary>Thinking has already been streamed as deltas; the content emitted after the block ends keeps only the signature.</summary>
    private static JsonObject Strip(JsonObject block)
    {
        if (AnthropicParser.Str(block["type"]) != "thinking")
        {
            return block;
        }

        var copy = (JsonObject)block.DeepClone();
        copy["thinking"] = "";
        return copy;
    }

    private IEnumerable<ChatResponseUpdate> Delta(BlockState state, JsonObject? delta)
    {
        switch (AnthropicParser.Str(delta?["type"]))
        {
            case "text_delta" when AnthropicParser.Str(delta!["text"]) is { Length: > 0 } text:
                state.Text.Append(text);
                return state.Type == "text" ? [Update(new TextContent(text))] : [];
            case "thinking_delta" when AnthropicParser.Str(delta!["thinking"]) is { Length: > 0 } thinking:
                state.Thinking.Append(thinking);
                return [Update(new TextReasoningContent(thinking))];
            case "signature_delta":
                state.Signature.Append(AnthropicParser.Str(delta!["signature"]));
                return [];
            case "input_json_delta":
                state.Json.Append(AnthropicParser.Str(delta!["partial_json"]));
                return [];
            case "citations_delta" when delta!["citation"] is JsonObject citation:
                state.Citations.AddNode(citation.DeepClone());
                return [];
            default:
                return [];
        }
    }

    private ChatResponseUpdate Update(AIContent content) => new(ChatRole.Assistant, [content])
    {
        ResponseId = Segment.Id,
        MessageId = messageId(),
        ModelId = Segment.Model ?? model,
    };

    private static int? Int(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private sealed class BlockState(JsonObject start)
    {
        private JsonObject? _finished;

        public JsonObject Block { get; } = start;

        public string Type { get; } = AnthropicParser.Str(start["type"]) ?? "";

        public StringBuilder Text { get; } = new();

        public StringBuilder Thinking { get; } = new();

        public StringBuilder Signature { get; } = new();

        public StringBuilder Json { get; } = new();

        public JsonArray Citations { get; } = [];

        /// <param name="closed">Whether <c>content_block_stop</c> closed the block; an unclosed <c>tool_use</c> has incomplete arguments.</param>
        public JsonObject Finish(bool closed)
        {
            if (_finished is not null)
            {
                return _finished;
            }

            switch (Type)
            {
                case "text":
                    Block["text"] = (AnthropicParser.Str(Block["text"]) ?? "") + Text;
                    if (Citations.Count > 0)
                    {
                        Block["citations"] = Citations.DeepClone();
                    }

                    break;
                case "thinking":
                    Block["thinking"] = (AnthropicParser.Str(Block["thinking"]) ?? "") + Thinking;
                    if (Signature.Length > 0)
                    {
                        Block["signature"] = (AnthropicParser.Str(Block["signature"]) ?? "") + Signature;
                    }

                    break;
                case "tool_use" or "server_tool_use":
                    // To replay the turn, input must be an object. Text that is not one (truncated, corrupted), or a block without
                    // content_block_stop, gets a marker with the raw text instead of silently empty arguments. A server tool
                    // (server_tool_use) is informational only and gets no marker.
                    string? unreadable = null;
                    if (Json.Length > 0)
                    {
                        var text = Json.ToString();
                        JsonObject? parsed = null;
                        try
                        {
                            parsed = JsonNode.Parse(ZiarnoJson.ReplaceUnpairedSurrogates(text)) as JsonObject;
                        }
                        catch (JsonException)
                        {
                        }

                        Block["input"] = parsed ?? new JsonObject();
                        if (parsed is null || !closed)
                        {
                            unreadable = text;
                        }
                    }
                    else if (Block["input"] is not JsonObject)
                    {
                        unreadable = Block["input"]?.ToJsonString() ?? "";
                        Block["input"] = new JsonObject();
                    }
                    else if (!closed)
                    {
                        unreadable = "";
                    }

                    if (unreadable is not null && Type == "tool_use")
                    {
                        Block[AnthropicParser.UnreadableInputKey] = unreadable;
                    }

                    break;
            }

            _finished = Block;
            return Block;
        }
    }
}

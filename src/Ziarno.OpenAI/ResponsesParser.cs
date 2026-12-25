using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// Responses API response → <see cref="ChatResponse"/>. One response is one assistant message with contents in the order of the
/// <c>output</c> items (reasoning, text, function calls) and with a record of the whole turn under
/// <see cref="ResponsesRequest.OutputKey"/> to be replayed in the next round. Function calls are handed over only from a response that
/// the provider reports as completed.
/// </summary>
internal static class ResponsesParser
{
    public static ChatResponse Parse(JsonElement root, string provider, string model, string? binding = null)
    {
        try
        {
            return ParseResponse(root, provider, model, binding);
        }
        catch (Exception ex) when (ex is not (LlmException or OutOfMemoryException) && root.ValueKind == JsonValueKind.Object)
        {
            BilledUsage.Attach(ex, ReportedUsage(root));
            throw;
        }
    }

    private static ChatResponse ParseResponse(JsonElement root, string provider, string model, string? binding)
    {
        ThrowIfFailed(root, provider, model, binding);
        var status = String(root, "status");
        ThrowIfCancelled(root, status, provider, model);
        if (status is not ("queued" or "in_progress")
            && !(root.TryGetProperty("output", out var items) && items.ValueKind == JsonValueKind.Array))
        {
            // A 200 response from a gateway can lack the model output. Surface the error to retry and failover.
            throw BilledUsage.Attach(
                new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the response has no output.", provider, model), ReportedUsage(root));
        }

        if (binding is not null)
        {
            ResponsesRouteBinding.VerifyOutput(root, model, provider);
        }

        var contents = new List<AIContent>();
        var hasCalls = false;
        string? unfinished = null;
        var refusal = false;
        var output = Output(root);
        if (output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("Invalid item in the response output.");
                }
                switch (String(item, "type"))
                {
                    case "reasoning":
                        contents.Add(Reasoning(item));
                        break;
                    case "message":
                        var (text, isRefusal) = Message(item);
                        refusal |= isRefusal;
                        contents.Add(!isRefusal && text.GetMessagePhase() == Commentary && ExpectsJson(root) ? CommentaryReasoning(text.Text) : text);
                        break;
                    case "function_call":
                        contents.Add(FunctionCall(item));
                        hasCalls = true;
                        unfinished = Unfinished(item, unfinished);
                        break;
                    case "web_search_call":
                        contents.Add(WebSearch(item));
                        break;
                }
            }
        }

        if (hasCalls)
        {
            ThrowIfCallsUnconfirmed(root, status, unfinished, provider, model);
            if (Contradiction(output) is { } contradiction)
            {
                throw BilledUsage.Attach(
                    new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): {contradiction}", provider, model), ReportedUsage(root));
            }
        }

        var responseId = String(root, "id");
        var created = CreatedAt(root);
        var message = new ChatMessage(ChatRole.Assistant, contents)
        {
            MessageId = responseId,
            CreatedAt = created,
            AdditionalProperties = Recorded(output, provider, model, refusal, ContentFilter(root), binding),
        };

        return new ChatResponse(message)
        {
            ResponseId = responseId,
            ModelId = String(root, "model") ?? model,
            CreatedAt = created,
            FinishReason = FinishReason(status, IncompleteReason(root), hasCalls),
            Usage = ReportedUsage(root),
            RawRepresentation = root.Clone(),
        };
    }

    /// <summary>
    /// The <c>output</c> of a final record; the same call listed twice is one call, also with its fields in another order. Calls without any id
    /// cannot be told apart from separate ones, so they all stay.
    /// </summary>
    internal static JsonElement Output(JsonElement response)
    {
        if (!response.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
        {
            return default;
        }

        var items = new List<JsonElement>();
        foreach (var item in output.EnumerateArray())
        {
            if (String(item, "type") != "function_call" || !IsRepeatedCall(item, items))
            {
                items.Add(item);
            }
        }

        if (items.Count == output.GetArrayLength())
        {
            return output;
        }

        using var document = JsonDocument.Parse($"[{string.Join(',', items.Select(i => i.GetRawText()))}]");
        return document.RootElement.Clone();
    }

    internal static bool IsRepeatedCall(JsonElement call, List<JsonElement> earlier) =>
        (!string.IsNullOrWhiteSpace(String(call, "id")) || !string.IsNullOrWhiteSpace(String(call, "call_id")))
        && earlier.Exists(e => JsonElement.DeepEquals(e, call));

    /// <summary>
    /// Why nobody can tell which call a result answers: one item has two call ids, or one call id names two different calls. Null when every call
    /// has an identity of its own; missing and blank ids are not compared.
    /// </summary>
    internal static string? Contradiction(JsonElement output)
    {
        if (output.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var calls = output.EnumerateArray().Where(i => String(i, "type") == "function_call" && !string.IsNullOrWhiteSpace(String(i, "call_id"))).ToList();
        return calls.Where(i => !string.IsNullOrWhiteSpace(String(i, "id"))).GroupBy(i => String(i, "id"), StringComparer.Ordinal)
                .Any(item => item.Select(i => String(i, "call_id")).Distinct(StringComparer.Ordinal).Skip(1).Any())
                ? "the response lists one item with different tool call ids."
            : calls.GroupBy(i => String(i, "call_id"), StringComparer.Ordinal).Any(same => Differ([.. same]))
                ? "the response lists different tool calls under one id."
            : null;
    }

    /// <summary>Whether the items are not all the same JSON; the order of the fields does not matter.</summary>
    internal static bool Differ(IReadOnlyList<JsonElement> items) => items.Skip(1).Any(other => !JsonElement.DeepEquals(items[0], other));

    /// <summary>An error in the response object: <c>status: failed</c>, or an <c>error</c> without any status (a gateway answering with HTTP 200).</summary>
    internal static void ThrowIfFailed(JsonElement response, string provider, string model, string? binding)
    {
        if (Error(response, provider, model, binding) is { } error)
        {
            throw BilledUsage.Attach(error, ReportedUsage(response));
        }

        if (String(response, "status") == "failed")
        {
            throw BilledUsage.Attach(
                new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the response failed without a description.", provider, model),
                ReportedUsage(response));
        }
    }

    /// <summary>The <c>error</c> field of a response or an event (an object, or a text from some gateways); null when there is none.</summary>
    internal static LlmException? Error(JsonElement element, string provider, string model, string? binding)
    {
        if (!element.TryGetProperty("error", out var error))
        {
            return null;
        }

        return error.ValueKind switch
        {
            JsonValueKind.Object => FromErrorObject(error, provider, model, binding),
            JsonValueKind.String when error.GetString() is { Length: > 0 } text =>
                new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): {text}", provider, model) { ProviderMessage = text },
            _ => null,
        };
    }

    internal static LlmException FromErrorObject(JsonElement error, string provider, string model, string? binding) => binding is null
        ? OpenAIErrors.FromErrorObject(error, provider, model)
        : ChatCompletionsErrors.FromErrorObject(error, provider, model, new ChatErrorContext(true, false, null));

    /// <summary>
    /// The provider confirms function calls by completing the whole response. After the output limit even a call without its own status, or
    /// with arguments that can be parsed, may be cut off, so none of the calls of such a response reaches the application. A status of an
    /// item other than <c>completed</c> (<paramref name="unfinished"/>) or a reason for being incomplete also withdraws the confirmation.
    /// </summary>
    internal static void ThrowIfCallsUnconfirmed(JsonElement response, string? status, string? unfinished, string provider, string model)
    {
        var reason = IncompleteReason(response);
        if (status == "completed" && unfinished is null && reason is null)
        {
            return;
        }

        var error = reason == "content_filter"
            ? new LlmException(LlmErrorKind.ContentFiltered, $"{provider} ({model}): the content filter interrupted the response during a tool call.", provider, model)
            {
                ContentFilter = ContentFilter(response),
            }
            : unfinished == "incomplete" || status == "incomplete" || reason is not null
                ? new LlmException(
                    LlmErrorKind.OutputTruncated,
                    $"{provider} ({model}): the response was truncated ({reason ?? "no reason given"}) during a tool call; increase MaxOutputTokens.",
                    provider,
                    model)
                : new LlmException(
                    LlmErrorKind.ServerError, $"{provider} ({model}): a response with a tool call is not completed (status: {status ?? "none"}, call: {unfinished ?? "completed"}).", provider, model);
        throw BilledUsage.Attach(error, ReportedUsage(response));
    }

    /// <summary>
    /// The status of a call item that did not complete, or <paramref name="earlier"/> from the items read before it. An item without a status
    /// (compatible servers) counts as completed.
    /// </summary>
    internal static string? Unfinished(JsonElement item, string? earlier = null) =>
        earlier != "incomplete" && String(item, "status") is { Length: > 0 } status && status != "completed" ? status : earlier;

    internal static string? IncompleteReason(JsonElement response) =>
        response.TryGetProperty("incomplete_details", out var details) ? String(details, "reason") : null;

    internal static UsageDetails? ReportedUsage(JsonElement response)
    {
        if (!response.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var details = Usage(usage);

        // The tier that handled the request; the project in OpenAI can set it too, so the request alone does not tell.
        var tier = response.TryGetProperty("service_tier", out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        if (tier is "fast" or "priority" or "flex")
        {
            (details.AdditionalCounts ??= [])[tier == "flex" ? ZiarnoKeys.FlexTier : ZiarnoKeys.FastSpeed] = 1;
        }

        return details;
    }

    internal const string Commentary = "commentary";

    /// <summary>
    /// Whether the response is meant to be JSON; the provider echoes the requested format in <c>text.format</c>. GPT-6 may send a separate
    /// message with working commentary ("Let me check the files…") before the JSON, and joined with the answer it broke schema parsing.
    /// </summary>
    internal static bool ExpectsJson(JsonElement response) =>
        response.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.Object
        && text.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object
        && String(format, "type") is "json_schema" or "json_object";

    /// <summary>Working commentary next to a JSON answer: visible like reasoning, outside the response text. It returns to the provider from the recorded <c>output</c>.</summary>
    internal static TextReasoningContent CommentaryReasoning(string text) =>
        new(text) { AdditionalProperties = new() { [ZiarnoKeys.MessagePhase] = Commentary } };

    internal static AdditionalPropertiesDictionary Recorded(JsonElement output, string provider, string model, bool refusal,
        ContentFilterDetails? filter = null, string? binding = null)
    {
        var properties = new AdditionalPropertiesDictionary
        {
            [ResponsesRequest.OutputKey] = output.ValueKind == JsonValueKind.Array ? output.GetRawText() : "[]",
            [ResponsesRequest.OutputModelKey] = model,
            [ResponsesRequest.OutputProviderKey] = provider,
        };
        if (binding is not null)
        {
            properties[ResponsesRouteBinding.HistoryKey] = binding;
        }
        if (refusal)
        {
            properties[ZiarnoKeys.Refusal] = true;
        }

        if (filter is not null)
        {
            properties[ZiarnoKeys.ContentFilter] = filter.ToJson();
        }

        return properties;
    }

    /// <summary>
    /// Azure filter categories in the response (<c>content_filters</c>). In a stream the input filter does not end with an HTTP error as
    /// it does without streaming: a ready-made refusal arrives ("I'm sorry, but I cannot assist with that request."), followed by
    /// <c>response.incomplete</c> with <c>incomplete_details.reason: content_filter</c> and a <c>content_filters</c> array (as of
    /// November 2026). Returns null without the array (OpenAI, or Azure without blocking: <c>null</c>). Recorded only when something was
    /// blocked (a category with <c>filtered: true</c> or the reason <c>content_filter</c>), so regular responses do not carry scores in
    /// the history.
    /// </summary>
    internal static ContentFilterDetails? ContentFilter(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("content_filters", out var filters)
            || ContentFilterDetails.FromAzure(filters) is not { } details)
        {
            return null;
        }

        var reason = response.TryGetProperty("incomplete_details", out var incomplete) ? String(incomplete, "reason") : null;
        return reason == "content_filter" || details.Categories.Any(c => c.Filtered) ? details : null;
    }

    internal static TextReasoningContent Reasoning(JsonElement item)
    {
        var summary = new StringBuilder();
        if (item.TryGetProperty("summary", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (String(part, "text") is { } text)
                {
                    if (summary.Length > 0)
                    {
                        summary.Append("\n\n");
                    }

                    summary.Append(text);
                }
            }
        }

        return new TextReasoningContent(summary.ToString()) { ProtectedData = String(item, "encrypted_content") };
    }

    internal static (TextContent Text, bool Refusal) Message(JsonElement item)
    {
        var text = new StringBuilder();
        var refusal = false;
        List<AIAnnotation>? annotations = null;
        if (item.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("Invalid part of the response message.");
                }
                switch (String(part, "type"))
                {
                    case "output_text":
                        var offset = text.Length;
                        text.Append(String(part, "text"));
                        annotations = Annotations(part, offset, annotations);
                        break;
                    case "refusal":
                        refusal = true;
                        text.Append(String(part, "refusal"));
                        break;
                }
            }
        }

        var content = new TextContent(text.ToString()) { Annotations = annotations };
        if (String(item, "phase")?.Trim() is { Length: > 0 } phase)
        {
            content.AdditionalProperties = new() { [ZiarnoKeys.MessagePhase] = phase };
        }

        return (content, refusal);
    }

    internal static List<AIAnnotation>? Annotations(JsonElement part, int offset, List<AIAnnotation>? annotations)
    {
        if (!part.TryGetProperty("annotations", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return annotations;
        }

        foreach (var annotation in list.EnumerateArray())
        {
            if (String(annotation, "type") != "url_citation"
                || String(annotation, "url") is not { } url
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                continue;
            }

            var citation = new CitationAnnotation { Url = uri, Title = String(annotation, "title"), ToolName = "web_search" };
            if (Int(annotation, "start_index") is { } start && Int(annotation, "end_index") is { } end)
            {
                citation.AnnotatedRegions = [new TextSpanAnnotatedRegion { StartIndex = offset + start, EndIndex = offset + end }];
            }

            (annotations ??= []).Add(citation);
        }

        return annotations;
    }

    /// <summary>
    /// Provider-side web search (the <c>web_search_call</c> item) as <see cref="WebSearchToolCallContent"/>. It is informational: the
    /// tool loop does not execute it, and the turn is replayed from the recorded <c>output</c>. Queries come from
    /// <c>action.query</c> and <c>action.queries</c> (Responses API documentation; the <c>open_page</c> and <c>find</c> actions have no query).
    /// </summary>
    internal static WebSearchToolCallContent WebSearch(JsonElement item)
    {
        List<string>? queries = null;
        if (item.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object)
        {
            if (String(action, "query") is { Length: > 0 } query)
            {
                queries = [query];
            }

            if (action.TryGetProperty("queries", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in list.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { Length: > 0 } text && queries?.Contains(text) != true)
                    {
                        (queries ??= []).Add(text);
                    }
                }
            }
        }

        return new WebSearchToolCallContent(String(item, "id") ?? "") { Queries = queries };
    }

    /// <summary>Function call; unreadable arguments give an <c>Exception</c> and the raw text.</summary>
    internal static FunctionCallContent FunctionCall(JsonElement item) =>
        FunctionCall(String(item, "call_id") ?? "", String(item, "name") ?? "", item);

    /// <summary>A call read here whose argument text was blank: readable, but with the raw text (<see cref="ZiarnoJson.CreateFunctionCall(string, string, string?)"/>).</summary>
    internal static bool HasBlankArguments(FunctionCallContent call) =>
        call.Exception is null && call.AdditionalProperties?.ContainsKey(ZiarnoKeys.RawToolArguments) == true;

    /// <summary>Whether the event gave the arguments. Blank text and <c>null</c> mean the same as in <see cref="ZiarnoJson.CreateFunctionCall(string, string, string?)"/>.</summary>
    internal static bool GivesArguments([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? arguments) => arguments is not null && arguments.AsSpan().Trim() is not ("" or "null");

    /// <summary>
    /// A call with the <c>arguments</c> of <paramref name="owner"/>: JSON text, or the object itself from some proxies and local servers.
    /// With anything else in it, nobody knows what the model asked for, so the arguments are unreadable, not empty. Blank text and a missing
    /// field (some servers leave it out for a function without parameters) stay marked in the call
    /// (<see cref="ZiarnoJson.CreateFunctionCall(string, string, string?)"/>).
    /// </summary>
    internal static FunctionCallContent FunctionCall(string callId, string name, JsonElement owner)
    {
        var arguments = owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty("arguments", out var field) ? field : default;
        return arguments.ValueKind switch
        {
            JsonValueKind.String => ZiarnoJson.CreateFunctionCall(callId, name, arguments.GetString()),
            JsonValueKind.Undefined or JsonValueKind.Null => ZiarnoJson.CreateFunctionCall(callId, name, ""),
            _ => ZiarnoJson.CreateFunctionCall(callId, name, arguments.GetRawText()),
        };
    }

    /// <summary>
    /// Usage from the response. GPT-6.x and 5.6 also report <c>input_tokens_details.cache_write_tokens</c>: input tokens written to the
    /// prompt cache (included in <c>input_tokens</c>) and billed at a higher rate (Azure: 1.25 × input). They go to
    /// <see cref="ZiarnoKeys.CacheWriteTokens"/>, as for Anthropic, so <see cref="ModelPricing.CacheWriteInputPerMillion"/> prices them;
    /// without that rate they count as regular input.
    /// </summary>
    internal static UsageDetails Usage(JsonElement usage)
    {
        var details = usage.TryGetProperty("input_tokens_details", out var input) && input.ValueKind == JsonValueKind.Object;
        var result = new UsageDetails
        {
            InputTokenCount = Long(usage, "input_tokens"),
            OutputTokenCount = Long(usage, "output_tokens"),
            TotalTokenCount = Long(usage, "total_tokens"),
            CachedInputTokenCount = details ? Long(input, "cached_tokens") : null,
            ReasoningTokenCount = usage.TryGetProperty("output_tokens_details", out var output) ? Long(output, "reasoning_tokens") : null,
        };
        if (details && Long(input, "cache_write_tokens") is > 0 and var written)
        {
            result.AdditionalCounts = new() { [ZiarnoKeys.CacheWriteTokens] = written };
        }

        return result;
    }

    /// <summary>A cancelled response is incomplete even when text has already arrived.</summary>
    internal static void ThrowIfCancelled(JsonElement response, string? status, string provider, string model)
    {
        if (status == "cancelled")
        {
            throw BilledUsage.Attach(
                new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the response was cancelled.", provider, model), ReportedUsage(response));
        }
    }

    internal static ChatFinishReason? FinishReason(string? status, string? incompleteReason, bool hasCalls) => status switch
    {
        "incomplete" when incompleteReason == "content_filter" => ChatFinishReason.ContentFilter,
        "incomplete" => ChatFinishReason.Length,
        "queued" or "in_progress" => null,   // a background response that is still being generated
        _ when hasCalls => ChatFinishReason.ToolCalls,
        _ => ChatFinishReason.Stop,
    };

    internal static DateTimeOffset? CreatedAt(JsonElement root) =>
        Long(root, "created_at") is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    internal static string? String(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // Null in a numeric field (batch object: "completed_at": null) means no value, not a TryGetInt64 exception.
    internal static long? Long(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : null;

    private static int? Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : null;
}

/// <summary>
/// Assembles the Responses API SSE stream into Microsoft.Extensions.AI updates. Text is passed on immediately
/// (<c>response.output_text.delta</c>) and reasoning when its item ends (<c>response.output_item.done</c>); at the end
/// (<c>response.completed</c>) come the function calls, which only this event confirms, usage, the finish reason and the record of the
/// whole turn. All updates have
/// <c>MessageId</c> = the response id, so <c>ToChatResponse()</c> joins them into one message and moves the turn record to its
/// <c>AdditionalProperties</c>.
/// </summary>
internal sealed class ResponsesStreamState(string provider, string model, string? binding = null)
{
    private string? _responseId;
    private (string? Item, long? Index)? _summaryPart;   // the part of the reasoning summary that the last text belonged to
    private string? _messageId;
    private string? _modelId;
    private DateTimeOffset? _createdAt;
    private bool _completed;
    private readonly List<FunctionCallContent> _calls = [];
    private readonly List<JsonElement> _callItems = [];                            // the finished items that _calls come from
    private readonly HashSet<string?> _callOwners = new(StringComparer.Ordinal);   // the responses they came in, as known at that time
    private readonly HashSet<string> _arguedCalls = new(StringComparer.Ordinal);   // ids of calls that have come with argument text
    private readonly HashSet<string> _arguedItems = new(StringComparer.Ordinal);   // and of items; the two kinds of ids are unrelated
    private string? _unfinished;
    private bool _refusal;
    private bool _expectsJson;

    // Length of the text sent in deltas and the start of the current message, used to shift citation indices relative to the text, which
    // ToChatResponse() joins into one content. Phases and offsets are tracked by item_id so that interleaved events of parallel response
    // items do not mix up the phases.
    private int _textLength;
    private int _messageStart;
    private string? _fallbackMessagePhase;
    private Dictionary<string, string?>? _messagePhases;
    private Dictionary<string, int>? _messageStarts;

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
            // A corrupted event (e.g. truncated by a proxy) is a provider error that a retry or failover can handle.
            throw ProviderHttp.InvalidJson("a stream event", data.Length, ex, provider, model);
        }

        using (document)
        {
            return [.. Apply(document.RootElement)];
        }
    }

    public IEnumerable<ChatResponseUpdate> Apply(JsonElement evt)
    {
        var type = ResponsesParser.String(evt, "type");
        if (type is null && ResponsesParser.Error(evt, provider, model, binding) is { } gatewayError)
        {
            throw BilledUsage.Attach(gatewayError, ResponsesParser.ReportedUsage(evt));
        }

        switch (type)
        {
            case "response.created" or "response.in_progress" when evt.TryGetProperty("response", out var response):
                _responseId = ResponsesParser.String(response, "id") ?? _responseId;
                _modelId = ResponsesParser.String(response, "model") ?? _modelId;
                _createdAt = ResponsesParser.CreatedAt(response) ?? _createdAt;
                if (_callOwners.Remove(null))
                {
                    _callOwners.Add(_responseId);   // calls that came before any id
                }

                _expectsJson |= ResponsesParser.ExpectsJson(response);
                return [];

            case "response.output_item.added" when evt.TryGetProperty("item", out var added)
                && ResponsesParser.String(added, "type") == "message":
                _messageStart = _textLength;
                var addedPhase = NormalizePhase(ResponsesParser.String(added, "phase"));
                _fallbackMessagePhase = addedPhase;
                if (ResponsesParser.String(added, "id") is { Length: > 0 } addedId)
                {
                    (_messagePhases ??= new(StringComparer.Ordinal))[addedId] = addedPhase;
                    (_messageStarts ??= new(StringComparer.Ordinal))[addedId] = _textLength;
                }
                return [];

            case "response.output_item.added" when evt.TryGetProperty("item", out var search)
                && ResponsesParser.String(search, "type") == "web_search_call":
                _fallbackMessagePhase = null;
                // Report the start of a web search immediately; the queries arrive in output_item.done under the same id.
                return [Update(new WebSearchToolCallContent(ResponsesParser.String(search, "id") ?? ""))];

            case "response.output_item.added":
                _fallbackMessagePhase = null;
                return [];

            case "response.output_text.delta" when ResponsesParser.String(evt, "delta") is { Length: > 0 } delta:
                var deltaText = DeltaText(delta, ResponsesParser.String(evt, "item_id"));
                if (_expectsJson && deltaText.GetMessagePhase() == ResponsesParser.Commentary)
                {
                    return [Update(ResponsesParser.CommentaryReasoning(delta))];   // outside the text, so it does not shift citations
                }

                _textLength += delta.Length;
                return [Update(deltaText)];

            case "response.refusal.delta" when ResponsesParser.String(evt, "delta") is { Length: > 0 } delta:
                _refusal = true;
                _textLength += delta.Length;
                return [Update(DeltaText(delta, ResponsesParser.String(evt, "item_id")))];

            case "response.reasoning_summary_text.delta" when ResponsesParser.String(evt, "delta") is { Length: > 0 } delta:
                // The parts of one summary are separate paragraphs, as in Reasoning().
                var (summaryItem, summaryIndex) = (ResponsesParser.String(evt, "item_id"), ResponsesParser.Long(evt, "summary_index"));
                var nextPart = summaryIndex is not null && _summaryPart is { Index: not null } last && last.Item == summaryItem && last.Index != summaryIndex;
                _summaryPart = (summaryItem, summaryIndex);
                return [Update(new TextReasoningContent(nextPart ? "\n\n" + delta : delta))];

            case "response.function_call_arguments.done" when ResponsesParser.GivesArguments(ResponsesParser.String(evt, "arguments")):
                if (ResponsesParser.String(evt, "item_id") is { Length: > 0 } argued)
                {
                    _arguedItems.Add(argued);
                }

                return [];

            case "response.output_item.done" when evt.TryGetProperty("item", out var item):
                return ItemDone(item);

            case "response.completed" or "response.incomplete" or "response.cancelled" when evt.TryGetProperty("response", out var response):
                return [Completed(response, type["response.".Length..])];

            case "response.failed" when evt.TryGetProperty("response", out var response):
                ResponsesParser.ThrowIfFailed(response, provider, model, binding);
                throw BilledUsage.Attach(
                    new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the response failed.", provider, model), ResponsesParser.ReportedUsage(response));

            case "error":
                throw BilledUsage.Attach(ResponsesParser.FromErrorObject(
                    evt.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : evt, provider, model, binding),
                    ResponsesParser.ReportedUsage(evt));

            default:
                return [];
        }
    }

    /// <summary>The final event has arrived: there is nothing more to wait for, and a dropped or silent connection would spoil a complete response.</summary>
    public bool IsCompleted => _completed;

    /// <summary>The stream ended without <c>response.completed</c>: the connection was dropped midway.</summary>
    public void EnsureCompleted()
    {
        if (!_completed)
        {
            throw new LlmException(
                LlmErrorKind.Unavailable,
                $"{provider} ({model}): the stream ended before the end of the response.",
                provider,
                model);
        }
    }

    private IEnumerable<ChatResponseUpdate> ItemDone(JsonElement item)
    {
        switch (ResponsesParser.String(item, "type"))
        {
            case "function_call":
                if (ResponsesParser.IsRepeatedCall(item, _callItems))
                {
                    return [];
                }

                _calls.Add(Call(item));
                _callItems.Add(item.Clone());
                _callOwners.Add(_responseId);
                _unfinished = ResponsesParser.Unfinished(item, _unfinished);
                return [];

            case "web_search_call":
                return [Update(ResponsesParser.WebSearch(item))];

            case "reasoning":
                // The summary text has already arrived in deltas; only the encrypted reasoning is added here.
                return [Update(new TextReasoningContent(null) { ProtectedData = ResponsesParser.String(item, "encrypted_content") })];

            case "message":
                // The text arrived in deltas; citations and a phase that appears only in output_item.done are added as empty content.
                var doneId = ResponsesParser.String(item, "id");
                string? addedPhase = null;
                if (doneId is { Length: > 0 } && _messagePhases is not null && _messagePhases.Remove(doneId, out var mappedPhase))
                {
                    addedPhase = mappedPhase;
                }
                else
                {
                    addedPhase = _fallbackMessagePhase;
                }

                _fallbackMessagePhase = null;
                var donePhase = NormalizePhase(ResponsesParser.String(item, "phase"));
                var effectivePhase = donePhase ?? addedPhase;

                List<AIAnnotation>? annotations = null;
                var offset = doneId is { Length: > 0 } && _messageStarts is not null && _messageStarts.Remove(doneId, out var mappedStart)
                    ? mappedStart
                    : _messageStart;
                if (item.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        annotations = ResponsesParser.Annotations(part, offset, annotations);
                        offset += (ResponsesParser.String(part, "text") ?? ResponsesParser.String(part, "refusal") ?? "").Length;
                    }
                }

                var phaseOnlyAtDone = donePhase is not null && addedPhase is null;
                if (annotations is { Count: > 0 } || phaseOnlyAtDone)
                {
                    var trailing = new TextContent("") { Annotations = annotations };
                    if (effectivePhase is not null)
                    {
                        trailing.AdditionalProperties = new() { [ZiarnoKeys.MessagePhase] = effectivePhase };
                    }

                    return [Update(trailing)];
                }

                return [];

            default:
                return [];
        }
    }

    /// <summary>The call of an item; remembers under its call id whether any event has given its arguments.</summary>
    private FunctionCallContent Call(JsonElement item)
    {
        var call = ResponsesParser.FunctionCall(item);
        if ((call.Arguments is not null && !ResponsesParser.HasBlankArguments(call)) || (ResponsesParser.String(item, "id") is { } id && _arguedItems.Contains(id)))
        {
            _arguedCalls.Add(call.CallId);
        }

        return call;
    }

    private ChatResponseUpdate Completed(JsonElement response, string eventStatus)
    {
        ResponsesParser.ThrowIfFailed(response, provider, model, binding);
        if (binding is not null)
        {
            ResponsesRouteBinding.VerifyOutput(response, model, provider);
        }

        // Explicit incomplete and cancelled events take precedence over a stale nested status.
        var status = eventStatus != "completed" ? eventStatus : ResponsesParser.String(response, "status") ?? eventStatus;
        ResponsesParser.ThrowIfCancelled(response, status, provider, model);
        var output = ResponsesParser.Output(response);

        // The final record of the turn decides; the items collected on the way are used when a server sends it without the output (or empty).
        List<JsonElement> final = output.ValueKind == JsonValueKind.Array
            ? [.. output.EnumerateArray().Where(i => ResponsesParser.String(i, "type") == "function_call")]
            : [];
        var recorded = binding is not null || (output.ValueKind == JsonValueKind.Array && output.GetArrayLength() > 0);
        List<FunctionCallContent> calls = recorded ? [.. final.Select(Call)] : _calls;
        _unfinished = final.Aggregate(_unfinished, (earlier, item) => ResponsesParser.Unfinished(item, earlier));
        if (calls.Count > 0 || _calls.Count > 0)
        {
            ResponsesParser.ThrowIfCallsUnconfirmed(response, status, _unfinished, provider, model);
        }

        // A record that lists the calls itself needs no comparison of ids: some proxies rewrite them.
        var id = ResponsesParser.String(response, "id");
        var problem = _calls.Find(held => !calls.Exists(c => c.CallId == held.CallId)) is { } missing
                ? $"the completed response does not list the call of '{missing.Name}' sent earlier in the stream."
            : !recorded && _callOwners.Any(owner => owner is not null && owner != (id ?? _responseId))
                ? "the stream ended with the record of another response, which does not confirm the tool call sent earlier."
            : !recorded && (Repeated("id") || Repeated("call_id"))
                ? "different tool calls sent in the stream share an id."
            : ResponsesParser.Contradiction(output) is { } contradiction
                ? contradiction
            : calls.Find(c => ResponsesParser.HasBlankArguments(c) && _arguedCalls.Contains(c.CallId)) is { } blank
                ? $"the arguments of the call of '{blank.Name}' sent earlier in the stream are blank at its end."
            : null;
        if (problem is not null)
        {
            throw BilledUsage.Attach(
                new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): {problem}", provider, model), ResponsesParser.ReportedUsage(response));
        }

        _responseId = id ?? _responseId;
        _modelId = ResponsesParser.String(response, "model") ?? _modelId;
        var contents = new List<AIContent>(calls);
        if (ResponsesParser.ReportedUsage(response) is { } usage)
        {
            contents.Add(new UsageContent(usage));
        }

        var update = Update(contents);
        update.FinishReason = ResponsesParser.FinishReason(status, ResponsesParser.IncompleteReason(response), calls.Count > 0);
        update.AdditionalProperties = ResponsesParser.Recorded(output, provider, model, _refusal, ResponsesParser.ContentFilter(response), binding);
        _completed = true;
        return update;
    }

    /// <summary>Whether two items of streamed calls have the same non-empty id of this kind.</summary>
    private bool Repeated(string name) => _callItems.Select(i => ResponsesParser.String(i, name)).Where(id => !string.IsNullOrEmpty(id))
        .GroupBy(id => id, StringComparer.Ordinal).Any(same => same.Skip(1).Any());

    private static string? NormalizePhase(string? raw) => raw?.Trim() is { Length: > 0 } phase ? phase : null;

    private TextContent DeltaText(string delta, string? itemId)
    {
        var phase = itemId is { Length: > 0 } && _messagePhases is not null && _messagePhases.TryGetValue(itemId, out var mapped)
            ? mapped
            : _fallbackMessagePhase;
        return phase is not null
            ? new TextContent(delta) { AdditionalProperties = new() { [ZiarnoKeys.MessagePhase] = phase } }
            : new TextContent(delta);
    }

    private ChatResponseUpdate Update(AIContent content) => Update([content]);

    /// <summary>
    /// All updates of one response have the same <c>MessageId</c>, fixed with the first one even when the server did not send
    /// <c>response.created</c> earlier; otherwise <c>ToChatResponse()</c> would split the turn into two messages.
    /// </summary>
    private ChatResponseUpdate Update(IList<AIContent> contents) => new(ChatRole.Assistant, contents)
    {
        ResponseId = _responseId,
        MessageId = _messageId ??= _responseId ?? "resp-" + Guid.NewGuid().ToString("N"),
        ModelId = _modelId ?? model,
        CreatedAt = _createdAt,
    };
}

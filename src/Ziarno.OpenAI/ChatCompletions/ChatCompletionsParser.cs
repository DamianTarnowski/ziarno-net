using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// <c>chat/completions</c> response → <see cref="ChatResponse"/>. One response = one assistant message from the first
/// choice (<c>choices[0]</c>): reasoning (<c>reasoning</c> in OpenRouter and Ollama, <c>reasoning_content</c> in vLLM and DeepSeek), text and
/// function calls. <c>reasoning_details</c> is stored as text in the message's <c>AdditionalProperties</c> (to be replayed in the next
/// round). Truncation by the output limit during a tool call is <see cref="LlmErrorKind.OutputTruncated"/>, as with the
/// other providers; such a call is never executed. A call without any <c>finish_reason</c> is not confirmed either.
/// </summary>
internal static class ChatCompletionsParser
{
    public static ChatResponse Parse(JsonElement root, string provider, string model, ChatErrorContext context = default, string? thinkingScope = null, bool readCacheExpiry = false,
        HashSet<string>? usedCallIds = null)
    {
        var usage = ReportedUsage(root, readCacheExpiry);
        try
        {
            return ParseResponse(root, provider, model, context, thinkingScope, usedCallIds, usage);
        }
        catch (Exception ex) when (ex is not (LlmException or OutOfMemoryException))
        {
            BilledUsage.Attach(ex, usage);
            throw;
        }
    }

    private static ChatResponse ParseResponse(JsonElement root, string provider, string model, ChatErrorContext context, string? thinkingScope,
        HashSet<string>? usedCallIds, UsageDetails? usage)
    {
        // OpenRouter: a provider error also comes with status 200, as an error object without choices (some servers: error as text).
        ThrowIfError(root, provider, model, context, usage);

        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            throw BilledUsage.Attach(new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): response without choices.", provider, model), usage);
        }

        var choice = FirstChoice(choices);
        var finish = Canonical(String(choice, "finish_reason"));
        var message = choice.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object ? m : default;
        if (m.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
        {
            ThrowIfFailed(finish, false, choice, provider, model, context, usage);
            throw new JsonException("Invalid message in a chat completion.");
        }
        var contents = new List<AIContent>();
        var details = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("reasoning_details", out var d) && d.ValueKind == JsonValueKind.Array
            ? d
            : default;
        if ((Reasoning(message) ?? DetailsText(details)) is { Length: > 0 } reasoning)
        {
            contents.Add(new TextReasoningContent(reasoning));
        }

        var refusal = String(message, "refusal") is { Length: > 0 } refusalText ? refusalText : null;
        var text = Text(message) ?? refusal;
        if (text is { Length: > 0 })
        {
            contents.Add(new TextContent(text));
        }

        var calls = new List<FunctionCallContent>();
        if (message.ValueKind == JsonValueKind.Object && message.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in toolCalls.EnumerateArray())
            {
                var function = call.TryGetProperty("function", out var f) ? f : default;
                calls.Add(FunctionCall(String(call, "id"), String(function, "name"), Arguments(function), usedCallIds));
            }
        }

        ThrowIfFailed(finish, calls.Count > 0, choice, provider, model, context, usage);
        contents.AddRange(calls);

        var id = NonEmpty(root, "id") ?? "chatcmpl-" + Guid.NewGuid().ToString("N");
        var created = CreatedAt(root);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents)
        {
            MessageId = id,
            CreatedAt = created,
            AdditionalProperties = Recorded(details.ValueKind == JsonValueKind.Array ? details.GetRawText() : null, provider, model,
                refusal is not null && Text(message) is null, thinkingScope,
                thinkingScope is not null ? ChatCompletionsThinkingBlocks.Read(message, provider, model) : null,
                NonEmpty(message, "reasoning_content") is not null),
        })
        {
            ResponseId = id,
            ModelId = NonEmpty(root, "model") ?? model,
            CreatedAt = created,
            FinishReason = FinishReason(finish, calls.Count > 0),
            Usage = usage,
            RawRepresentation = root.Clone(),
        };
    }

    /// <summary>
    /// Finish reasons that are an error, not a response: <c>error</c> (OpenRouter — the provider failed midway) and truncation by the output
    /// limit during a tool call (the arguments may be cut off even if they can be parsed).
    /// </summary>
    internal static void ThrowIfFailed(string? finish, bool hasCalls, JsonElement choice, string provider, string model, ChatErrorContext context = default,
        UsageDetails? usage = null)
    {
        if (finish is "error" or "insufficient_system_resource" or "network_error" or "abort")
        {
            var error = choice.TryGetProperty("error", out var details) && (details.ValueKind == JsonValueKind.Object || (context.LiteLlm && details.ValueKind == JsonValueKind.String))
                ? ChatCompletionsErrors.FromErrorObject(details, provider, model, context)
                : new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): the provider ended the response with an error (finish_reason: {finish}).", provider, model)
                { ChatRecovery = context.LiteLlm ? ChatRecoveryMode.Stop : ChatRecoveryMode.Default };
            throw BilledUsage.Attach(error, usage);
        }

        if (finish == "length" && hasCalls)
        {
            throw BilledUsage.Attach(new LlmException(
                LlmErrorKind.OutputTruncated,
                $"{provider} ({model}): response truncated by the output limit during a tool call — increase MaxOutputTokens.",
                provider,
                model), usage);
        }

        if (string.IsNullOrEmpty(finish) && hasCalls)
        {
            throw BilledUsage.Attach(new LlmException(
                LlmErrorKind.ServerError, $"{provider} ({model}): a response with a tool call has no finish_reason, so the call may be incomplete.", provider, model), usage);
        }

        // A call interrupted by the content filter: the arguments may be incomplete and the content itself is blocked, so it must not be executed.
        if (finish == "content_filter" && hasCalls)
        {
            throw BilledUsage.Attach(new LlmException(
                LlmErrorKind.ContentFiltered,
                $"{provider} ({model}): the content filter interrupted the response during a tool call.",
                provider,
                model), usage);
        }

        // Only an ending chosen by the model confirms its calls; another one (vLLM: abort) says that the server stopped the response.
        if (hasCalls && !ModelFinished.Contains(finish!))
        {
            throw BilledUsage.Attach(new LlmException(
                LlmErrorKind.ServerError, $"{provider} ({model}): a response with a tool call ended with finish_reason '{finish}', so the call may be incomplete.", provider, model), usage);
        }
    }

    /// <summary>The OpenAI name of a finish reason that means the same: Mistral and Z.ai give the output or context limit and the content filter names of their own.</summary>
    internal static string? Canonical(string? finish) => finish switch
    {
        "max_tokens" or "MAX_TOKENS" or "model_length" or "model_context_window_exceeded" => "length",
        "sensitive" => "content_filter",
        _ => finish,
    };

    /// <summary>The model finished by itself: the OpenAI values and the names that some compatible servers pass on from the model.</summary>
    internal static readonly HashSet<string> ModelFinished = new(StringComparer.OrdinalIgnoreCase)
    {
        "tool_calls", "function_call", "stop", "tool_use", "end_turn", "stop_sequence", "eos", "eos_token",
    };

    /// <summary>
    /// <c>error</c> object in a response or an event (OpenRouter, OpenAI), or an error string (some compatible servers);
    /// <paramref name="usage"/> is what the same message reported.
    /// </summary>
    internal static void ThrowIfError(JsonElement root, string provider, string model, ChatErrorContext context = default, UsageDetails? usage = null)
    {
        if (!root.TryGetProperty("error", out var error))
        {
            return;
        }

        if (error.ValueKind == JsonValueKind.Object || (context.LiteLlm && error.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(error.GetString())))
        {
            throw BilledUsage.Attach(ChatCompletionsErrors.FromErrorObject(error, provider, model, context), usage);
        }

        if (error.ValueKind == JsonValueKind.String && error.GetString() is { Length: > 0 } message)
        {
            throw BilledUsage.Attach(new LlmException(LlmErrorKind.ServerError, $"{provider} ({model}): {message}", provider, model) { ProviderMessage = message }, usage);
        }
    }

    /// <summary>First response candidate (<c>index</c> 0 or the first in the array); Ziarno never asks for <c>n</c> &gt; 1.</summary>
    internal static JsonElement FirstChoice(JsonElement choices)
    {
        foreach (var choice in choices.EnumerateArray())
        {
            if (!choice.TryGetProperty("index", out var index) || index.ValueKind != JsonValueKind.Number || (index.TryGetInt32(out var number) && number == 0))
            {
                return choice;
            }
        }

        return choices[0];
    }

    /// <summary>Reasoning text from <c>reasoning_details</c> (<c>reasoning.text</c> and <c>reasoning.summary</c>), used when the server gave no <c>reasoning</c> field.</summary>
    internal static string? DetailsText(JsonElement details)
    {
        if (details.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var item in details.EnumerateArray())
        {
            builder.Append(String(item, "text") ?? String(item, "summary"));
        }

        return builder.Length > 0 ? builder.ToString() : null;
    }

    internal static string? NonEmpty(JsonElement element, string name) => String(element, name) is { Length: > 0 } value ? value : null;

    internal static AdditionalPropertiesDictionary? Recorded(string? reasoningDetails, string provider, string model, bool refusal,
        string? thinkingScope = null, string? thinkingBlocks = null, bool reasoningContent = false)
    {
        AdditionalPropertiesDictionary? properties = null;
        if (reasoningDetails is { Length: > 2 } || (thinkingScope is not null && thinkingBlocks is { Length: > 2 }))
        {
            properties = new()
            {
                [ChatCompletionsRequest.ReasoningModelKey] = model,
                [ChatCompletionsRequest.ReasoningProviderKey] = provider,
            };
            if (thinkingBlocks is { Length: > 2 } && thinkingScope is not null)
            {
                properties[ChatCompletionsRequest.ThinkingScopeKey] = thinkingScope;
                properties[ChatCompletionsRequest.ThinkingBlocksKey] = thinkingBlocks;
            }
            else if (reasoningDetails is { Length: > 2 })
                properties[ChatCompletionsRequest.ReasoningDetailsKey] = reasoningDetails;
        }

        if (reasoningContent && properties is null)
        {
            properties = new()
            {
                [ChatCompletionsRequest.ReasoningModelKey] = model,
                [ChatCompletionsRequest.ReasoningProviderKey] = provider,
                [ChatCompletionsRequest.ReasoningContentKey] = true,
            };
        }

        if (refusal)
        {
            (properties ??= [])[ZiarnoKeys.Refusal] = true;
        }

        return properties;
    }

    /// <summary>Reasoning content: <c>reasoning</c> (OpenRouter, Ollama) or <c>reasoning_content</c> (vLLM, DeepSeek).</summary>
    internal static string? Reasoning(JsonElement message) => NonEmpty(message, "reasoning") ?? NonEmpty(message, "reasoning_content");

    /// <summary>Text: a string or (rarely) an array of <c>{type:"text", text}</c> parts.</summary>
    internal static string? Text(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content))
        {
            return null;
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() is { Length: > 0 } text ? text : null;
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var part in content.EnumerateArray())
        {
            if (String(part, "type") is "text" or "output_text")
            {
                builder.Append(String(part, "text"));
            }
        }

        return builder.Length > 0 ? builder.ToString() : null;
    }

    /// <summary>Arguments: JSON text (OpenAI) or an object (some compatible servers); null when the field is missing or null.</summary>
    internal static string? Arguments(JsonElement function) =>
        function.ValueKind == JsonValueKind.Object && function.TryGetProperty("arguments", out var arguments)
            ? arguments.ValueKind switch
            {
                JsonValueKind.String => arguments.GetString(),
                JsonValueKind.Null => null,
                _ => arguments.GetRawText(),
            }
            : null;

    /// <summary>
    /// Function call; unreadable arguments give <c>Exception</c> and the raw text. Missing arguments (null) are marked like blank text, because
    /// some servers leave the field out for a function without parameters. A missing id is assigned locally.
    /// Some servers number the calls of every response from 0. With such an identifier an approved write would find the result of an earlier call
    /// under its own number and never run, so a number and an identifier already in the conversation are replaced.
    /// </summary>
    internal static FunctionCallContent FunctionCall(string? id, string? name, string? arguments, HashSet<string>? used = null)
    {
        if (id is not { Length: > 0 } || (used is not null && ((id.Length < 8 && id.All(char.IsAsciiDigit)) || !used.Add(id))))
        {
            id = "call_" + Guid.NewGuid().ToString("N")[..24];
        }

        return ZiarnoJson.CreateFunctionCall(id, name ?? "", arguments ?? "");
    }

    /// <summary>
    /// Usage in the MEAI convention: <c>prompt_tokens</c> includes tokens read from cache (<c>cached_tokens</c>) and written to cache
    /// (<c>cache_write_tokens</c> → <see cref="ZiarnoKeys.CacheWriteTokens"/>), <c>completion_tokens</c> includes reasoning. The provider's
    /// cost (OpenRouter <c>usage.cost</c>, USD) → <see cref="ZiarnoKeys.ProviderCostNanos"/>.
    /// </summary>
    internal static UsageDetails Usage(JsonElement usage, bool readCacheExpiry = false)
    {
        var input = usage.TryGetProperty("prompt_tokens_details", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
        var output = usage.TryGetProperty("completion_tokens_details", out var o) && o.ValueKind == JsonValueKind.Object ? o : default;
        var result = new UsageDetails
        {
            InputTokenCount = Long(usage, "prompt_tokens"),
            OutputTokenCount = Long(usage, "completion_tokens"),
            TotalTokenCount = Long(usage, "total_tokens"),
            CachedInputTokenCount = Long(input, "cached_tokens") ?? Long(usage, "cache_read_input_tokens"),
            ReasoningTokenCount = Long(output, "reasoning_tokens"),
        };
        if ((Long(input, "cache_write_tokens") ?? Long(input, "cache_creation_tokens") ?? Long(usage, "cache_creation_input_tokens"))
            is >= 0 and var written)
        {
            (result.AdditionalCounts ??= [])[ZiarnoKeys.CacheWriteTokens] = written;
            if (readCacheExpiry && input.ValueKind == JsonValueKind.Object && input.TryGetProperty("cache_creation_token_details", out var durations)
                && Long(durations, "ephemeral_1h_input_tokens") is >= 0 and var hour && hour <= written)
                result.AdditionalCounts[ZiarnoKeys.CacheWrite1hTokens] = hour;
        }

        // With the customer's own provider key (is_byok) OpenRouter's cost is only its fee; the price of the model stands next to it.
        var upstream = usage.TryGetProperty("is_byok", out var own) && own.ValueKind == JsonValueKind.True
            ? usage.TryGetProperty("cost_details", out var parts) && parts.ValueKind == JsonValueKind.Object
                && parts.TryGetProperty("upstream_inference_cost", out var price) && price.ValueKind == JsonValueKind.Number && price.TryGetDecimal(out var paid) ? paid : (decimal?)null
            : 0m;
        if (usage.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out var fee) && fee >= 0
            && fee + upstream is { } amount && amount >= 0 && amount < long.MaxValue / 1_000_000_000m)
        {
            (result.AdditionalCounts ??= [])[ZiarnoKeys.ProviderCostNanos] = (long)Math.Round(amount * 1_000_000_000m, MidpointRounding.AwayFromZero);
        }

        return result;
    }

    internal static UsageDetails? ReportedUsage(JsonElement root, bool readCacheExpiry) =>
        root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object ? Usage(usage, readCacheExpiry) : null;

    /// <summary>Usage from two events of one stream: a counter reported later wins, one that is missing there keeps its earlier value.</summary>
    internal static UsageDetails Merge(UsageDetails? earlier, UsageDetails later)
    {
        if (earlier is null)
        {
            return later;
        }

        later.InputTokenCount ??= earlier.InputTokenCount;
        later.OutputTokenCount ??= earlier.OutputTokenCount;
        later.TotalTokenCount ??= earlier.TotalTokenCount;
        later.CachedInputTokenCount ??= earlier.CachedInputTokenCount;
        later.ReasoningTokenCount ??= earlier.ReasoningTokenCount;
        foreach (var (name, count) in earlier.AdditionalCounts ?? [])
        {
            (later.AdditionalCounts ??= []).TryAdd(name, count);
        }

        if (ModelPricing.CacheWrite1hTokens(later) > ModelPricing.CacheWriteTokens(later))
        {
            later.AdditionalCounts![ZiarnoKeys.CacheWrite1hTokens] = ModelPricing.CacheWriteTokens(later);   // a part of the writes reported now
        }

        return later;
    }

    internal static ChatFinishReason? FinishReason(string? finish, bool hasCalls) => finish switch
    {
        "length" => ChatFinishReason.Length,
        "content_filter" => ChatFinishReason.ContentFilter,
        _ when hasCalls => ChatFinishReason.ToolCalls,
        "tool_calls" or "function_call" => ChatFinishReason.ToolCalls,
        null => null,
        "" => ChatFinishReason.Stop,
        _ when ModelFinished.Contains(finish) => ChatFinishReason.Stop,
        _ => new ChatFinishReason(finish),   // not known here, so not presented as a complete answer
    };

    internal static DateTimeOffset? CreatedAt(JsonElement root) =>
        Long(root, "created") is { } seconds and > 0 and < 253_402_300_800 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    internal static string? String(JsonElement element, string name) =>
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
/// Assembles the <c>chat/completions</c> SSE stream into MEAI updates. Text and reasoning are passed on immediately; function
/// calls are assembled from fragments by index and returned at the end (arguments arrive in pieces), together with usage (sometimes
/// in a separate chunk after <c>finish_reason</c>), the finish reason and the recorded <c>reasoning_details</c>. A stream without
/// <c>finish_reason</c> is a dropped connection, not a response.
/// </summary>
internal sealed class ChatCompletionsStreamState(string provider, string model, ChatErrorContext context = default, string? thinkingScope = null, bool readCacheExpiry = false,
    HashSet<string>? usedCallIds = null)
{
    private readonly SortedDictionary<int, ToolCallBuilder> _calls = [];
    private readonly List<(int Order, JsonObject Block)> _details = [];
    private readonly Dictionary<(JsonObject Block, string Field), StringBuilder> _detailTexts = [];   // long texts, written to the blocks at the end
    private bool _reasoningContent;
    private ChatCompletionsThinkingBlocks? _thinkingBlocks;
    private readonly Dictionary<int, int> _callSlots = [];   // server index → slot of the last call under that number
    private int _lastCall;
    private string? _conflict;   // why the fragments cannot be put together; reported at the end, when the usage is known
    private readonly StringBuilder _text = new();
    private string? _id;
    private string? _messageId;
    private string? _modelId;
    private DateTimeOffset? _createdAt;
    private string? _finish;
    private JsonElement _finishChoice;
    private UsageDetails? _usage;
    private bool _refusal;
    private bool _finished;
    private bool _sawDone;

    /// <summary><c>[DONE]</c> has arrived; reading further could only turn a complete response into a connection error.</summary>
    public bool IsDone => _sawDone;

    public IEnumerable<ChatResponseUpdate> Apply(string data)
    {
        var trimmed = data.AsSpan().Trim();
        if (trimmed.SequenceEqual("[DONE]"))
        {
            _sawDone = true;
            return [];
        }
        if (trimmed.Length == 0)
        {
            // finish_reason determines the end of the stream; any other non-JSON text is a corrupted event (ServerError in ParseStreamEvent).
            return [];
        }

        using var document = JsonDocument.Parse(data);
        return [.. Apply(document.RootElement)];
    }

    public IEnumerable<ChatResponseUpdate> Apply(JsonElement chunk)
    {
        var usage = ChatCompletionsParser.ReportedUsage(chunk, readCacheExpiry);
        if (usage is not null)
        {
            _usage = usage = ChatCompletionsParser.Merge(_usage, usage);
        }

        // OpenRouter: an error in the middle of a stream is an error next to choices with finish_reason "error"; the stream ends after it.
        ChatCompletionsParser.ThrowIfError(chunk, provider, model, context, usage);

        _id ??= ChatCompletionsParser.NonEmpty(chunk, "id");
        _modelId = ChatCompletionsParser.NonEmpty(chunk, "model") ?? _modelId;
        _createdAt ??= ChatCompletionsParser.CreatedAt(chunk);
        if (!chunk.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            return [];
        }

        var choice = ChatCompletionsParser.FirstChoice(choices);
        if (choice.TryGetProperty("index", out var choiceIndex) && choiceIndex.ValueKind == JsonValueKind.Number
            && !(choiceIndex.TryGetInt32(out var choiceNumber) && choiceNumber == 0))
        {
            return [];   // chunk of another candidate (n > 1); Ziarno assembles only the first one
        }

        var updates = new List<AIContent>();
        if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
        {
            if (thinkingScope is not null && delta.TryGetProperty("thinking_blocks", out var thinkingBlocks) && thinkingBlocks.ValueKind != JsonValueKind.Null)
                (_thinkingBlocks ??= new(provider, model)).Append(thinkingBlocks);
            var reasoning = ChatCompletionsParser.Reasoning(delta);
            var detailsText = Details(delta);
            _reasoningContent |= ChatCompletionsParser.NonEmpty(delta, "reasoning_content") is not null;
            if (reasoning is { Length: > 0 })
            {
                updates.Add(new TextReasoningContent(reasoning));
            }
            else if (detailsText is { Length: > 0 })
            {
                // The server gave the reasoning only in reasoning_details, so the text comes from there.
                updates.Add(new TextReasoningContent(detailsText));
            }

            if (ChatCompletionsParser.Text(delta) is { Length: > 0 } text)
            {
                _text.Append(text);
                updates.Add(new TextContent(text));
            }

            if (ChatCompletionsParser.String(delta, "refusal") is { Length: > 0 } refusal)
            {
                _refusal = true;
                updates.Add(new TextContent(refusal));
            }

            if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    var callId = ChatCompletionsParser.NonEmpty(call, "id");
                    var function = call.TryGetProperty("function", out var f) && f.ValueKind == JsonValueKind.Object ? f : default;
                    var callName = ChatCompletionsParser.NonEmpty(function, "name");
                    var arguments = ChatCompletionsParser.Arguments(function);
                    if (Slot(Index(call), callId, callName) is not { } slot)
                    {
                        if (arguments is { Length: > 0 } || callName is not null)
                        {
                            _conflict ??= "a fragment that fits several open calls";
                        }

                        continue;
                    }

                    if (!_calls.TryGetValue(slot, out var builder))
                    {
                        _calls[slot] = builder = new ToolCallBuilder();
                    }

                    builder.Indexed |= Index(call) is not null;
                    _lastCall = slot;

                    if (callName is not null && builder.Name is not null && callName != builder.Name)
                    {
                        // Two functions under one call: arguments of one of them must not run the other.
                        _conflict ??= "two function names in one call";
                        continue;
                    }

                    builder.Id ??= callId;
                    builder.Name ??= callName;
                    if (arguments is not null)
                    {
                        (builder.Arguments ??= new()).Append(arguments);
                    }
                }
            }
        }

        if (ChatCompletionsParser.Canonical(ChatCompletionsParser.String(choice, "finish_reason")) is { Length: > 0 } finish)
        {
            if (_finish is null || ChatCompletionsParser.ModelFinished.Contains(_finish))   // a later chunk does not undo a cut-off
            {
                _finish = finish;
                _finishChoice = choice.Clone();
            }

            if (finish == "error")   // usage may come in a chunk after finish_reason, so Complete() reports the truncation
            {
                ChatCompletionsParser.ThrowIfFailed(finish, _calls.Count > 0, choice, provider, model, context, _usage);
            }
        }

        return updates.Count > 0 ? [Update(updates)] : [];
    }

    /// <summary>Usage reported so far; <see cref="Complete"/> emits it.</summary>
    internal UsageDetails? Received => _usage;

    /// <summary>End of stream: function calls, usage, finish reason and recorded reasoning in a single update.</summary>
    public IEnumerable<ChatResponseUpdate> Complete()
    {
        if (_finished)
        {
            return [];
        }

        _finished = true;
        if (_finish is null || context.LiteLlm && !_sawDone)
        {
            throw new LlmException(
                LlmErrorKind.Unavailable,
                $"{provider} ({model}): the stream ended before the end of the response was confirmed.",
                provider, model) { ChatRecovery = context.LiteLlm ? ChatRecoveryMode.Stop : ChatRecoveryMode.Default };
        }

        ChatCompletionsParser.ThrowIfFailed(_finish, _calls.Count > 0, _finishChoice, provider, model, context, _usage);
        if (_conflict is not null)
        {
            throw BilledUsage.Attach(new LlmException(
                LlmErrorKind.ServerError, $"{provider} ({model}): contradictory tool call fragments in the stream ({_conflict}).", provider, model), _usage);
        }

        var contents = new List<AIContent>();
        foreach (var (_, call) in _calls)
        {
            if (call.Repeated && !ResponsesParser.GivesArguments(call.Arguments?.ToString()))
            {
                continue;   // an empty final fragment with a new id after complete arguments (vLLM up to 0.8), not a separate call
            }

            contents.Add(ChatCompletionsParser.FunctionCall(call.Id, call.Name, call.Arguments?.ToString(), usedCallIds));
        }

        if (_usage is not null)
        {
            contents.Add(new UsageContent(_usage));
        }

        var update = Update(contents);
        update.FinishReason = ChatCompletionsParser.FinishReason(_finish, _calls.Count > 0);
        string? details = null;
        if (_details.Count > 0)
        {
            foreach (var ((block, field), whole) in _detailTexts)
            {
                block[field] = whole.ToString();
            }

            var array = new JsonArray();
            foreach (var (_, item) in _details.OrderBy(d => d.Order))
            {
                array.AddNode(item);
            }

            details = array.ToJsonString();
        }

        update.AdditionalProperties = ChatCompletionsParser.Recorded(details, provider, model, _refusal && _text.Length == 0,
            thinkingScope, _thinkingBlocks?.Finish(), _reasoningContent);
        return [update];
    }

    /// <summary>
    /// <c>reasoning_details</c> fragments joined by <c>index</c> (OpenRouter documentation: concatenating the fragments in order gives the
    /// full sequence): the text fields <c>text</c>, <c>summary</c>, <c>data</c> are appended, for the others (signature, id, format)
    /// the first non-empty value is kept. The index alone does not name a block: OpenRouter gives 0 both to the text and to the encrypted
    /// part (a Gemini thought signature), so a fragment of another type or with another id starts its own. Returns the reasoning text of this fragment.
    /// </summary>
    private string? Details(JsonElement delta)
    {
        if (!delta.TryGetProperty("reasoning_details", out var details) || details.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        StringBuilder? text = null;
        foreach (var item in details.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var (type, id) = (ChatCompletionsParser.NonEmpty(item, "type"), ChatCompletionsParser.NonEmpty(item, "id"));
            var index = Index(item);
            var known = _details.FindLastIndex(d => index is null || d.Order == index && Continues(d.Block, "type", type) && Continues(d.Block, "id", id));

            // Without index: a continuation of the last block; a different type or id starts a new block.
            var target = known >= 0 && (index is not null || (Continues(_details[known].Block, "type", type) && Continues(_details[known].Block, "id", id)))
                ? _details[known].Block : null;
            if (target is null)
            {
                _details.Add((index ?? (_details.Count == 0 ? 0 : _details.Max(d => d.Order) + 1), target = new JsonObject()));
            }

            foreach (var property in item.EnumerateObject())
            {
                var value = property.Value;
                if (property.Name is "text" or "summary" or "data" && value.ValueKind == JsonValueKind.String)
                {
                    var piece = value.GetString() ?? "";
                    if (!_detailTexts.TryGetValue((target, property.Name), out var whole))
                    {
                        _detailTexts[(target, property.Name)] = whole = new();
                        target[property.Name] = "";
                    }

                    whole.Append(piece);
                    if (property.Name is "text" or "summary" && piece.Length > 0)
                    {
                        (text ??= new()).Append(piece);
                    }
                }
                else if (value.ValueKind != JsonValueKind.Null && (target[property.Name] is null
                    || target[property.Name] is JsonValue current && current.TryGetValue<string>(out var s) && s.Length == 0))
                {
                    target[property.Name] = JsonNode.Parse(value.GetRawText());
                }
            }
        }

        return text?.ToString();
    }

    private static bool Continues(JsonObject block, string field, string? value) =>
        value is null || block[field] is not JsonValue own || !own.TryGetValue<string>(out var text) || text.Length == 0 || text == value;

    /// <summary>
    /// The slot of the call that a fragment belongs to: the call with the same id, then the one under the same server index, then the only one
    /// that can be meant. Null when several calls can be meant.
    /// </summary>
    private int? Slot(int? served, string? id, string? name)
    {
        var known = id is null ? null : SlotOf(id);
        if (served is not { } number)
        {
            if (known is not null)
            {
                return known;
            }

            if (id is not null)
            {
                // An open call without an id gets it with this fragment, also when the fragment repeats its name.
                return name is null ? Single(c => c.Id is null)
                    : _calls.Values.Any(c => c.Id is null && c.IsOpen && c.Name == name) ? Single(c => c.Id is null && c.IsOpen && c.Name == name)
                    : Open(repeated: _calls.TryGetValue(_lastCall, out var before) && !before.IsOpen && before.Name == name);
            }

            // Without index and id (some servers) a name after complete arguments opens a new call, unless an open call has the same name, and
            // anything else continues the last call, unless another one is still open.
            if (name is not null && _calls.TryGetValue(_lastCall, out var last) && !last.IsOpen)
            {
                return _calls.Any(c => c.Value.IsOpen && c.Value.Name == name) ? null : Open(repeated: name == last.Name);
            }

            return _calls.Count == 0 ? 0 : _calls.Any(c => c.Key != _lastCall && c.Value.IsOpen) ? null : _lastCall;
        }

        int? slot;
        if (_callSlots.TryGetValue(number, out var taken))
        {
            // A taken index with another id and a name is a new call (Ollama /v1 gave every call 0, ollama/ollama#15457); later fragments
            // under that number go to the new call. The same name with unfinished arguments is a continuation: vLLM up to 0.8 gave every
            // fragment a new id and the name.
            // A server may also give the same id to every call of a response, so the call under this number goes first.
            var open = _calls[taken];
            slot = known is null || open.Id == id ? taken : known;
            if (known is null && id is not null && open.Id is not null && name is not null && (name != open.Name || !open.IsOpen))
            {
                slot = Open(repeated: name == open.Name);
            }
        }
        else if (known is { } opened && (name is null || !_calls[opened].Indexed))
        {
            slot = opened;
        }
        else if (name is null && known is null)
        {
            slot = Single(c => !c.Indexed && (id is null || c.Id is null), number);
        }
        else
        {
            // A new call, or the call opened without an index whose name is repeated together with its first index.
            slot = known is not null
                ? Free(number)
                : Single(c => !c.Indexed && c.Name == name && c.IsOpen && (id is null || c.Id is null), number);
        }

        if (slot is { } bound)
        {
            if (!_callSlots.ContainsKey(number) && _calls.TryGetValue(bound, out var numbered))
            {
                numbered.Repeated = false;   // an index of its own: a separate call
            }

            _callSlots[number] = bound;
        }

        return slot;
    }

    private int Open(bool repeated)
    {
        var slot = NextIndex(_calls);
        _calls[slot] = new ToolCallBuilder { Repeated = repeated };
        return slot;
    }

    /// <summary>The only call that matches, or the only open one of several; a new slot when none matches, null when several do.</summary>
    private int? Single(Func<ToolCallBuilder, bool> matches, int? number = null)
    {
        var candidates = _calls.Where(c => matches(c.Value)).ToList();
        if (candidates.Count > 1)
        {
            candidates = candidates.FindAll(c => c.Value.IsOpen) is { Count: > 0 } open ? open : candidates;
        }

        return candidates.Count switch
        {
            0 => number is { } wanted ? Free(wanted) : NextIndex(_calls),
            1 => candidates[0].Key,
            _ => null,
        };
    }

    /// <summary>The slot of a new call under a server index; the number may already be taken by a call moved from a repeated one.</summary>
    private int Free(int number) => _calls.ContainsKey(number) ? NextIndex(_calls) : number;

    private int? SlotOf(string callId)
    {
        foreach (var (index, call) in _calls)
        {
            if (call.Id == callId)
            {
                return index;
            }
        }

        return null;
    }

    private static int NextIndex<T>(SortedDictionary<int, T> map) => map.Count == 0 ? 0 : map.Keys.Max() + 1;

    /// <summary>The <c>index</c> field of a fragment — a number or (with some proxies) a number as text; null when missing.</summary>
    private static int? Index(JsonElement element)
    {
        if (!element.TryGetProperty("index", out var value))
        {
            return null;
        }

        var number = -1;
        var parsed = value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out number),
            JsonValueKind.String => int.TryParse(value.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number),
            _ => false,
        };
        return parsed && number >= 0 ? number : null;
    }

    private ChatResponseUpdate Update(IList<AIContent> contents) => new(ChatRole.Assistant, contents)
    {
        ResponseId = _id,
        MessageId = _messageId ??= _id ?? "chatcmpl-" + Guid.NewGuid().ToString("N"),
        ModelId = _modelId ?? model,
        CreatedAt = _createdAt,
    };

    /// <summary>The collected arguments already form a whole JSON object, so the next fragment cannot continue them.</summary>
    private static bool IsCompleteObject(StringBuilder? arguments)
    {
        var json = arguments?.ToString().Trim() ?? "";
        if (json.Length == 0 || json[^1] != '}')
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class ToolCallBuilder
    {
        /// <summary>Opened after the complete arguments of the previous call (under its index, or without one) with the same name.</summary>
        public bool Repeated { get; set; }

        public string? Id { get; set; }

        public string? Name { get; set; }

        /// <summary>A fragment of this call has carried a server index.</summary>
        public bool Indexed { get; set; }

        /// <summary>Null until a fragment brings the field; a call that never had it is not a call without arguments.</summary>
        public StringBuilder? Arguments { get; set; }

        /// <summary>The arguments are not a whole JSON object yet.</summary>
        public bool IsOpen => !IsCompleteObject(Arguments);
    }
}

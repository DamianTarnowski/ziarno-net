using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// Builds the <c>POST /responses</c> request from a Microsoft.Extensions.AI conversation history.
/// <para>
/// With <c>store:false</c> the model does not remember its reasoning between tool rounds and gets it back as encrypted items.
/// Therefore the whole model turn (reasoning, message, function_call, web_search_call…) is recorded in the
/// <c>AdditionalProperties</c> of the assistant message under <see cref="OutputKey"/> and returns to the API verbatim, in the same
/// order (the provider rejects a reasoning item without the item that followed it). The record is text, so it survives
/// serialization of the history to a database. A message without a record (e.g. from another model) is rebuilt from its contents.
/// </para>
/// </summary>
internal static partial class ResponsesRequest
{
    /// <summary>Raw <c>output</c> array of the response (JSON as text), used to replay the model turn.</summary>
    public const string OutputKey = "ziarno.openai.output";

    /// <summary>Deployment/model that generated <see cref="OutputKey"/> (encrypted reasoning is bound to the model).</summary>
    public const string OutputModelKey = "ziarno.openai.model";

    /// <summary>
    /// Configured provider that generated <see cref="OutputKey"/>. Reasoning is encrypted with the key of the resource/organization, so
    /// it must not reach another resource with a deployment of the same name (e.g. after failover to another region).
    /// </summary>
    public const string OutputProviderKey = "ziarno.openai.provider";

    /// <summary>Keys from <see cref="ChatOptions.AdditionalProperties"/> passed straight to the request.</summary>
    private static readonly HashSet<string> PassThroughKeys = new(StringComparer.Ordinal)
    {
        "prompt_cache_key", "prompt_cache_retention", "safety_identifier", "service_tier", "truncation", "metadata", "user",
        "top_logprobs", "max_tool_calls", "include",
    };

    public static JsonObject Build(
        IEnumerable<ChatMessage> messages, ChatOptions? options, OpenAISettings settings, bool stream, IChatClient? client = null) =>
        Prepare(messages, options, settings, stream, client, out _);

    internal static JsonObject Prepare(
        IEnumerable<ChatMessage> messages, ChatOptions? options, OpenAISettings settings, bool stream, IChatClient? client,
        out string? binding)
    {
        var model = options?.ModelId;
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException(
                $"{settings.ProviderName}: missing ChatOptions.ModelId (deployment name). In Ziarno it is set by the task or by ChatModel().");
        }

        var body = new JsonObject { ["model"] = model };
        if (options?.Instructions is { Length: > 0 } instructions)
        {
            body["instructions"] = instructions;
        }

        // The position of input in the JSON is kept for older clients and for comparing recordings.
        body["input"] = settings.ResponsesScope is null ? BuildInput(messages, model, settings.ProviderName) : null;
        if (!settings.Store)
        {
            body["store"] = false;
            body["include"] = new JsonArray("reasoning.encrypted_content");
        }

        if (options is not null)
        {
            if (settings.ResponsesScope is not null && options.RawRepresentationFactory is not null)
            {
                throw ResponsesRouteBinding.Reject(settings.ProviderName, model, "A pinned Responses route requires declarative request options.");
            }

            ApplyOptions(body, options, settings, client, stream);
        }

        binding = ResponsesRouteBinding.ForRequest(settings.ResponsesScope, body);
        if (binding is not null)
        {
            ResponsesRouteBinding.VerifyRequest(body, model, settings.ProviderName);
            body["input"] = BuildInput(messages, model, settings.ProviderName, binding);
        }

        MoveInstructions(body, model, settings);
        AskForJson(body);
        if (stream)
        {
            body["stream"] = true;
        }

        return body;
    }

    /// <summary>
    /// Instructions as the first <c>developer</c> message in models that always bill the <c>instructions</c> field at the full rate
    /// (<see cref="OpenAIModels.AppendsInstructions"/>). The cache breakpoint at their end is needed because on its own the API writes the cache
    /// only after the last message, so a new conversation with the same instructions would miss it. The request does not change when it is
    /// stored or belongs to a conversation kept by the provider (the message would stay there for good, while the field applies to one
    /// request), nor on a pinned route whose content somebody approved.
    /// </summary>
    private static void MoveInstructions(JsonObject body, string model, OpenAISettings settings)
    {
        if (!OpenAIModels.AppendsInstructions(model) || settings.ResponsesScope is not null
            || Str(body["instructions"]) is not { Length: > 0 } instructions || body["input"] is not JsonArray input
            || body["previous_response_id"] is not null || body["conversation"] is not null
            || body["store"] is not JsonValue store || !store.TryGetValue<bool>(out var stored) || stored)
        {
            return;
        }

        var part = new JsonObject { ["type"] = "input_text", ["text"] = instructions };
        if (Str((body["prompt_cache_options"] as JsonObject)?["mode"]) != "explicit")
        {
            part["prompt_cache_breakpoint"] = new JsonObject { ["mode"] = "explicit" };   // in explicit mode it would turn on the cache that the task turned off
        }

        body.Remove("instructions");
        input.Insert(0, new JsonObject { ["role"] = "developer", ["content"] = new JsonArray(part) });
    }

    /// <summary>
    /// <c>json_object</c> without the word "JSON" in the input messages is refused with a 400, and the instructions field does not count. The
    /// request comes last, so the beginning of the conversation stays the same for the prompt cache.
    /// </summary>
    private static void AskForJson(JsonObject body)
    {
        if (body["text"] is JsonObject text && text["format"] is JsonObject format && Str(format["type"]) == "json_object"
            && body["input"] is JsonArray input && !input.OfType<JsonObject>().Any(MentionsJson))
        {
            input.AddNode(new JsonObject
            {
                ["role"] = "developer",
                ["content"] = ChatCompletionsRequest.FormatInstruction(ChatResponseFormat.Json, StructuredOutputMode.JsonSchema),
            });
        }

        static bool MentionsJson(JsonObject message) => message["content"] switch
        {
            JsonArray parts => parts.OfType<JsonObject>().Any(p => Mentions(Str(p["text"]))),
            var content => Mentions(Str(content)),
        };

        static bool Mentions(string? text) => text?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;
    }

    internal static JsonArray BuildInput(IEnumerable<ChatMessage> messages, string model, string provider, string? binding = null)
    {
        var input = new JsonArray();
        var cachePoints = OpenAIModels.IsGpt6(model);
        foreach (var message in ToolResultTurns.Separate(messages))
        {
            if (message.Role == ChatRole.System || message.Role.Value == "developer")
            {
                // "developer" is a native instruction role in the Responses API and must not degrade to the user role.
                var role = message.Role == ChatRole.System ? "system" : "developer";
                input.AddNode(new JsonObject { ["role"] = role, ["content"] = InstructionContent(message, cachePoints) });
            }
            else if (message.Role == ChatRole.Assistant)
            {
                foreach (var item in AssistantItems(message, model, provider, binding))
                {
                    input.AddNode(item);
                }
            }
            else if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                {
                    input.AddNode(FunctionOutput(result));
                }
            }
            else
            {
                // User (and unusual roles).
                var parts = UserParts(message.Contents, cachePoints);
                if (parts.Count > 0)
                {
                    input.AddNode(new JsonObject { ["role"] = "user", ["content"] = parts });
                }
            }
        }

        return input;
    }

    private static IEnumerable<JsonNode> AssistantItems(ChatMessage message, string model, string provider, string? binding)
    {
        var properties = message.AdditionalProperties;
        var hasBinding = properties?.ContainsKey(ResponsesRouteBinding.HistoryKey) == true;
        if ((binding is not null && !hasBinding && properties?.ContainsKey(OutputKey) == true)
            || (hasBinding && (binding is null || !string.Equals(AsString(properties![ResponsesRouteBinding.HistoryKey]), binding, StringComparison.Ordinal))))
        {
            throw ResponsesRouteBinding.Reject(provider, model, "The turn record belongs to another route or identity.");
        }

        if (TryGetRecordedOutput(message, model, provider, out var recorded, binding is not null))
        {
            foreach (var item in recorded)
            {
                if (item is not null)
                {
                    yield return item.DeepClone();
                }
            }

            yield break;
        }

        if (hasBinding || (binding is not null && message.Contents.OfType<TextReasoningContent>().Any(part => part.ProtectedData is not null)))
        {
            throw ResponsesRouteBinding.Reject(provider, model, "The Responses turn record is corrupted or does not match the history.");
        }

        // Without a turn record (another model, history from the application database, a message written by hand): text and function calls.
        // Encrypted reasoning is not replayed; without the items it was issued with, the provider would reject it.
        var text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
        if (text.Length > 0)
        {
            yield return new JsonObject { ["role"] = "assistant", ["content"] = text };
        }

        foreach (var call in message.Contents.OfType<FunctionCallContent>())
        {
            yield return new JsonObject
            {
                ["type"] = "function_call",
                ["call_id"] = call.CallId,
                ["name"] = call.Name,
                ["arguments"] = ZiarnoJson.SerializeArguments(call.Arguments),
            };
        }
    }

    private static bool TryGetRecordedOutput(ChatMessage message, string model, string provider, out JsonArray output, bool bound)
    {
        output = [];
        var comparison = bound ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (message.AdditionalProperties is not { } properties
            || !properties.TryGetValue(OutputKey, out var raw)
            || AsString(raw) is not { Length: > 0 } json
            || !properties.TryGetValue(OutputModelKey, out var recordedModel)
            || !string.Equals(AsString(recordedModel), model, comparison)
            || !properties.TryGetValue(OutputProviderKey, out var recordedProvider)
            || !string.Equals(AsString(recordedProvider), provider, comparison))
        {
            return false;
        }

        JsonArray array;
        try
        {
            if (JsonNode.Parse(json) is not JsonArray parsed)
            {
                return false;
            }

            array = parsed;
        }
        catch (JsonException)
        {
            // Corrupted record (e.g. truncated in the database): rebuild the message from its contents.
            return false;
        }

        // The application may have changed the message after the response (data redaction, editing). The turn record is then out of date and
        // we would send the provider content that is no longer in the history.
        if (!MatchesContents(array, message) || !(bound ? MatchesToolArguments(array, message) : SameArguments(array, message)))
        {
            return false;
        }

        // A turn cut off while thinking ends with a reasoning item without a successor. Azure then rejects this and every later request
        // ("reasoning was provided without its required following item"), and unfinished reasoning adds nothing anyway.
        while (array.Count > 0 && array[^1] is JsonObject tail && Str(tail["type"]) == "reasoning")
        {
            array.RemoveAt(array.Count - 1);
        }

        output = array;
        return true;
    }

    /// <summary>Whether the calls still have the recorded names and arguments; <see cref="MatchesContents"/> has already compared their identifiers.</summary>
    private static bool SameArguments(JsonArray output, ChatMessage message) =>
        output.OfType<JsonObject>().Where(item => Str(item["type"]) == "function_call")
            .Zip(message.Contents.OfType<FunctionCallContent>())
            .All(c => (Str(c.First["name"]) ?? "") == c.Second.Name
                && RawArguments(c.First) is { } arguments && ZiarnoJson.SameArguments(arguments, c.Second));

    /// <summary>The recorded arguments as text; some proxies and local servers send the object itself.</summary>
    private static string? RawArguments(JsonObject call) => call["arguments"] is JsonObject arguments ? arguments.ToJsonString() : Str(call["arguments"]);

    private static bool MatchesToolArguments(JsonArray output, ChatMessage message)
    {
        var savedCalls = output.OfType<JsonObject>().Where(item => Str(item["type"]) == "function_call").ToArray();
        var calls = message.Contents.OfType<FunctionCallContent>().ToArray();
        if (savedCalls.Length != calls.Length)
        {
            return false;
        }

        for (var i = 0; i < savedCalls.Length; i++)
        {
            var saved = savedCalls[i];
            var current = calls[i];
            if (current.Exception is not null || Str(saved["status"]) is not (null or "completed")
                || Str(saved["name"]) != current.Name)
            {
                return false;
            }
            var raw = RawArguments(saved);
            if (raw is null && saved["arguments"] is not null)
            {
                return false;
            }

            try
            {
                using var a = JsonDocument.Parse(ResponsesParser.GivesArguments(raw) ? ZiarnoJson.ReplaceUnpairedSurrogates(raw) : "{}");   // blank: no arguments
                using var b = JsonDocument.Parse(ZiarnoJson.SerializeArguments(current.Arguments));
                if (!JsonElement.DeepEquals(a.RootElement, b.RootElement))
                {
                    return false;
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Whether the turn record matches the visible message content (text and function call identifiers).</summary>
    private static bool MatchesContents(JsonArray output, ChatMessage message)
    {
        // Working commentary next to a JSON answer is carried by the message as reasoning, not as text, and then does not count as text.
        // A changed or removed commentary stays in the comparison, so it invalidates the record like any other edit.
        var reasoning = string.Concat(message.Contents.OfType<TextReasoningContent>().Select(r => r.Text));
        var recordedText = new StringBuilder();
        var withoutCommentary = new StringBuilder();
        var recordedCalls = new List<string>();
        foreach (var item in output.OfType<JsonObject>())
        {
            switch (Str(item["type"]))
            {
                case "message" when item["content"] is JsonArray parts:
                    var itemText = string.Concat(parts.OfType<JsonObject>().Select(part => Str(part["type"]) switch
                    {
                        "output_text" => Str(part["text"]),
                        "refusal" => Str(part["refusal"]),
                        _ => null,
                    }));
                    recordedText.Append(itemText);
                    if (Str(item["phase"])?.Trim() != ResponsesParser.Commentary || !reasoning.Contains(itemText, StringComparison.Ordinal))
                    {
                        withoutCommentary.Append(itemText);
                    }

                    break;
                case "function_call":
                    recordedCalls.Add(Str(item["call_id"]) ?? "");
                    break;
            }
        }

        var text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
        var calls = message.Contents.OfType<FunctionCallContent>().Select(c => c.CallId);
        return (string.Equals(recordedText.ToString(), text, StringComparison.Ordinal)
                || string.Equals(withoutCommentary.ToString(), text, StringComparison.Ordinal))
            && recordedCalls.SequenceEqual(calls);
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Value from AdditionalProperties: a string in memory or a JsonElement after the history has been deserialized.</summary>
    private static string? AsString(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };

    /// <summary>
    /// Image (from the user or from a tool result) with an optional detail level from <see cref="ZiarnoKeys.ImageDetail"/>
    /// (<c>low</c> / <c>high</c> / <c>auto</c>). Any other value is skipped: the default detail level is better than a 400 from the API.
    /// </summary>
    private static JsonObject ImagePart(string url, AIContent content)
    {
        var node = new JsonObject { ["type"] = "input_image", ["image_url"] = url };
        if (content.AdditionalProperties?.TryGetValue(ZiarnoKeys.ImageDetail, out var value) == true
            && AsString(value)?.Trim().ToLowerInvariant() is ("low" or "high" or "auto") and var detail)
        {
            node["detail"] = detail;
        }

        return node;
    }

    /// <summary>
    /// The application's cache breakpoint (<see cref="ZiarnoKeys.CacheBreakpoint"/>) on the last added part. On its own GPT-6 writes the cache
    /// only at the end of a message, so the same content with a different question in the same message would never hit the cache.
    /// </summary>
    private static void MarkCachePoint(JsonArray parts, AIContent content)
    {
        if (content.AdditionalProperties?.TryGetValue(ZiarnoKeys.CacheBreakpoint, out var marked) == true
            && marked is true or JsonElement { ValueKind: JsonValueKind.True }
            && parts.Count > 0 && parts[^1] is JsonObject part)
        {
            part["prompt_cache_breakpoint"] = new JsonObject { ["mode"] = "explicit" };
        }
    }

    /// <summary>An instruction message: a single text, or separate parts when the application set a cache breakpoint, so that there is a part to put it on.</summary>
    private static JsonNode InstructionContent(ChatMessage message, bool cachePoints)
    {
        if (cachePoints)
        {
            var parts = new JsonArray();
            var marked = false;
            foreach (var text in message.Contents.OfType<TextContent>().Where(t => !string.IsNullOrEmpty(t.Text)))
            {
                parts.AddNode(new JsonObject { ["type"] = "input_text", ["text"] = text.Text });
                MarkCachePoint(parts, text);
                marked |= ((JsonObject)parts[^1]!).ContainsKey("prompt_cache_breakpoint");
            }

            if (marked)
            {
                return parts;
            }
        }

        return JsonValue.Create(message.Text);
    }

    private static JsonArray UserParts(IList<AIContent> contents, bool cachePoints = false)
    {
        var parts = new JsonArray();
        foreach (var content in contents)
        {
            var before = parts.Count;
            switch (content)
            {
                case TextContent text:
                    parts.AddNode(new JsonObject { ["type"] = "input_text", ["text"] = text.Text });
                    break;
                case DataContent data when data.HasTopLevelMediaType("image"):
                    parts.AddNode(ImagePart(data.Uri, data));
                    break;
                case DataContent data:
                    parts.AddNode(new JsonObject
                    {
                        ["type"] = "input_file",
                        ["filename"] = data.Name ?? DefaultFileName(data.MediaType),
                        ["file_data"] = data.Uri,
                    });
                    break;
                case UriContent uri when uri.HasTopLevelMediaType("image"):
                    parts.AddNode(ImagePart(uri.Uri.AbsoluteUri, uri));
                    break;
                case UriContent uri:
                    parts.AddNode(new JsonObject { ["type"] = "input_file", ["file_url"] = uri.Uri.AbsoluteUri });
                    break;
                case HostedFileContent file:
                    parts.AddNode(new JsonObject { ["type"] = "input_file", ["file_id"] = file.FileId });
                    break;
                // Approvals from the Suggest mode stay in the application history, and the tool loop turns them into a call and a result. The provider
                // does not need them, and rejecting them here would make the turn after an approval fail.
                case FunctionResultContent or TextReasoningContent or UsageContent or ErrorContent or ToolApprovalRequestContent or ToolApprovalResponseContent:
                    break;
                default:
                    throw new NotSupportedException(
                        $"Responses API: content of type {content.GetType().Name} in a user message is not supported.");
            }

            if (cachePoints && parts.Count > before)
            {
                MarkCachePoint(parts, content);
            }
        }

        return parts;
    }

    private static JsonObject FunctionOutput(FunctionResultContent result) => new()
    {
        ["type"] = "function_call_output",
        ["call_id"] = result.CallId,
        ["output"] = FunctionOutputValue(result.Result),
    };

    /// <summary>Function result: text, or an array of parts (input_text / input_image / input_file) when the tool returns files/images.</summary>
    private static JsonNode FunctionOutputValue(object? result)
    {
        result = ZiarnoJson.RestoreToolResult(result);
        IEnumerable<AIContent>? contents = result switch
        {
            TextContent => null,
            AIContent single => [single],
            IEnumerable<AIContent> list => list,
            _ => null,
        };

        if (contents is null)
        {
            return JsonValue.Create(ZiarnoJson.ToolResultToString(result));
        }

        var parts = UserParts([.. contents]);
        return parts.Count == 0 ? JsonValue.Create("") : parts;
    }

    private static void ApplyOptions(JsonObject body, ChatOptions options, OpenAISettings settings, IChatClient? client, bool stream)
    {
        if (options.MaxOutputTokens is { } maxOutputTokens)
        {
            body["max_output_tokens"] = maxOutputTokens;
        }

        var rawEffort = AsString(options.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.Effort))?.Trim().ToLowerInvariant();
        var effortText = OpenAIModels.Effort(options.ModelId, rawEffort switch
        {
            "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" => rawEffort,
            _ => options.Reasoning?.Effort is { } effort ? ReasoningLevels.ToApiString(effort) : null,
        });
        if (OpenAIModels.AcceptsSampling(options.ModelId, effortText))
        {
            if (options.Temperature is { } temperature)
            {
                body["temperature"] = temperature;
            }

            if (options.TopP is { } topP)
            {
                body["top_p"] = topP;
            }
        }

        if (effortText is not null || options.Reasoning?.Output is ReasoningOutput.Summary or ReasoningOutput.Full)
        {
            var node = new JsonObject();
            if (effortText is not null)
            {
                node["effort"] = effortText;
            }

            if (options.Reasoning?.Output is ReasoningOutput.Summary or ReasoningOutput.Full)
            {
                node["summary"] = options.Reasoning.Output == ReasoningOutput.Full ? "detailed" : "auto";
            }

            if (node.Count > 0)
            {
                body["reasoning"] = node;
            }
        }

        if (options.Tools is { Count: > 0 } tools)
        {
            var array = new JsonArray();
            var strictTools = StrictToolsFor(options, settings.StrictTools);
            foreach (var tool in tools)
            {
                array.AddNode(Tool(tool, strictTools));
            }

            body["tools"] = array;
        }

        if (ToolChoice(options.ToolMode) is { } toolChoice)
        {
            body["tool_choice"] = toolChoice;
        }

        if (options.AllowMultipleToolCalls is { } parallel)
        {
            body["parallel_tool_calls"] = parallel;
        }

        if (TextFormat(options.ResponseFormat, settings.StrictSchemas) is { } format)
        {
            body["text"] = new JsonObject { ["format"] = format };
        }

        // The "explicit" mode without breakpoints means no cache reads or writes; a write costs 1.25 × the input price.
        if (OpenAIModels.IsGpt6(options.ModelId)
            && string.Equals(AsString(options.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.PromptCacheTtl))?.Trim(), "off", StringComparison.OrdinalIgnoreCase))
        {
            Child(body, "prompt_cache_options")["mode"] = "explicit";
        }

        // text.verbosity and reasoning.context come from ChatOptions (ZiarnoKeys) or from the task (ModelDefaultsChatClient writes them under
        // the same keys); they are added next to the response format and the reasoning effort, not instead of them.
        if (AsString(options.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.Verbosity))?.Trim() is { Length: > 0 } verbosity)
        {
            Child(body, "text")["verbosity"] = verbosity;
        }

        if (AsString(options.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.ReasoningContext))?.Trim() is { Length: > 0 } context)
        {
            Child(body, "reasoning")["context"] = context;
        }

        if (options.AdditionalProperties is { } extra)
        {
            foreach (var (key, value) in extra)
            {
                if (PassThroughKeys.Contains(key))
                {
                    Merge(body, key, ToNode(value), topLevel: true);
                }
            }
        }

        // Escape hatch for new API parameters without waiting for a library release: RawRepresentationFactory returns a JsonObject that is merged
        // into the finished request like a JSON Merge Patch (RFC 7386): objects (reasoning, text) are merged field by field, null removes a
        // field, anything else replaces it; include is appended to. The escape hatch takes precedence over everything else.
        if (RawRequest.Read(options, client, settings.ProviderName, options.ModelId ?? "", body, stream) is { } overrides)
        {
            foreach (var (key, value) in overrides)
            {
                Merge(body, key, value, topLevel: true);
            }
        }
    }

    /// <summary>
    /// Strict mode of the request's tools: <see cref="ZiarnoKeys.StrictTools"/> from <c>ChatOptions.AdditionalProperties</c> (set by code or
    /// by the task) as a <c>bool</c>, text or a <c>JsonElement</c> after serialization; any other value means the provider setting.
    /// </summary>
    internal static bool StrictToolsFor(ChatOptions options, bool providerDefault) =>
        options.AdditionalProperties?.TryGetValue(ZiarnoKeys.StrictTools, out var value) == true
            ? value switch
            {
                bool flag => flag,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                JsonElement { ValueKind: JsonValueKind.False } => false,
                _ when bool.TryParse(AsString(value)?.Trim(), out var parsed) => parsed,
                _ => providerDefault,
            }
            : providerDefault;

    /// <summary>Object under the key, existing or new (a value of another type is replaced).</summary>
    private static JsonObject Child(JsonObject body, string key)
    {
        if (body[key] is JsonObject current)
        {
            return current;
        }

        var created = new JsonObject();
        body[key] = created;
        return created;
    }

    /// <summary>
    /// Merges a request field like a JSON Merge Patch (RFC 7386): an object into an object field by field (e.g. <c>reasoning.context</c>
    /// from the application stays next to <c>reasoning.effort</c> from the task), null removes the field, any other value replaces it.
    /// Exception: a top-level <c>include</c> is appended to, not replaced, because with store:false it must keep
    /// <c>reasoning.encrypted_content</c>; otherwise the next tool round would lose the reasoning.
    /// </summary>
    internal static void Merge(JsonObject target, string key, JsonNode? value, bool topLevel = false)
    {
        if (topLevel && key == "include" && value is JsonArray added && target["include"] is JsonArray current)
        {
            foreach (var entry in added)
            {
                if (entry is not null && !current.Any(existing => JsonNode.DeepEquals(existing, entry)))
                {
                    current.AddNode(entry.DeepClone());
                }
            }

            return;
        }

        if (value is null)
        {
            target.Remove(key);
            return;
        }

        if (value is JsonObject patch)
        {
            // An object going into an empty place is merged as well, so that a null inside it does not reach the request (RFC 7386).
            if (target[key] is not JsonObject into)
            {
                into = new JsonObject();
                target[key] = into;
            }

            foreach (var (child, childValue) in patch)
            {
                Merge(into, child, childValue);
            }

            return;
        }

        target[key] = value.DeepClone();
    }

    private static JsonObject Tool(AITool tool, bool strict) => tool switch
    {
        AIFunctionDeclaration function => FunctionTool(function, strict),
        HostedWebSearchTool => new JsonObject { ["type"] = "web_search" },
        _ => throw new NotSupportedException($"Responses API: a tool of type {tool.GetType().Name} is not supported."),
    };

    private static JsonObject FunctionTool(AIFunctionDeclaration function, bool strict)
    {
        var (schema, isStrict) = Schema(function.JsonSchema, strict && !StrictSchema.HasParameterThatCanOnlyBeOmitted(function.JsonSchema));
        if (isStrict)
        {
            DateFormatHints.Apply(schema);   // the enforced format alone lets a small model write a valid date with a wrong year
        }

        var node = new JsonObject
        {
            ["type"] = "function",
            ["name"] = function.Name,
            ["parameters"] = schema,
            ["strict"] = isStrict,
        };
        if (!string.IsNullOrWhiteSpace(function.Description))
        {
            node["description"] = function.Description;
        }

        return node;
    }

    private static JsonNode? ToolChoice(ChatToolMode? mode) => mode switch
    {
        null => null,
        NoneChatToolMode => "none",
        AutoChatToolMode => "auto",
        RequiredChatToolMode { RequiredFunctionName: { } name } => new JsonObject { ["type"] = "function", ["name"] = name },
        RequiredChatToolMode => "required",
        _ => null,
    };

    private static JsonObject? TextFormat(ChatResponseFormat? format, bool strict)
    {
        switch (format)
        {
            case ChatResponseFormatJson { Schema: { } jsonSchema } json:
                var (schema, isStrict) = Schema(jsonSchema, strict);
                DateFormatHints.Apply(schema);
                var node = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["name"] = SchemaName(json.SchemaName),
                    ["schema"] = schema,
                    ["strict"] = isStrict,
                };
                if (!string.IsNullOrWhiteSpace(json.SchemaDescription))
                {
                    node["description"] = json.SchemaDescription;
                }

                return node;
            case ChatResponseFormatJson:
                return new JsonObject { ["type"] = "json_object" };
            default:
                return null;
        }
    }

    /// <summary>Schema in its strict version when it can be expressed that way (<see cref="StrictSchema"/>); otherwise the original without strict.</summary>
    private static (JsonNode Schema, bool Strict) Schema(JsonElement schema, bool strict)
    {
        if (schema.ValueKind is not JsonValueKind.Object)
        {
            return (new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, false);
        }

        if (strict && StrictSchema.TryCreate(schema, requireAll: true) is { } transformed)
        {
            return (transformed, true);
        }

        return (JsonNode.Parse(schema.GetRawText()) ?? new JsonObject(), false);
    }

    private static string SchemaName(string? name)
    {
        var clean = SchemaNameCleaner().Replace(name ?? "", "_").Trim('_');
        if (clean.Length == 0)
        {
            return "response";
        }

        return clean.Length <= 64 ? clean : clean[..64];
    }

    /// <summary>An option value as JSON: a node, an element after serialization, or a plain object; always a copy.</summary>
    internal static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => JsonNode.Parse(element.GetRawText()),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        _ => JsonNode.Parse(ZiarnoJson.SerializeArguments(new Dictionary<string, object?> { ["v"] = value }))?["v"]?.DeepClone(),
    };

    private static string DefaultFileName(string mediaType) => mediaType switch
    {
        "application/pdf" => "document.pdf",
        "text/plain" => "document.txt",
        "text/csv" => "document.csv",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => "document.docx",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => "document.xlsx",
        _ => "file",
    };

    [GeneratedRegex("[^a-zA-Z0-9_-]")]
    private static partial Regex SchemaNameCleaner();
}

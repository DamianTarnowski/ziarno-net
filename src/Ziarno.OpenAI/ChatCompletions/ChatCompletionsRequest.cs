using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// Builds the <c>POST /chat/completions</c> request from a Microsoft.Extensions.AI conversation history.
/// <para>
/// Reasoning that the provider must get back (OpenRouter <c>reasoning_details</c> — Claude and Gemini thought signatures with
/// tools) is stored as text in the assistant message's <c>AdditionalProperties</c> under <see cref="ReasoningDetailsKey"/>
/// together with the provider and the model. It goes back to the API unchanged only to the same configured provider and the same model,
/// because a provider rejects a signature from another model.
/// </para>
/// </summary>
internal static partial class ChatCompletionsRequest
{
    /// <summary>Raw <c>reasoning_details</c> array of a model turn (JSON as text).</summary>
    public const string ReasoningDetailsKey = "ziarno.chat_completions.reasoning_details";

    /// <summary>
    /// The server gave the reasoning in <c>reasoning_content</c>. DeepSeek and other models that think between tool calls refuse the next
    /// request without it, so it goes back with the calls of that turn; the text itself is the <see cref="TextReasoningContent"/> of the message.
    /// </summary>
    public const string ReasoningContentKey = "ziarno.chat.reasoning_content";
    internal const string ThinkingBlocksKey = "ziarno.chat_completions.thinking_blocks";
    internal const string ThinkingScopeKey = "ziarno.chat_completions.thinking_scope";

    /// <summary>The model that generated <see cref="ReasoningDetailsKey"/>.</summary>
    public const string ReasoningModelKey = "ziarno.chat_completions.model";

    /// <summary>The configured provider that generated <see cref="ReasoningDetailsKey"/>.</summary>
    public const string ReasoningProviderKey = "ziarno.chat_completions.provider";

    /// <summary>Keys of <see cref="ChatOptions.AdditionalProperties"/> passed directly into the request (OpenAI and OpenRouter).</summary>
    private static readonly HashSet<string> PassThroughKeys = new(StringComparer.Ordinal)
    {
        "user", "metadata", "service_tier", "prompt_cache_key", "safety_identifier", "logit_bias", "logprobs", "top_logprobs",
        "min_p", "top_a", "repetition_penalty", "verbosity", "provider", "models", "transforms", "plugins", "route",
    };

    public static JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options, ChatCompletionsSettings settings, bool stream, IChatClient? client = null) =>
        Build(messages, options, settings, stream, client, out _);

    internal static JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options, ChatCompletionsSettings settings,
        bool stream, IChatClient? client, out string? thinkingScope)
    {
        var model = options?.ModelId;
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException(
                $"{settings.ProviderName}: ChatOptions.ModelId (the model name) is missing. In Ziarno it is set by the task or by ChatModel().");
        }

        var instructions = options?.Instructions;
        thinkingScope = settings.ThinkingScope;
        if (thinkingScope is not null && (options?.RawRepresentationFactory is not null ||
            options?.AdditionalProperties?.Keys.Any(k => k is "models" or "route" or "provider" or "transforms" or "plugins") == true))
            throw new LlmException(LlmErrorKind.InvalidRequest, "Bound reasoning blocks require a fixed route.", settings.ProviderName, model)
                { ChatRecovery = ChatRecoveryMode.Stop };
        if (thinkingScope is not null && options?.AdditionalProperties is { } metadata && (metadata.ContainsKey("user") || metadata.ContainsKey("metadata")))
        {
            var user = ResponsesRequest.ToNode(metadata.GetValueOrDefault("user"));
            var tags = ResponsesRequest.ToNode(metadata.GetValueOrDefault("metadata"));
            if (user is not null || tags is not null)
            {
                var binding = new JsonArray(thinkingScope, user, tags);
                thinkingScope = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(binding.ToJsonString())));
            }
        }
        var formatInstruction = FormatInstruction(options?.ResponseFormat, settings.StructuredOutput);
        if (formatInstruction is not null)
        {
            instructions = string.IsNullOrEmpty(instructions) ? formatInstruction : instructions + "\n\n" + formatInstruction;
        }

        string? cacheTtl = null;
        if (settings.ForwardCacheBreakpoints)
            cacheTtl = options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.PromptCacheTtl, out var raw) == true
                && string.Equals(AsString(raw), "1h", StringComparison.OrdinalIgnoreCase) ? "1h" : "5m";
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = Messages(messages, instructions, model, settings.ProviderName, thinkingScope, cacheTtl, settings.InlinePdfFiles),
        };

        // Fixed fields from the provider configuration (e.g. OpenRouter routing) go first; request options override them (objects are merged
        // field by field like JSON Merge Patch), and the model and messages stay untouched.
        if (settings.ExtraBody is { } extra)
        {
            foreach (var (key, value) in extra)
            {
                if (key is not ("model" or "messages"))
                {
                    ResponsesRequest.Merge(body, key, value?.DeepClone());
                }
            }
        }

        if (options is not null)
        {
            ApplyOptions(body, options, settings);
        }

        if (stream)
        {
            body["stream"] = true;
            if (settings.StreamUsage)
            {
                body["stream_options"] = new JsonObject { ["include_usage"] = true };
            }
        }

        // The escape hatch from code comes last: merged like JSON Merge Patch, it takes precedence over everything.
        if (RawRequest.Read(options, client, settings.ProviderName, model, body, stream) is { } overrides)
        {
            foreach (var (key, value) in overrides)
            {
                ResponsesRequest.Merge(body, key, value);
            }
        }

        return body;
    }

    internal static JsonArray Messages(IEnumerable<ChatMessage> messages, string? instructions, string model, string provider,
        string? thinkingScope = null, string? cacheTtl = null, bool inlinePdfFiles = false)
    {
        var array = new JsonArray();
        if (instructions is { Length: > 0 })
        {
            array.AddNode(new JsonObject { ["role"] = "system", ["content"] = instructions });
        }

        foreach (var message in ToolResultTurns.Separate(messages))
        {
            // Tool results always go as "tool" messages right after the call, including those the application put into a user message;
            // in an assistant message (call and result together) they go after it, because a result must follow tool_calls.
            if (message.Role != ChatRole.Assistant)
            {
                AddToolResults(array, message);
            }

            if (message.Role == ChatRole.Tool)
            {
                continue;
            }

            if (message.Role == ChatRole.System || string.Equals(message.Role.Value, "developer", StringComparison.OrdinalIgnoreCase))
            {
                // Only OpenAI knows "developer"; compatible servers and OpenRouter get a regular system instruction.
                if (message.Text is { Length: > 0 } system)
                {
                    JsonNode content = system;
                    if (cacheTtl is not null && message.Contents.OfType<TextContent>().Any(HasCacheBreakpoint))
                        content = UserContent([.. message.Contents.OfType<TextContent>()], cacheTtl)!;
                    array.AddNode(new JsonObject { ["role"] = "system", ["content"] = content });
                }
            }
            else if (message.Role == ChatRole.Assistant)
            {
                if (Assistant(message, model, provider, thinkingScope) is { } assistant)
                {
                    array.AddNode(assistant);
                }

                AddToolResults(array, message);
            }
            else if (UserContent(message.Contents, cacheTtl, inlinePdfFiles) is { } content)
            {
                array.AddNode(new JsonObject { ["role"] = "user", ["content"] = content });
            }
        }

        return array;
    }

    private static void AddToolResults(JsonArray array, ChatMessage message)
    {
        foreach (var result in message.Contents.OfType<FunctionResultContent>())
        {
            array.AddNode(new JsonObject
            {
                ["role"] = "tool",
                ["tool_call_id"] = result.CallId,
                ["content"] = ZiarnoJson.ToolResultToString(result.Result),
            });
        }
    }

    private static JsonObject? Assistant(ChatMessage message, string model, string provider, string? thinkingScope)
    {
        var text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
        var calls = new JsonArray();
        foreach (var call in message.Contents.OfType<FunctionCallContent>())
        {
            calls.AddNode(new JsonObject
            {
                ["id"] = call.CallId,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = ZiarnoJson.SerializeArguments(call.Arguments) },
            });
        }

        var properties = message.AdditionalProperties;
        var signed = properties is not null && (properties.ContainsKey(ThinkingScopeKey) || properties.ContainsKey(ThinkingBlocksKey));
        if (text.Length == 0 && calls.Count == 0 && !signed)
        {
            // A turn with only reasoning, or approvals from Suggest mode: no empty message (some servers reject it).
            return null;
        }

        var node = new JsonObject { ["role"] = "assistant", ["content"] = text.Length > 0 ? text : null };
        if (calls.Count > 0)
        {
            node["tool_calls"] = calls;
        }

        if (signed)
        {
            if (thinkingScope is null || !properties!.TryGetValue(ThinkingScopeKey, out var savedScope)
                || !string.Equals(AsString(savedScope), thinkingScope, StringComparison.Ordinal)
                || RecordedReasoning(message, model, provider, ThinkingBlocksKey) is not { } blocks)
                throw new LlmException(LlmErrorKind.InvalidRequest, "The signed blocks belong to a different route or revision.", provider, model)
                    { ChatRecovery = ChatRecoveryMode.Stop };
            node["thinking_blocks"] = blocks;
        }
        else if (RecordedReasoning(message, model, provider, ReasoningDetailsKey) is { } details)
            node["reasoning_details"] = details;
        else if (calls.Count > 0 && message.AdditionalProperties?.ContainsKey(ReasoningContentKey) == true && SameOrigin(message, model, provider, StringComparison.OrdinalIgnoreCase)
            && string.Concat(message.Contents.OfType<TextReasoningContent>().Select(r => r.Text)) is { Length: > 0 } reasoning)
            node["reasoning_content"] = reasoning;

        return node;
    }

    /// <summary>Recorded <c>reasoning_details</c>, only for the same provider and model; a corrupted record is skipped.</summary>
    private static JsonArray? RecordedReasoning(ChatMessage message, string model, string provider, string key)
    {
        var comparison = key == ThinkingBlocksKey ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (message.AdditionalProperties is not { } properties
            || !properties.TryGetValue(key, out var raw)
            || AsString(raw) is not { Length: > 0 } json
            || !SameOrigin(message, model, provider, comparison))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonArray is { Count: > 0 } array ? array : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool SameOrigin(ChatMessage message, string model, string provider, StringComparison comparison) =>
        message.AdditionalProperties is { } properties
        && properties.TryGetValue(ReasoningModelKey, out var recordedModel) && string.Equals(AsString(recordedModel), model, comparison)
        && properties.TryGetValue(ReasoningProviderKey, out var recordedProvider) && string.Equals(AsString(recordedProvider), provider, comparison);

    /// <summary>User content: text alone as a string, with images an array of parts; null when there is nothing to send.</summary>
    private static JsonNode? UserContent(IList<AIContent> contents, string? cacheTtl, bool inlinePdfFiles = false)
    {
        var parts = new JsonArray();
        var onlyText = true;
        foreach (var content in contents)
        {
            JsonObject part;
            switch (content)
            {
                case TextContent text when string.IsNullOrEmpty(text.Text):
                    continue;   // empty part: some providers (Anthropic behind OpenRouter) reject empty content
                case TextContent text:
                    part = new JsonObject { ["type"] = "text", ["text"] = text.Text };
                    break;
                case DataContent data when data.HasTopLevelMediaType("image"):
                    part = ImagePart(data.Uri, data);
                    onlyText = false;
                    break;
                case DataContent pdf when inlinePdfFiles && string.Equals(pdf.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase):
                    part = new JsonObject { ["type"] = "file", ["file"] = new JsonObject { ["filename"] = "document.pdf", ["file_data"] = pdf.Uri } };
                    onlyText = false;
                    break;
                case UriContent uri when uri.HasTopLevelMediaType("image"):
                    part = ImagePart(uri.Uri.AbsoluteUri, uri);
                    onlyText = false;
                    break;
                case FunctionResultContent or TextReasoningContent or UsageContent or ErrorContent or ToolApprovalRequestContent or ToolApprovalResponseContent:
                    continue;
                default:
                    throw new NotSupportedException(
                        $"chat/completions: content of type {content.GetType().Name} ({(content as DataContent)?.MediaType ?? (content as UriContent)?.MediaType}) "
                        + "in a user message is not supported — only text and images.");
            }
            if (cacheTtl is not null && HasCacheBreakpoint(content))
            {
                var control = new JsonObject { ["type"] = "ephemeral" };
                if (cacheTtl == "1h") control["ttl"] = "1h";
                part["cache_control"] = control;
                onlyText = false;
            }
            parts.AddNode(part);
        }

        if (parts.Count == 0)
        {
            return null;
        }

        return onlyText ? string.Concat(parts.Select(p => (string?)p!["text"])) : parts;
    }

    private static bool HasCacheBreakpoint(AIContent content) =>
        content.AdditionalProperties?.TryGetValue(ZiarnoKeys.CacheBreakpoint, out var marked) == true
        && marked is true or JsonElement { ValueKind: JsonValueKind.True };

    /// <summary>Image with an optional detail level from <see cref="ZiarnoKeys.ImageDetail"/> (<c>low</c> / <c>high</c> / <c>auto</c>).</summary>
    private static JsonObject ImagePart(string url, AIContent content)
    {
        var image = new JsonObject { ["url"] = url };
        if (content.AdditionalProperties?.TryGetValue(ZiarnoKeys.ImageDetail, out var value) == true
            && AsString(value)?.Trim().ToLowerInvariant() is ("low" or "high" or "auto") and var detail)
        {
            image["detail"] = detail;
        }

        return new JsonObject { ["type"] = "image_url", ["image_url"] = image };
    }

    private static void ApplyOptions(JsonObject body, ChatOptions options, ChatCompletionsSettings settings)
    {
        if (options.MaxOutputTokens is { } maxOutputTokens)
        {
            body[settings.MaxTokensParameter] = maxOutputTokens;
        }

        if (options.Temperature is { } temperature)
        {
            body["temperature"] = temperature;
        }

        if (options.TopP is { } topP)
        {
            body["top_p"] = topP;
        }

        if (options.TopK is { } topK)
        {
            body["top_k"] = topK;
        }

        if (options.FrequencyPenalty is { } frequency)
        {
            body["frequency_penalty"] = frequency;
        }

        if (options.PresencePenalty is { } presence)
        {
            body["presence_penalty"] = presence;
        }

        if (options.Seed is { } seed)
        {
            body["seed"] = seed;
        }

        if (options.StopSequences is { Count: > 0 } stop)
        {
            body["stop"] = new JsonArray([.. stop.Select(s => JsonValue.Create(s))]);
        }

        if (options.Reasoning is { } reasoning)
        {
            ApplyReasoning(body, reasoning, settings.Reasoning);
        }

        if (options.Tools is { Count: > 0 } tools)
        {
            var strict = ResponsesRequest.StrictToolsFor(options, settings.StrictTools);
            var array = new JsonArray();
            foreach (var tool in tools)
            {
                array.AddNode(tool switch
                {
                    AIFunctionDeclaration function => FunctionTool(function, strict),
                    _ => throw new NotSupportedException($"chat/completions: tool of type {tool.GetType().Name} is not supported (functions only)."),
                });
            }

            body["tools"] = array;
            if (options.AllowMultipleToolCalls is { } parallel)
            {
                body["parallel_tool_calls"] = parallel;
            }
        }

        // The last round after the tool limit is sent with the definitions and tool_choice: none.
        if (ToolChoice(options.ToolMode) is { } toolChoice && body["tools"] is not null)
        {
            body["tool_choice"] = toolChoice;
        }

        if (ResponseFormat(options.ResponseFormat, settings) is { } format)
        {
            body["response_format"] = format;
        }

        if (options.AdditionalProperties is { } extra)
        {
            foreach (var (key, value) in extra)
            {
                if (PassThroughKeys.Contains(key) && ResponsesRequest.ToNode(value) is { } node)
                {
                    ResponsesRequest.Merge(body, key, node);
                }
            }
        }
    }

    /// <summary>
    /// Ziarno reasoning level: <c>reasoning_effort</c> (OpenAI, Ollama, vLLM) or the OpenRouter <c>reasoning</c> object
    /// (<c>effort</c> from <c>none</c> to <c>xhigh</c>; <c>exclude</c> when the application does not want the reasoning content).
    /// </summary>
    private static void ApplyReasoning(JsonObject body, ReasoningOptions reasoning, ReasoningParameterMode mode)
    {
        switch (mode)
        {
            case ReasoningParameterMode.Effort when reasoning.Effort is { } effort:
                body["reasoning_effort"] = ReasoningLevels.ToApiString(effort);
                break;
            case ReasoningParameterMode.Object:
                var node = new JsonObject();
                if (reasoning.Effort is { } level)
                {
                    node["effort"] = ReasoningLevels.ToApiString(level);
                }

                if (reasoning.Output == ReasoningOutput.None)
                {
                    node["exclude"] = true;
                }

                if (node.Count > 0)
                {
                    body["reasoning"] = node;
                }

                break;
        }
    }

    private static JsonObject FunctionTool(AIFunctionDeclaration function, bool strict)
    {
        var (schema, isStrict) = Schema(function.JsonSchema, strict && !StrictSchema.HasParameterThatCanOnlyBeOmitted(function.JsonSchema));
        if (isStrict)
        {
            DateFormatHints.Apply(schema);   // the enforced format alone lets a small model write a valid date with a wrong year
        }

        var definition = new JsonObject { ["name"] = function.Name };
        if (!string.IsNullOrWhiteSpace(function.Description))
        {
            definition["description"] = function.Description;
        }

        definition["parameters"] = schema;
        if (isStrict)
        {
            definition["strict"] = true;
        }

        return new JsonObject { ["type"] = "function", ["function"] = definition };
    }

    private static JsonNode? ToolChoice(ChatToolMode? mode) => mode switch
    {
        NoneChatToolMode => "none",
        AutoChatToolMode => "auto",
        RequiredChatToolMode { RequiredFunctionName: { } name } => new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = name },
        },
        RequiredChatToolMode => "required",
        _ => null,
    };

    private static JsonObject? ResponseFormat(ChatResponseFormat? format, ChatCompletionsSettings settings)
    {
        switch (format)
        {
            case ChatResponseFormatJson { Schema: { } jsonSchema } json when settings.StructuredOutput == StructuredOutputMode.JsonSchema:
                var (schema, isStrict) = Schema(jsonSchema, settings.StrictSchemas);
                DateFormatHints.Apply(schema);
                var definition = new JsonObject { ["name"] = SchemaName(json.SchemaName) };
                if (!string.IsNullOrWhiteSpace(json.SchemaDescription))
                {
                    definition["description"] = json.SchemaDescription;
                }

                definition["strict"] = isStrict;
                definition["schema"] = schema;
                return new JsonObject { ["type"] = "json_schema", ["json_schema"] = definition };
            case ChatResponseFormatJson when settings.StructuredOutput != StructuredOutputMode.Instructions:
                return new JsonObject { ["type"] = "json_object" };
            default:
                return null;
        }
    }

    /// <summary>
    /// Format instruction for a schema that is not sent in <c>response_format</c> (<c>StructuredOutput: JsonObject</c> or
    /// <c>Instructions</c>), like for Anthropic with a schema above the limit: it says explicitly that the schema describes the fields and is
    /// not the response.
    /// </summary>
    internal static string? FormatInstruction(ChatResponseFormat? format, StructuredOutputMode mode)
    {
        if (format is not ChatResponseFormatJson json || mode == StructuredOutputMode.JsonSchema && json.Schema is not null)
        {
            return null;
        }

        if (json.Schema is not { } schema)
        {
            // OpenAI json_object requires the word "JSON" in the messages; without response_format this is the only format hint.
            return (ZiarnoTexts.Language == ZiarnoLanguage.Polish
                ? "Odpowiedz wyłącznie poprawnym obiektem JSON, bez żadnego innego tekstu."
                : "Respond only with a valid JSON object, without any other text.");
        }

        var text = schema.GetRawText();
        try
        {
            if (JsonNode.Parse(text) is JsonObject parsed && parsed.Remove("$schema"))
            {
                text = parsed.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // Unreadable schema: sent unchanged.
        }

        return (ZiarnoTexts.Language == ZiarnoLanguage.Polish
            ? "Odpowiedz wyłącznie poprawnym JSON-em zgodnym z tym schematem JSON, bez żadnego innego tekstu. Zwróć dane (wartości pól), "
            : "Respond only with valid JSON that conforms to this JSON schema, without any other text. Return the data (field values), ")
            + (ZiarnoTexts.Language == ZiarnoLanguage.Polish
                ? "a nie sam schemat — schemat tylko opisuje pola i typy odpowiedzi:\n"
                : "not the schema itself — the schema only describes the fields and types of the response:\n") + text;
    }

    /// <summary>The strict version of the schema when it can be written that way (<see cref="StrictSchema"/>); otherwise the original without strict.</summary>
    private static (JsonNode Schema, bool Strict) Schema(JsonElement schema, bool strict)
    {
        // No schema or an empty {} (a declaration without parameters): some providers require an explicit object.
        if (schema.ValueKind is not JsonValueKind.Object || !schema.EnumerateObject().Any())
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
        return clean.Length == 0 ? "response" : clean.Length <= 64 ? clean : clean[..64];
    }

    private static string? AsString(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };

    [GeneratedRegex("[^a-zA-Z0-9_-]")]
    private static partial Regex SchemaNameCleaner();
}

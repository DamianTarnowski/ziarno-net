using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Builds the <c>generateContent</c> request. Gemini 3 requires a model turn with function calls to come back in the next round with its
/// thought signatures (<c>thoughtSignature</c>), so the whole array of response parts is stored as JSON text in the message's
/// <c>AdditionalProperties</c> (<see cref="ContentKey"/>) and sent back verbatim, only to the same provider and model and only when it
/// matches the message contents (like a Responses API turn in Ziarno.OpenAI).
/// </summary>
internal static class GeminiRequest
{
    public const string ContentKey = "ziarno.google.content";
    public const string ContentModelKey = "ziarno.google.model";
    public const string ContentProviderKey = "ziarno.google.provider";

    /// <summary>Prefix of a call identifier assigned locally when the model gave no <c>id</c> (it is not sent back to the API).</summary>
    public const string LocalCallPrefix = "ziarno-call-";

    /// <summary>
    /// Substitute signature for function calls replayed without the original turn (another model, a history without the stored turn); this is
    /// the way documented by Google for calls that Gemini 3 did not generate itself.
    /// </summary>
    public const string SkipSignature = "skip_thought_signature_validator";

    private static readonly HashSet<string> PassThroughKeys = new(StringComparer.Ordinal)
    {
        "safetySettings", "cachedContent", "labels",
    };

    public static JsonObject Build(IEnumerable<ChatMessage> messages, ChatOptions? options, string providerName, IChatClient? client = null)
    {
        var model = options?.ModelId;
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException($"{providerName}: ChatOptions.ModelId (the Gemini model name) is missing.");
        }

        var system = new List<string>();
        if (options?.Instructions is { Length: > 0 } instructions)
        {
            system.Add(instructions);
        }

        var contents = new JsonArray();
        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in ToolResultTurns.Separate(messages))
        {
            if (message.Role == ChatRole.System || message.Role.Value == "developer")
            {
                if (message.Text is { Length: > 0 } text)
                {
                    system.Add(text);
                }

                continue;
            }

            if (message.Role == ChatRole.Assistant)
            {
                Append(contents, "model", ModelParts(message, model, providerName, callNames));
                continue;
            }

            Append(contents, "user", UserParts(message, callNames));
        }

        var body = new JsonObject();
        if (system.Count > 0)
        {
            body["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray().AddNode(new JsonObject { ["text"] = string.Join("\n\n", system) }),
            };
        }

        body["contents"] = contents;
        if (options is not null)
        {
            ApplyOptions(body, options, providerName, model, client);
        }

        return body;
    }

    /// <summary>
    /// Consecutive contents of the same role are merged, except text directly after tool results: Gemini 3.8 Flash rejects a turn with
    /// <c>functionResponse</c> and text together (400 "Requests ending with a model turn are not supported") but accepts two consecutive
    /// "user" turns (measured in November 2026 with the reminder sent after an empty turn).
    /// </summary>
    private static void Append(JsonArray contents, string role, JsonArray parts)
    {
        if (parts.Count == 0)
        {
            return;
        }

        if (contents.Count > 0 && contents[^1] is JsonObject last && Str(last["role"]) == role && last["parts"] is JsonArray existing
            && !(existing.Any(p => p?["functionResponse"] is not null) && !parts.Any(p => p?["functionResponse"] is not null)))
        {
            foreach (var part in parts)
            {
                existing.AddNode(part?.DeepClone());
            }

            return;
        }

        contents.AddNode(new JsonObject { ["role"] = role, ["parts"] = parts });
    }

    private static JsonArray ModelParts(ChatMessage message, string model, string provider, Dictionary<string, string> callNames)
    {
        foreach (var call in message.Contents.OfType<FunctionCallContent>())
        {
            callNames[call.CallId] = call.Name;
        }

        if (TryGetRecorded(message, model, provider, out var recorded))
        {
            return (JsonArray)recorded.DeepClone();
        }

        var parts = new JsonArray();
        var text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
        if (text.Length > 0)
        {
            parts.AddNode(new JsonObject { ["text"] = text });
        }

        var first = true;
        foreach (var call in message.Contents.OfType<FunctionCallContent>())
        {
            var functionCall = new JsonObject { ["name"] = call.Name, ["args"] = ZiarnoJson.ArgumentsToNode(call.Arguments) };
            if (!call.CallId.StartsWith(LocalCallPrefix, StringComparison.Ordinal))
            {
                functionCall["id"] = call.CallId;
            }

            var part = new JsonObject { ["functionCall"] = functionCall };
            if (first)
            {
                // With parallel calls only the first part has a signature.
                part["thoughtSignature"] = SkipSignature;
                first = false;
            }

            parts.AddNode(part);
        }

        return parts;
    }

    private static bool TryGetRecorded(ChatMessage message, string model, string provider, out JsonArray parts)
    {
        parts = [];
        if (message.AdditionalProperties is not { } properties
            || !properties.TryGetValue(ContentKey, out var raw)
            || AsString(raw) is not { Length: > 0 } json
            || !properties.TryGetValue(ContentModelKey, out var recordedModel)
            || !string.Equals(AsString(recordedModel), model, StringComparison.OrdinalIgnoreCase)
            || !properties.TryGetValue(ContentProviderKey, out var recordedProvider)
            || !string.Equals(AsString(recordedProvider), provider, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonArray array || !MatchesContents(array, message))
            {
                return false;
            }

            parts = array;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The stored turn matches the visible content: text (without thoughts) and the function calls in order (names, arguments and identifiers).</summary>
    private static bool MatchesContents(JsonArray parts, ChatMessage message)
    {
        var text = new StringBuilder();
        var calls = new List<JsonObject>();
        foreach (var part in parts.OfType<JsonObject>())
        {
            if (part["thought"] is JsonValue thought && thought.TryGetValue<bool>(out var isThought) && isThought)
            {
                continue;
            }

            text.Append(Str(part["text"]));
            if (part["functionCall"] is JsonObject call)
            {
                calls.Add(call);
            }
        }

        var visible = message.Contents.OfType<FunctionCallContent>().ToList();

        return string.Equals(text.ToString(), string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text)), StringComparison.Ordinal)
            && calls.Count == visible.Count
            && calls.Zip(visible).All(c => (Str(c.First["name"]) ?? "") == c.Second.Name && SameId(Str(c.First["id"]), c.Second.CallId)
                && ZiarnoJson.SameArguments(c.First["args"]?.ToJsonString(), c.Second));
    }

    /// <summary>A call without an identifier from Gemini has a local one in the history; it differs in every response and is never sent.</summary>
    private static bool SameId(string? recorded, string visible) =>
        recorded is { Length: > 0 } ? recorded == visible : visible.StartsWith(LocalCallPrefix, StringComparison.Ordinal);

    private static JsonArray UserParts(ChatMessage message, Dictionary<string, string> callNames)
    {
        var parts = new JsonArray();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case FunctionResultContent result:
                    parts.AddNode(FunctionResponse(result, callNames));
                    break;
                case TextContent text when message.Role != ChatRole.Tool && text.Text.Length > 0:
                    parts.AddNode(new JsonObject { ["text"] = text.Text });
                    break;
                case DataContent data:
                    var inline = InlineData(data);
                    if (data.AdditionalProperties?.TryGetValue(ZiarnoKeys.CacheBreakpoint, out var cache) == true
                        && cache is true or JsonElement { ValueKind: JsonValueKind.True })   // JsonElement: the message was read back from storage
                    {
                        // The same large file in successive calls (page windows of a PDF) is a candidate for the explicit cache (GeminiContextCache).
                        inline[GeminiContextCache.DocumentMarker] = true;
                    }

                    parts.AddNode(inline);
                    break;
                case UriContent uri:
                    // Nazwa obiektu Cloud Storage (gs://) nie jest kodowana procentowo.
                    parts.AddNode(new JsonObject
                    {
                        ["fileData"] = new JsonObject
                        {
                            ["mimeType"] = uri.MediaType,
                            ["fileUri"] = uri.Uri is { IsAbsoluteUri: true, Scheme: "https" or "http" } ? uri.Uri.AbsoluteUri : uri.Uri.ToString(),
                        },
                    });
                    break;
                // Approvals from Suggest mode stay in the application history, and the tool loop turns them into a call and a result; the provider
                // does not need them, and they must not cause an exception in the turn after an approval.
                case TextContent or TextReasoningContent or UsageContent or ErrorContent or ToolApprovalRequestContent or ToolApprovalResponseContent:
                    break;
                default:
                    throw new NotSupportedException($"Gemini: content of type {content.GetType().Name} in a user message is not supported.");
            }
        }

        return parts;
    }

    /// <summary>
    /// Request body differences between the Gemini API and Vertex (verified live in November 2026 on gemini-3.6-flash): <c>safetySettings</c>
    /// has no <c>method</c> field (Vertex: <c>SEVERITY</c>/<c>PROBABILITY</c>; the Gemini API returns a 400 "Unknown name "method""), and the
    /// Gemini API does not read <c>gs://</c> files (Cloud Storage), so an exception is thrown right away instead of a 400 from the provider;
    /// Files API and HTTPS addresses are sent as they are. The other fields (<c>labels</c>, which is accepted, <c>parametersJsonSchema</c>,
    /// <c>responseJsonSchema</c>, <c>thinkingConfig</c>, <c>googleSearch</c>, <c>cachedContent</c>) are shared.
    /// </summary>
    internal static void AdaptForGeminiApi(JsonObject body, string providerName)
    {
        if (body["safetySettings"] is JsonArray safety)
        {
            foreach (var setting in safety.OfType<JsonObject>())
            {
                setting.Remove("method");
            }
        }

        if (body["contents"] is JsonArray contents)
        {
            foreach (var part in contents.OfType<JsonObject>().Select(c => c["parts"]).OfType<JsonArray>().SelectMany(p => p).OfType<JsonObject>())
            {
                if (Str(part["fileData"]?["fileUri"]) is { } uri && uri.StartsWith("gs://", StringComparison.OrdinalIgnoreCase))
                {
                    throw new NotSupportedException(
                        $"{providerName}: the Gemini API does not read files from Cloud Storage ({uri}); send the bytes (DataContent) or a Files API address, or use the Vertex type.");
                }
            }
        }
    }

    private static JsonObject InlineData(DataContent data) => new()
    {
        ["inlineData"] = new JsonObject { ["mimeType"] = data.MediaType, ["data"] = data.Base64Data.ToString() },
    };

    /// <summary>Function result as <c>functionResponse</c> with the same <c>id</c>; files from the tool as <c>inlineData</c> in <c>parts</c>.</summary>
    private static JsonObject FunctionResponse(FunctionResultContent result, Dictionary<string, string> callNames)
    {
        var response = new JsonObject
        {
            ["name"] = callNames.TryGetValue(result.CallId, out var name) ? name : "tool",
        };
        if (!result.CallId.StartsWith(LocalCallPrefix, StringComparison.Ordinal))
        {
            response["id"] = result.CallId;
        }

        var files = new JsonArray();
        JsonNode? output;
        switch (ZiarnoJson.RestoreToolResult(result.Result))
        {
            case DataContent data:
                files.AddNode(InlineData(data));
                output = JsonValue.Create((ZiarnoTexts.Language == ZiarnoLanguage.Polish ? "Załączono plik." : "File attached."));
                break;
            case IEnumerable<AIContent> list:
                var texts = new StringBuilder();
                foreach (var item in list)
                {
                    if (item is DataContent file)
                    {
                        files.AddNode(InlineData(file));
                    }
                    else if (item is TextContent text)
                    {
                        texts.Append(text.Text);
                    }
                    else if (item is not null)
                    {
                        // A file given by address or identifier is not attached here, so the model gets that instead of a false "Files attached.".
                        texts.Append(texts.Length > 0 ? "\n" : "").Append(ZiarnoJson.ToolResultToString(new[] { item }));
                    }
                }

                output = JsonValue.Create(texts.Length > 0 || files.Count == 0 ? texts.ToString() : (ZiarnoTexts.Language == ZiarnoLanguage.Polish
                    ? "Załączono pliki."
                    : "Files attached."));
                break;
            case JsonElement element:
                output = JsonNode.Parse(element.GetRawText());
                break;
            default:
                output = JsonValue.Create(ZiarnoJson.ToolResultToString(result.Result));
                break;
        }

        response["response"] = new JsonObject { [ZiarnoJson.IsFailedToolResult(result) ? "error" : "output"] = output };
        if (files.Count > 0)
        {
            response["parts"] = files;
        }

        return new JsonObject { ["functionResponse"] = response };
    }

    /// <summary>The schema in the form that Gemini reads: a type with derived types written by System.Text.Json is refused or not kept otherwise.</summary>
    internal static JsonNode? Schema(JsonElement schema)
    {
        var node = JsonNode.Parse(schema.GetRawText());
        SchemaEdit.ForEach(node, static s =>
        {
            SchemaEdit.ConstToEnum(s);
            SchemaEdit.RequireInAlternatives(s);
        });
        return node;
    }

    private static void ApplyOptions(JsonObject body, ChatOptions options, string providerName, string model, IChatClient? client)
    {
        if (options.Tools is { Count: > 0 } tools)
        {
            var declarations = new JsonArray();
            var builtIn = new JsonArray();
            foreach (var tool in tools)
            {
                switch (tool)
                {
                    case AIFunctionDeclaration function:
                        var declaration = new JsonObject
                        {
                            ["name"] = function.Name,
                            ["parametersJsonSchema"] = function.JsonSchema.ValueKind is JsonValueKind.Object
                                ? Schema(function.JsonSchema)
                                : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                        };
                        if (!string.IsNullOrWhiteSpace(function.Description))
                        {
                            declaration["description"] = function.Description;
                        }

                        declarations.AddNode(declaration);
                        break;
                    case HostedWebSearchTool:
                        builtIn.AddNode(new JsonObject { ["googleSearch"] = new JsonObject() });
                        break;
                    default:
                        throw new NotSupportedException($"Gemini: a tool of type {tool.GetType().Name} is not supported.");
                }
            }

            var array = new JsonArray();
            if (declarations.Count > 0)
            {
                array.AddNode(new JsonObject { ["functionDeclarations"] = declarations });
            }

            foreach (var item in builtIn)
            {
                array.AddNode(item?.DeepClone());
            }

            body["tools"] = array;
        }

        if (options.ToolMode is { } mode)
        {
            var config = new JsonObject
            {
                ["mode"] = mode switch
                {
                    NoneChatToolMode => "NONE",
                    RequiredChatToolMode => "ANY",
                    _ => "AUTO",
                },
            };
            if (mode is RequiredChatToolMode { RequiredFunctionName: { } required })
            {
                config["allowedFunctionNames"] = new JsonArray().AddNode(JsonValue.Create(required));
            }

            body["toolConfig"] = new JsonObject { ["functionCallingConfig"] = config };
        }

        var generation = new JsonObject();
        if (options.MaxOutputTokens is { } max)
        {
            generation["maxOutputTokens"] = max;
        }

        // The Gemini 4 family (gemini-4-carbon, gemini-4-argon) omits custom sampling parameters (temperature, topP, topK), because Google's
        // documentation recommends the model's default sampling; RawRepresentationFactory below can still force them.
        if (!IsGemini4(model))
        {
            if (options.Temperature is { } temperature)
            {
                generation["temperature"] = temperature;
            }

            if (options.TopP is { } topP)
            {
                generation["topP"] = topP;
            }

            if (options.TopK is { } topK)
            {
                generation["topK"] = topK;
            }
        }

        if (options.Seed is { } seed)
        {
            generation["seed"] = seed;
        }

        if (options.StopSequences is { Count: > 0 } stop)
        {
            generation["stopSequences"] = new JsonArray([.. stop.Select(s => JsonValue.Create(s))]);
        }

        switch (options.ResponseFormat)
        {
            case ChatResponseFormatJson { Schema: { } schema }:
                generation["responseMimeType"] = "application/json";
                generation["responseJsonSchema"] = Schema(schema);
                break;
            case ChatResponseFormatJson:
                generation["responseMimeType"] = "application/json";
                break;
        }

        if (Thinking(model, options.Reasoning, options.AdditionalProperties) is { } thinking)
        {
            generation["thinkingConfig"] = thinking;
        }

        if (generation.Count > 0)
        {
            body["generationConfig"] = generation;
        }

        // From 2027-01-12 an implicit cache write in Gemini 4 costs 1.25 × the input price. OFF disables writes; reads still work.
        if (IsGemini4(model)
            && string.Equals(AsString(options.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.PromptCacheTtl))?.Trim(), "off", StringComparison.OrdinalIgnoreCase))
        {
            body["cacheControl"] = new JsonObject { ["mode"] = "OFF" };
        }

        if (options.AdditionalProperties is { } extra)
        {
            foreach (var (key, value) in extra)
            {
                // A JSON node, an element after the options have been serialized, or a plain object.
                if (PassThroughKeys.Contains(key) && ZiarnoJson.ArgumentsToNode(new Dictionary<string, object?> { [key] = value })[key] is { } node)
                {
                    body[key] = node.DeepClone();
                }
            }
        }

        // Escape hatch for new parameters: the object from RawRepresentationFactory; fields that are objects (e.g. generationConfig) are merged.
        if (RawRequest.Read(options, client, providerName, model, body, stream: false) is { } overrides)
        {
            foreach (var (key, value) in overrides)
            {
                if (value is JsonObject added && body[key] is JsonObject current)
                {
                    foreach (var (innerKey, innerValue) in added)
                    {
                        current[innerKey] = innerValue?.DeepClone();
                    }
                }
                else
                {
                    body[key] = value?.DeepClone();
                }
            }
        }
    }

    // Models that accept thinkingLevel "minimal" (probed in November and December 2026). Newer ones (gemini-3.7-flash, gemini-3.8-flash,
    // gemini-4-carbon, gemini-4-argon, gemini-4-hydrogen and gemini-4-neon) reject it with a 400, so an unknown model gets "low".
    // gemini-helium is the only one of the Gemini 4 family that accepts it (usually without thinking tokens, but with no guarantee).
    private static readonly string[] MinimalThinkingModels = ["gemini-3-flash", "gemini-3.1-flash", "gemini-3.5-flash", "gemini-3.6-flash", "gemini-helium"];

    // Models that accept thinkingLevel "xhigh": gemini-4-hydrogen according to the Vertex documentation ("Thinking", 2026-11-13; LOW,
    // MEDIUM, HIGH as the default, XHIGH), confirmed by a probe on Vertex, and gemini-4-neon and gemini-helium according to a probe in
    // December 2026. Carbon and Argon have levels up to "high", so for ExtraHigh/max the other models still get "high".
    private static readonly string[] ExtraHighThinkingModels = ["gemini-4-hydrogen", "gemini-4-neon", "gemini-helium"];

    private static bool StartsWithAny(ReadOnlySpan<char> shortId, string[] prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (shortId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static ReadOnlySpan<char> ShortModelId(string model) => model.AsSpan(model.LastIndexOf('/') + 1);

    internal static bool IsGemini2(string model) => ShortModelId(model).StartsWith("gemini-2", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Gemini 4 family: <c>gemini-4-*</c> and <c>gemini-helium</c>, which has no digit in its name.</summary>
    internal static bool IsGemini4(string model) =>
        ShortModelId(model).StartsWith("gemini-4", StringComparison.OrdinalIgnoreCase)
        || ShortModelId(model).StartsWith("gemini-helium", StringComparison.OrdinalIgnoreCase);

    internal static bool SupportsMinimalThinking(string model) => StartsWithAny(ShortModelId(model), MinimalThinkingModels);

    internal static bool SupportsExtraHighThinking(string model) => StartsWithAny(ShortModelId(model), ExtraHighThinkingModels);

    /// <summary>
    /// Gemini 3+ uses <c>thinkingLevel</c>: "none" becomes "minimal" on models that accept it (3 Flash, 3.1 Flash-Lite, 3.5 and 3.6 Flash,
    /// Helium) and the lowest supported level "low" on the others; "xhigh"/"max" becomes "xhigh" on Gemini 4 Hydrogen, Gemini 4 Neon and
    /// Gemini Helium, and "high" on the others; an explicit raw level in <see cref="ZiarnoKeys.Effort"/> (<c>minimal</c>, <c>low</c>,
    /// <c>medium</c>, <c>high</c>, <c>xhigh</c>) goes to <c>thinkingLevel</c> literally. Gemini 2.x uses <c>thinkingBudget</c> in tokens.
    /// </summary>
    internal static JsonObject? Thinking(string model, ReasoningOptions? reasoning, AdditionalPropertiesDictionary? additionalProperties = null)
    {
        var rawEffort = AsString(additionalProperties?.GetValueOrDefault(ZiarnoKeys.Effort))?.Trim().ToLowerInvariant();
        var explicitLevel = rawEffort is "minimal" or "low" or "medium" or "high" or "xhigh" ? rawEffort : null;
        var mappedEffort = explicitLevel is null && rawEffort is "none" or "max"
            ? (rawEffort == "max" ? ReasoningEffort.ExtraHigh : ReasoningEffort.None)
            : reasoning?.Effort;

        if (explicitLevel is null && mappedEffort is null && reasoning?.Output is not (ReasoningOutput.Summary or ReasoningOutput.Full))
        {
            return null;
        }

        var shortId = ShortModelId(model);
        var config = new JsonObject();
        if (explicitLevel is not null)
        {
            if (shortId.StartsWith("gemini-2", StringComparison.OrdinalIgnoreCase))
            {
                config["thinkingBudget"] = explicitLevel switch
                {
                    "minimal" => 0,
                    "low" => 1024,
                    "medium" => 8192,
                    "high" => 24576,
                    _ => 32768,
                };
            }
            else
            {
                config["thinkingLevel"] = explicitLevel;
            }
        }
        else if (mappedEffort is { } effort)
        {
            if (shortId.StartsWith("gemini-2", StringComparison.OrdinalIgnoreCase))
            {
                config["thinkingBudget"] = effort switch
                {
                    ReasoningEffort.None => 0,
                    ReasoningEffort.Low => 1024,
                    ReasoningEffort.Medium => 8192,
                    ReasoningEffort.High => 24576,
                    _ => 32768,
                };
            }
            else
            {
                var supportsMinimal = StartsWithAny(shortId, MinimalThinkingModels);
                var supportsExtraHigh = StartsWithAny(shortId, ExtraHighThinkingModels);

                // ExtraHigh also stands for "max" from the Ziarno configuration; Gemini has no level above "xhigh".
                config["thinkingLevel"] = effort switch
                {
                    ReasoningEffort.None when supportsMinimal => "minimal",
                    ReasoningEffort.None or ReasoningEffort.Low => "low",
                    ReasoningEffort.Medium => "medium",
                    ReasoningEffort.ExtraHigh when supportsExtraHigh => "xhigh",
                    _ => "high",
                };
            }
        }

        if (reasoning?.Output is ReasoningOutput.Summary or ReasoningOutput.Full)
        {
            config["includeThoughts"] = true;
        }

        return config.Count > 0 ? config : null;
    }

    private static string? AsString(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };

    internal static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

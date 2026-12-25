using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Ollama;

/// <summary><see cref="IChatClient"/> on Ollama's native <c>POST /api/chat</c>.</summary>
internal sealed class OllamaChatClient(OllamaSettings settings, IHttpClientFactory httpClientFactory) : IChatClient
{
    private readonly ChatClientMetadata _metadata = new("ollama", settings.BaseUri);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var model = RequireModel(options);
        var body = OllamaRequest.Build(messages, options, model, settings, stream: false, this);
        using var response = await SendAsync(body.ToJsonString(), model, settings.RequestTimeout, cancellationToken).ConfigureAwait(false);
        var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        return ProviderHttp.ParseJson(payload, settings.ProviderName, model, root => Parse(root, settings.ProviderName, model));
    }

    /// <summary>Non-streaming <c>/api/chat</c> response → <see cref="ChatResponse"/>.</summary>
    internal static ChatResponse Parse(JsonElement root, string provider, string model)
    {
        ThrowIfError(root, provider, model);

        // Without streaming the response must be complete. Under memory pressure Ollama can return an empty frame
        // ({"model":"","done":false}, observed in November 2026): this is a server failure, not an empty model response.
        if (!root.TryGetProperty("done", out var done) || done.ValueKind != JsonValueKind.True)
        {
            throw BilledUsage.Attach(new LlmException(
                LlmErrorKind.Unavailable,
                $"{provider} ({model}): Ollama returned an incomplete response (done=false) — the server may have evicted the model from memory.",
                provider,
                model), Usage(root));
        }
        var contents = Contents(root, provider, model, out var hasCalls);
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || (contents.Count == 0 && message.TryGetProperty("tool_calls", out var calls)
                && calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0))
        {
            throw BilledUsage.Attach(new LlmException(LlmErrorKind.ServerError,
                $"{provider} ({model}): invalid message or tool call.", provider, model), Usage(root));
        }
        var id = "ollama-" + Guid.NewGuid().ToString("N");
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents) { MessageId = id })
        {
            ResponseId = id,
            ModelId = Str(root, "model") ?? model,
            CreatedAt = CreatedAt(root),
            FinishReason = FinishReason(root, hasCalls, provider, model),
            Usage = Usage(root),
            RawRepresentation = root.Clone(),
        };
    }

    /// <summary>One NDJSON stream line → an update (null when the line contributes nothing).</summary>
    internal static ChatResponseUpdate? ParseStreamLine(JsonElement root, string provider, string model, string id, ref bool hasCalls, out bool done)
    {
        ThrowIfError(root, provider, model);
        var update = new ChatResponseUpdate(ChatRole.Assistant, Contents(root, provider, model, out var calls))
        {
            ResponseId = id,
            MessageId = id,
            ModelId = Str(root, "model") ?? model,
            CreatedAt = CreatedAt(root),
        };
        hasCalls |= calls;
        done = root.TryGetProperty("done", out var doneFlag) && doneFlag.ValueKind == JsonValueKind.True;
        if (done)
        {
            update.FinishReason = FinishReason(root, hasCalls, provider, model);
            if (Usage(root) is { } usage)
            {
                update.Contents.Add(new UsageContent(usage));
            }
        }

        return update.Contents.Count > 0 || update.FinishReason is not null ? update : null;
    }

    private static List<AIContent> Contents(JsonElement root, string provider, string model, out bool hasCalls)
    {
        var contents = new List<AIContent>();
        hasCalls = false;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
        {
            if (Str(message, "thinking") is { Length: > 0 } thinking)
            {
                contents.Add(new TextReasoningContent(thinking)
                {
                    AdditionalProperties = new()
                    {
                        [OllamaRequest.ThinkingProvider] = provider,
                        [OllamaRequest.ThinkingModel] = model,
                    },
                });
            }

            if (Str(message, "content") is { Length: > 0 } text)
            {
                contents.Add(new TextContent(text));
            }

            foreach (var call in ToolCalls(message))
            {
                contents.Add(call);
                hasCalls = true;
            }
        }

        return contents;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var model = RequireModel(options);
        var body = OllamaRequest.Build(messages, options, model, settings, stream: true, this);
        using var response = await SendAsync(body.ToJsonString(), model, settings.HeadersTimeout, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var id = "ollama-" + Guid.NewGuid().ToString("N");
        var hasCalls = false;
        var done = false;
        List<AIContent> calls = [];
        await foreach (var line in StreamReaders.ReadJsonLinesAsync(
            stream, settings.StreamIdleTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false))
        {
            var parsed = ProviderHttp.ParseStreamEvent(line, settings.ProviderName, model, ApplyLine);
            foreach (var update in parsed)
            {
                yield return update;
            }

            // The line with done:true ends the response; silence or a dropped connection after it must not turn a complete response into an error.
            if (done)
            {
                break;
            }
        }

        if (!done)
        {
            throw new LlmException(
                LlmErrorKind.Unavailable,
                $"{settings.ProviderName} ({model}): the stream ended before the end of the response.",
                settings.ProviderName,
                model);
        }

        // One NDJSON line → at most one update; ProviderHttp.ParseStreamEvent turns a corrupted line into LlmException.
        // Tool calls wait for the last line, because only that line says whether the output limit cut them off.
        IEnumerable<ChatResponseUpdate> ApplyLine(string line)
        {
            using var document = JsonDocument.Parse(line);
            var update = ParseStreamLine(document.RootElement, settings.ProviderName, model, id, ref hasCalls, out var lineDone);
            done |= lineDone;
            if (update is null)
            {
                return [];
            }

            calls.AddRange(update.Contents.OfType<FunctionCallContent>());
            update.Contents = [.. lineDone ? calls : [], .. update.Contents.Where(c => c is not FunctionCallContent)];
            return update.Contents.Count > 0 || update.FinishReason is not null ? [update] : [];
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is not null ? null
        : serviceType == typeof(ChatClientMetadata) ? _metadata
        : serviceType == typeof(ModelTransportSupport) ? ModelTransportSupport.Complete
        : serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
    }

    private string RequireModel(ChatOptions? options) =>
        options?.ModelId is { Length: > 0 } model
            ? model
            : throw new InvalidOperationException($"{settings.ProviderName}: ChatOptions.ModelId (the Ollama model name) is missing.");

    private async Task<HttpResponseMessage> SendAsync(string body, string model, TimeSpan headersTimeout, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        using var request = settings.CreateRequest("api/chat", body);
        var response = await ProviderHttp.SendAsync(http, request, headersTimeout, settings.ProviderName, model, cancellationToken)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            string error;
            try
            {
                error = await ProviderHttp.ReadStringAsync(response, ProviderHttp.ErrorBodyTimeout, settings.ProviderName, model, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (LlmException)
            {
                error = "";
            }

            throw OllamaErrors.FromHttp((int)response.StatusCode, response.Headers, error, settings.ProviderName, model);
        }
    }

    private static void ThrowIfError(JsonElement root, string provider, string model)
    {
        if (ExtractErrorMessage(root) is { } error)
        {
            throw BilledUsage.Attach(OllamaErrors.FromMessage(error, provider, model), Usage(root));
        }
    }

    internal static string? ExtractErrorMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error) || error.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var message = error.ValueKind == JsonValueKind.String
            ? error.GetString()
            : Str(error, "message") ?? error.GetRawText();
        return string.IsNullOrWhiteSpace(message) ? null : message;
    }

    private static IEnumerable<FunctionCallContent> ToolCalls(JsonElement message)
    {
        if (!message.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var call in calls.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object || !call.TryGetProperty("function", out var function) || function.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = Str(call, "id") is { Length: > 0 } given ? given : "call_" + Guid.NewGuid().ToString("N")[..12];
            var name = Str(function, "name") ?? "";
            var arguments = function.TryGetProperty("arguments", out var args) ? args : default;
            // Arguments may be an object or JSON text (OpenAI compatibility); unreadable ones give Exception and the raw text.
            yield return arguments.ValueKind == JsonValueKind.String
                ? ZiarnoJson.CreateFunctionCall(id, name, arguments.GetString())
                : ZiarnoJson.CreateFunctionCall(id, name, arguments);
        }
    }

    private static UsageDetails? Usage(JsonElement root)
    {
        var input = Long(root, "prompt_eval_count");
        var output = Long(root, "eval_count");
        return input is null && output is null
            ? null
            : new UsageDetails { InputTokenCount = input, OutputTokenCount = output, TotalTokenCount = input + output };
    }

    /// <summary>
    /// Ollama closes the JSON of a tool call that the output limit cut off and returns it like a complete one: with <c>num_predict</c> 12
    /// the recorded call has <c>"customer": "C-"</c>. Only <c>done_reason: length</c> tells the difference, so such a response is an error.
    /// </summary>
    private static ChatFinishReason FinishReason(JsonElement root, bool hasCalls, string provider, string model)
    {
        if (Str(root, "done_reason") != "length")
        {
            return hasCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop;
        }

        return hasCalls
            ? throw BilledUsage.Attach(new LlmException(
                LlmErrorKind.OutputTruncated,
                $"{provider} ({model}): the response was truncated by the output limit in the middle of a tool call; increase MaxOutputTokens.",
                provider,
                model), Usage(root))
            : ChatFinishReason.Length;
    }

    private static DateTimeOffset? CreatedAt(JsonElement root) =>
        Str(root, "created_at") is { } text && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var created)
            ? created
            : null;

    internal static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static long? Long(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : null;
}

/// <summary>Builds the <c>/api/chat</c> request.</summary>
internal static class OllamaRequest
{
    internal const string ThinkingProvider = "ziarno.ollama.thinking_provider";
    internal const string ThinkingModel = "ziarno.ollama.thinking_model";

    public static JsonObject Build(
        IEnumerable<ChatMessage> messages, ChatOptions? options, string model, OllamaSettings settings, bool stream, IChatClient? client = null)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = Messages(messages, options?.Instructions, settings.ProviderName, model),
            ["stream"] = stream,
        };

        if (settings.KeepAlive is { Length: > 0 } keepAlive)
        {
            body["keep_alive"] = keepAlive;
        }

        if (options?.Reasoning?.Effort is { } effort)
        {
            // gpt-oss takes the level as text; other thinking models take a switch.
            if (effort == ReasoningEffort.None)
            {
                body["think"] = false;
            }
            else if (model.StartsWith("gpt-oss", StringComparison.OrdinalIgnoreCase))
            {
                body["think"] = effort >= ReasoningEffort.High ? "high" : ReasoningLevels.ToApiString(effort);
            }
            else
            {
                body["think"] = true;
            }
        }

        var parameters = new JsonObject();
        if (options?.MaxOutputTokens is { } maxTokens)
        {
            parameters["num_predict"] = maxTokens;
        }

        if (options?.Temperature is { } temperature)
        {
            parameters["temperature"] = temperature;
        }

        if (options?.TopP is { } topP)
        {
            parameters["top_p"] = topP;
        }

        if (options?.TopK is { } topK)
        {
            parameters["top_k"] = topK;
        }

        if (options?.FrequencyPenalty is { } frequencyPenalty)
        {
            parameters["frequency_penalty"] = frequencyPenalty;
        }

        if (options?.PresencePenalty is { } presencePenalty)
        {
            parameters["presence_penalty"] = presencePenalty;
        }

        if (options?.Seed is { } seed)
        {
            parameters["seed"] = seed;
        }

        if (options?.StopSequences is { Count: > 0 } stop)
        {
            parameters["stop"] = new JsonArray([.. stop.Select(s => JsonValue.Create(s))]);
        }

        if (parameters.Count > 0)
        {
            body["options"] = parameters;
        }

        // Ollama has no tool_choice, so "no tools in this round" (the last round after the limit) can only be expressed by omitting the
        // definitions, and a required function by sending only its definition; /api/chat accepts tool calls in the history without them.
        if (options?.Tools is { Count: > 0 } tools && options.ToolMode is not NoneChatToolMode)
        {
            var array = new JsonArray();
            var required = (options.ToolMode as RequiredChatToolMode)?.RequiredFunctionName;
            foreach (var tool in tools)
            {
                // Dropped silently, a server-side tool (web search) would leave an answer that looks as if the tool had been available.
                if (tool is not AIFunctionDeclaration function)
                {
                    throw new NotSupportedException($"Ollama: a tool of type {tool.GetType().Name} is not supported (functions only).");
                }

                if (required is not null && function.Name != required)
                {
                    continue;
                }

                var definition = new JsonObject
                {
                    ["name"] = function.Name,
                    ["parameters"] = function.JsonSchema.ValueKind == JsonValueKind.Object
                        ? JsonNode.Parse(function.JsonSchema.GetRawText())
                        : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                };
                if (!string.IsNullOrWhiteSpace(function.Description))
                {
                    definition["description"] = function.Description;
                }

                array.AddNode(new JsonObject { ["type"] = "function", ["function"] = definition });
            }

            if (required is not null && array.Count == 0)
            {
                throw new LlmException(LlmErrorKind.InvalidRequest, $"{settings.ProviderName} ({model}): the required tool \"{required}\" is not among the tools of the request.",
                    settings.ProviderName, model);
            }

            body["tools"] = array;
        }

        switch (options?.ResponseFormat)
        {
            case ChatResponseFormatJson { Schema: { ValueKind: JsonValueKind.Object } schema }:
                var format = JsonNode.Parse(schema.GetRawText());
                SchemaEdit.ForEach(format, SchemaEdit.RequireInAlternatives);
                body["format"] = format;
                if (DateFormatHints.Apply(format))
                {
                    // Ollama uses the schema only to constrain the output; the model never sees it, so the date format goes into the prompt.
                    AddInstruction((JsonArray)body["messages"]!, DateFormatHints.Instruction);
                }

                break;
            case ChatResponseFormatJson:
                body["format"] = "json";
                break;
        }

        // Escape hatch for parameters without a counterpart in ChatOptions, e.g. {"options":{"num_ctx":32768}}; fields that are objects are merged.
        if (RawRequest.Read(options, client, settings.ProviderName, model, body, stream) is { } overrides)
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

        return body;
    }

    private static void AddInstruction(JsonArray messages, string instruction)
    {
        if (messages.FirstOrDefault() is JsonObject first && first["role"]?.GetValue<string>() == "system")
        {
            first["content"] = first["content"]?.GetValue<string>() + "\n\n" + instruction;
        }
        else
        {
            messages.Insert(0, new JsonObject { ["role"] = "system", ["content"] = instruction });
        }
    }

    private static JsonArray Messages(IEnumerable<ChatMessage> messages, string? instructions, string provider, string model)
    {
        var array = new JsonArray();
        if (instructions is { Length: > 0 })
        {
            array.AddNode(new JsonObject { ["role"] = "system", ["content"] = instructions });
        }

        // Ollama wants the function name in a tool result, but FunctionResultContent carries only CallId, so a map is built from the calls.
        var callNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in ToolResultTurns.Separate(messages))
        {
            var results = message.Contents.OfType<FunctionResultContent>().ToList();
            foreach (var result in results)
            {
                var node = new JsonObject
                {
                    ["role"] = "tool",
                    ["content"] = ZiarnoJson.ToolResultToString(result.Result),
                };
                if (callNames.TryGetValue(result.CallId, out var name))
                {
                    node["tool_name"] = name;
                }

                array.AddNode(node);
            }

            if (message.Role == ChatRole.Tool || (results.Count > 0 && results.Count == message.Contents.Count))
            {
                continue;
            }

            var role = message.Role == ChatRole.System || message.Role.Value == "developer" ? "system"
                : message.Role == ChatRole.Assistant ? "assistant" : "user";
            if (role == "user")
            {
                RequireSupported(message.Contents);
            }

            var entry = new JsonObject
            {
                ["role"] = role,
                ["content"] = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text)),
            };

            var images = new JsonArray();
            foreach (var data in message.Contents.OfType<DataContent>())
            {
                if (!data.HasTopLevelMediaType("image"))
                {
                    throw new NotSupportedException($"Ollama: content {data.MediaType} is not supported (images only).");
                }

                images.AddNode(JsonValue.Create(data.Base64Data.ToString()));
            }

            if (images.Count > 0)
            {
                entry["images"] = images;
            }

            var calls = new JsonArray();
            foreach (var call in message.Contents.OfType<FunctionCallContent>())
            {
                callNames[call.CallId] = call.Name;
                calls.AddNode(new JsonObject
                {
                    ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = ZiarnoJson.ArgumentsToNode(call.Arguments) },
                });
            }

            if (calls.Count > 0)
            {
                entry["tool_calls"] = calls;
                // Only return reasoning to the same Ollama provider and model with its assistant tool call.
                if (role == "assistant")
                {
                    var thinking = string.Concat(message.Contents.OfType<TextReasoningContent>()
                        .Where(part => part.AdditionalProperties is { } properties
                            && string.Equals(properties.GetValueOrDefault(ThinkingProvider)?.ToString(), provider, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(properties.GetValueOrDefault(ThinkingModel)?.ToString(), model, StringComparison.Ordinal))
                        .Select(static part => part.Text));
                    if (thinking.Length > 0) entry["thinking"] = thinking;
                }
            }

            // Only technical content (reasoning, usage, approvals that the tool loop has turned into a call and a result): no empty message.
            if (images.Count > 0 || calls.Count > 0 || message.Contents.Any(c => c is TextContent { Text.Length: > 0 }))
            {
                array.AddNode(entry);
            }
        }

        return array;
    }

    /// <summary>
    /// A silently dropped attachment would give an answer to the question alone, as if there were no file, so it is an exception, as in the
    /// other providers. Technical content from the history (reasoning, usage, approvals) is skipped for a local model.
    /// </summary>
    private static void RequireSupported(IList<AIContent> contents)
    {
        foreach (var content in contents)
        {
            if (content is not (TextContent or DataContent or FunctionCallContent or FunctionResultContent or TextReasoningContent
                or UsageContent or ErrorContent or ToolApprovalRequestContent or ToolApprovalResponseContent))
            {
                throw new NotSupportedException(
                    $"Ollama: content of type {content.GetType().Name} in a user message is not supported; pass an image as DataContent (bytes).");
            }
        }
    }
}

internal static class OllamaErrors
{
    public static LlmException FromHttp(int status, HttpResponseHeaders headers, string body, string provider, string model)
    {
        string? message = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            message = OllamaChatClient.ExtractErrorMessage(document.RootElement);
        }
        catch (JsonException)
        {
        }

        var kind = ProviderHttp.KindForStatus(status);
        return new LlmException(kind, $"{provider} ({model}) {status}: {message ?? ProviderHttp.Shorten(body)}", provider, model, status,
            retryAfter: ProviderHttp.RetryAfter(headers))
        {
            ProviderMessage = message,
        };
    }

    public static LlmException FromMessage(string message, string provider, string model) =>
        new(message.Contains("not found", StringComparison.OrdinalIgnoreCase) ? LlmErrorKind.InvalidRequest : LlmErrorKind.ServerError,
            $"{provider} ({model}): {message}", provider, model)
        {
            ProviderMessage = message,
        };
}

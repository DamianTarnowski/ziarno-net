using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Anthropic;

/// <summary>
/// Builds the <c>POST /v1/messages</c> request. Thinking blocks (with their signature), tool_use blocks and server tool results must come
/// back unchanged in the next round, so the assistant content is stored as JSON text in the message's <c>AdditionalProperties</c>
/// (<see cref="ContentKey"/>) and replayed verbatim for the same provider when it matches the message contents.
/// Blocks of another Claude model are not removed: the API itself skips (free of charge) blocks the given model does not read.
/// Sampling parameters (<c>temperature</c>, <c>top_p</c>, <c>top_k</c>) are not sent: since API version 2026-10-21 every
/// model rejects them with a 400 (the IChatClient adapter in the Anthropic SDK does the same).
/// </summary>
internal static partial class AnthropicRequest
{
    public const string ContentKey = "ziarno.anthropic.content";
    public const string ContentProviderKey = "ziarno.anthropic.provider";

    /// <summary>JSON Schema keywords that structured outputs and strict tools do not support.</summary>
    private static readonly HashSet<string> Unsupported = new(StringComparer.Ordinal)
    {
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minLength", "maxLength",
        "minItems", "maxItems", "uniqueItems", "minProperties", "maxProperties",
    };

    public static bool SupportsFallback(string model) => AnthropicModels.SupportsFallback(model);

    /// <summary>Whether the caller requests fast mode (<see cref="ZiarnoKeys.Speed"/> = <c>fast</c>, from code or from the task/model).</summary>
    public static bool RequestsFastSpeed(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.Speed, out var value) == true
        && string.Equals(AsString(value)?.Trim(), "fast", StringComparison.OrdinalIgnoreCase);

    public static JsonObject Build(
        IEnumerable<ChatMessage> messages, ChatOptions? options, AnthropicSettings settings, bool stream, bool useFallback, IChatClient? client = null,
        bool allowSpeed = true, DateTimeOffset? now = null, List<string>? strictDemoted = null, StrictComplexityReport? strictReport = null,
        string? prefixMismatchBehavior = null, Func<string, int?>? strictWeightBudget = null, Action<bool>? onZiarnoSpeed = null)
    {
        var model = options?.ModelId;
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException($"{settings.ProviderName}: ChatOptions.ModelId (the Claude model name) is missing.");
        }

        var overrides = RawRequest.Read(options, client, settings.ProviderName, model, new JsonObject { ["model"] = model }, stream);
        var replacesTools = overrides?.ContainsKey("tools") == true;
        var serverTools = replacesTools
            ? overrides!["tools"] is JsonArray list && list.OfType<JsonObject>().Any(t => Str(t["type"]) is { } type && type != "custom")
            : options?.Tools?.Any(static t => t is HostedWebSearchTool) == true;
        var system = new List<string>();
        var instructionsPart = -1;
        HashSet<int>? systemBreaks = null;   // system parts with a cache breakpoint (ZiarnoKeys.CacheBreakpoint on TextContent)
        if (options?.Instructions is { Length: > 0 } instructions)
        {
            instructionsPart = system.Count;
            system.Add(instructions);
        }

        var cacheTtl = ResolvePromptCacheTtl(options, settings);
        var promptCaching = settings.PromptCaching && !IsPromptCacheOff(options);
        var turns = new JsonArray();
        var toolChanges = replacesTools ? null : ToolChanges.For(options, model);
        foreach (var message in ToolResultTurns.Separate(messages))
        {
            if (message.Role == ChatRole.System || message.Role.Value == "developer")
            {
                if (message.Contents.Any(c => c is TextContent && IsCacheBreakpoint(c)))
                {
                    SystemParts(message, system, systemBreaks ??= []);
                }
                else if (message.Text is { Length: > 0 } text)
                {
                    system.Add(text);
                }
            }
            else if (message.Role == ChatRole.Assistant)
            {
                var blocks = AssistantBlocks(message, settings.ProviderName);
                if (blocks.Count > 0)
                {
                    toolChanges?.Flush(turns); // has to stand between the question and the answer; an empty message creates no turn
                }

                Append(turns, "assistant", blocks);
            }
            else
            {
                var blocks = UserBlocks(message, cacheTtl);
                Append(turns, "user", blocks);
                if (blocks.Count > 0)
                {
                    toolChanges?.Read(message);
                }
            }
        }

        toolChanges?.Flush(turns);
        RemoveUnfinished(turns, serverTools);

        if (ShouldCacheConversationPrefix(options))
        {
            ApplyConversationPrefixCacheBreakpoint(turns, cacheTtl);
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = options?.MaxOutputTokens ?? (stream ? 64000 : 16000),
        };

        var output = new JsonObject();

        // Complexity limits of strict schemas are counted jointly for structured output and the strict tools of the request.
        var budget = new StrictBudget(settings.StrictLimits(model).Unions, settings.StrictLimits(model).Optional);
        if (options is not null)
        {
            ApplyOutput(options, output, system, model, budget, strictReport);
        }

        if (systemBreaks is { Count: > 0 })
        {
            body["system"] = SystemBlocks(system, systemBreaks, instructionsPart, promptCaching, cacheTtl);
        }
        else if (system.Exists(static s => !string.IsNullOrWhiteSpace(s)))   // the API rejects a whitespace-only system prompt (400)
        {
            var systemBlock = new JsonObject { ["type"] = "text", ["text"] = string.Join("\n\n", system) };
            if (promptCaching)
            {
                // Explicit marker on the instructions: tools + task instructions are shared by all conversations (a cache entry is written only
                // where a marker is, so the automatic marker at the end alone would give no hits between conversations).
                systemBlock["cache_control"] = CreateCacheControl(cacheTtl);
            }

            body["system"] = new JsonArray().AddNode(systemBlock);
        }

        body["messages"] = turns;
        var forcedTool = false;
        if (options is not null)
        {
            if (!replacesTools)
            {
                ApplyTools(options, body, model, settings, strictDemoted, budget, strictReport, output["format"]?["schema"], strictWeightBudget, toolChanges);
            }
            else if (overrides!["tools"] is JsonArray { Count: > 0 })
            {
                ApplyToolChoice(options, body, model);
            }
            // Thinking works only with tool_choice "auto" or "none", and the forced tool matters more than the summary.
            var finalChoice = overrides?.TryGetPropertyValue("tool_choice", out var rawChoice) == true ? rawChoice : body["tool_choice"];
            forcedTool = Str((finalChoice as JsonObject)?["type"]) is "any" or "tool";
            if (options.Reasoning?.Output is ReasoningOutput.Summary or ReasoningOutput.Full && !forcedTool)
            {
                body["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };
            }
            else if (options.Reasoning?.Effort == ReasoningEffort.None && RawEffort(options) is null or "none" or "minimal" && ThinkingCanBeDisabled(model))
            {
                // Haiku 5.5 accepts disabled thinking with effort ≤ high; Sonnet 5.5 returns a 400 for it, and Opus 5.5 does not allow it.
                // An explicit raw level takes precedence over Reasoning.Effort, so it also turns thinking on.
                body["thinking"] = new JsonObject { ["type"] = "disabled" };
            }

            if (options.StopSequences is { Count: > 0 } stop)
            {
                body["stop_sequences"] = new JsonArray([.. stop.Select(s => JsonValue.Create(s))]);
            }

            if (options.AdditionalProperties?.TryGetValue("safety_identifier", out var user) == true && user is string userId)
            {
                body["metadata"] = new JsonObject { ["user_id"] = userId };
            }

            // The speed field is sent only when fast mode is requested, and only to a model that has it (table in AnthropicModels);
            // "standard" is the default speed, so it is not sent and requests without fast mode carry no such field.
            if (allowSpeed && RequestsFastSpeed(options)
                && AnthropicModels.FastModeFor(model, now ?? DateTimeOffset.UtcNow, settings.FastModeModels) != AnthropicModels.FastMode.None)
            {
                body["speed"] = "fast";
                onZiarnoSpeed?.Invoke(true);
            }
        }

        if (output.Count > 0)
        {
            body["output_config"] = output;
        }

        if (promptCaching)
        {
            // Automatic cache: the API puts the marker on the last cacheable block.
            body["cache_control"] = CreateCacheControl(cacheTtl);
        }

        LimitCacheBreakpoints(body);

        if (useFallback && SupportsFallback(model))
        {
            body["fallbacks"] = "default";
        }

        if (stream)
        {
            body["stream"] = true;
        }

        if (prefixMismatchBehavior is not null && AnthropicModels.HasPreservedThinking(model, settings.PreservedThinkingModels))
        {
            // Behavior when a thinking block does not match the beginning of the conversation. The field is valid only with adaptive thinking
            // (with "disabled" it is a 400); a request without "thinking" on a model with preserved thinking thinks adaptively anyway, so adding the
            // type changes nothing but the field (Anthropic documentation). RawRepresentationFactory below still takes precedence.
            // A forced tool (tool_choice any/tool) without explicit thinking is left as is: the API may reject explicit thinking next to a forced
            // tool, and the field is not worth that risk there.
            if (body["thinking"] is not JsonObject thinking && !forcedTool)
            {
                thinking = new JsonObject { ["type"] = "adaptive" };
                body["thinking"] = thinking;
            }

            if (body["thinking"] is JsonObject adaptive && Str(adaptive["type"]) == "adaptive")
            {
                adaptive["block_binding"] = new JsonObject { ["prefix_mismatch_behavior"] = prefixMismatchBehavior };
            }
        }

        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                if (key == "speed")
                {
                    // The caller overrode the speed field, so Ziarno must not remove it when fast mode is retired.
                    onZiarnoSpeed?.Invoke(false);
                }

                body[key] = value?.DeepClone();
            }
        }

        if (replacesTools && body["tools"] is JsonArray supplied)
        {
            var format = (body["output_config"] as JsonObject)?["format"] as JsonObject;
            ApplyRawToolBudget(supplied, options!, model, format?["schema"], strictReport, strictWeightBudget);
        }

        return body;
    }

    /// <summary>Consecutive turns of the same role are merged (the API requires user/assistant alternation).</summary>
    private static void Append(JsonArray turns, string role, JsonArray blocks)
    {
        if (blocks.Count == 0)
        {
            return;
        }

        if (turns.Count > 0 && turns[^1] is JsonObject last && Str(last["role"]) == role && last["content"] is JsonArray existing)
        {
            // Tool results must come at the beginning of the user turn.
            var results = blocks.Where(b => Str(b?["type"]) == "tool_result").ToList();
            var rest = blocks.Where(b => Str(b?["type"]) != "tool_result").ToList();
            var insertAt = existing.TakeWhile(b => Str(b?["type"]) == "tool_result").Count();
            foreach (var result in results)
            {
                existing.Insert(insertAt++, result?.DeepClone());
            }

            foreach (var block in rest)
            {
                existing.AddNode(block?.DeepClone());
            }

            return;
        }

        turns.AddNode(new JsonObject { ["role"] = role, ["content"] = blocks });
    }

    /// <summary>
    /// A search without its result block may only be the last turn, which the provider then continues, or wait for the results of the tools that the
    /// application runs: the provider runs it when it gets a message with these results alone, and its result stands at the beginning of the next
    /// answer. Before any other message the API refuses such a search. It also refuses what is left of a search when a part of it is missing: a
    /// result without its search, or a search without the code that ran it.
    /// </summary>
    private static void RemoveUnfinished(JsonArray turns, bool serverTools)
    {
        for (var i = turns.Count - 2; i >= 0; i--)
        {
            if (turns[i] is not JsonObject turn || Str(turn["role"]) != "assistant" || turn["content"] is not JsonArray content)
            {
                continue;
            }

            if (serverTools && i == turns.Count - 2 && OnlyToolResults(turns[^1]))
            {
                continue;
            }

            var searches = content.Where(b => Str(b?["type"]) == "server_tool_use").ToList();
            if (searches.Count == 0)
            {
                continue;
            }

            var answered = turns.Skip(i).TakeWhile(t => Str(t?["role"]) != "user" || OnlyToolResults(t))
                .SelectMany(t => t?["content"] as JsonArray ?? []).Select(b => Str(b?["tool_use_id"])).ToHashSet(StringComparer.Ordinal);
            Remove(i, content, [.. searches.Where(b => !answered.Contains(Str(b?["id"])))]);
        }

        // A part is missing after the loop above, or when the application changed its message, which is then built from its text and calls alone.
        for (var changed = true; changed;)
        {
            changed = false;
            var known = turns.SelectMany(t => t?["content"] as JsonArray ?? []).Select(b => Str(b?["id"])).ToHashSet(StringComparer.Ordinal);
            for (var i = turns.Count - 1; i >= 0; i--)
            {
                if (Str(turns[i]?["role"]) == "assistant" && turns[i]?["content"] is JsonArray content)
                {
                    List<JsonNode?> left = [.. content.Where(b => Str(b?["type"]) != "tool_use"
                        && ((Str(b?["tool_use_id"]) is { } search && !known.Contains(search)) || (Str(b?["caller"]?["tool_id"]) is { } code && !known.Contains(code))))];
                    Remove(i, content, left);
                    changed |= left.Count > 0;   // the result of a search that has just gone
                }
            }
        }

        static bool OnlyToolResults(JsonNode? turn) =>
            Str(turn?["role"]) == "user" && turn?["content"] is JsonArray content && content.All(b => Str(b?["type"]) == "tool_result");

        void Remove(int i, JsonArray content, List<JsonNode?> blocks)
        {
            if (blocks.Count == 0)
            {
                return;
            }

            blocks.ForEach(b => content.Remove(b));
            while (content.Count > 0 && (Str(content[^1]?["type"]) is "thinking" or "redacted_thinking"
                || (Str(content[^1]?["type"]) == "text" && string.IsNullOrWhiteSpace(Str(content[^1]?["text"])))))
            {
                content.RemoveAt(content.Count - 1);
            }

            if (content.Count > 0)
            {
                return;
            }

            turns.RemoveAt(i);

            // Two user turns in a row are one. A change of the tools between them goes after both, in front of the answer that comes next.
            var changed = i > 0 && Str(turns[i - 1]?["role"]) == "system";
            var question = changed ? i - 2 : i - 1;
            if (question >= 0 && i < turns.Count && Str(turns[question]?["role"]) == "user" && Str(turns[i]?["role"]) == "user")
            {
                Join(turns, question, i);
                if (changed && i < turns.Count && Str(turns[i]?["role"]) == "system")
                {
                    Join(turns, i - 1, i);
                }
            }
        }

        static void Join(JsonArray turns, int first, int second)
        {
            if (turns[first]?["content"] is JsonArray before && turns[second]?["content"] is JsonArray after)
            {
                foreach (var block in after)
                {
                    before.AddNode(block?.DeepClone());
                }

                turns.RemoveAt(second);
            }
        }
    }

    private static JsonArray AssistantBlocks(ChatMessage message, string provider)
    {
        if (TryGetRecorded(message, provider, out var recorded))
        {
            return (JsonArray)recorded.DeepClone();
        }

        var blocks = new JsonArray();
        var text = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
        if (!string.IsNullOrWhiteSpace(text))   // the API rejects a whitespace-only block (400), and it would stay in the history for good
        {
            blocks.AddNode(new JsonObject { ["type"] = "text", ["text"] = text });
        }

        foreach (var call in message.Contents.OfType<FunctionCallContent>())
        {
            blocks.AddNode(new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = ToolId(call.CallId),
                ["name"] = call.Name,
                ["input"] = ZiarnoJson.ArgumentsToNode(call.Arguments),
            });
        }

        return blocks;
    }

    private static bool TryGetRecorded(ChatMessage message, string provider, out JsonArray blocks)
    {
        blocks = [];
        if (message.AdditionalProperties is not { } properties
            || !properties.TryGetValue(ContentKey, out var raw)
            || AsString(raw) is not { Length: > 0 } json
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

            // A turn cut off while thinking ends with a thinking block, which the API refuses in every later request.
            while (array.Count > 0 && array[^1] is JsonObject tail && (Str(tail["type"]) is "thinking" or "redacted_thinking"
                || (Str(tail["type"]) == "text" && string.IsNullOrWhiteSpace(Str(tail["text"])))))
            {
                array.RemoveAt(array.Count - 1);
            }

            // A turn of whitespace only (e.g. "\n") would be refused with a 400 in every later request, so it is left out.
            blocks = array.OfType<JsonObject>().All(b => Str(b["type"]) == "text" && string.IsNullOrWhiteSpace(Str(b["text"]))) ? [] : array;
            foreach (var call in blocks.OfType<JsonObject>().Where(b => Str(b["type"]) == "tool_use"))
            {
                call["id"] = ToolId(Str(call["id"]) ?? "");   // the same form as in the result, also for identifiers of a compatible server
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The stored blocks match the visible content: the text of the text blocks and the tool_use calls in order (names, arguments and identifiers).</summary>
    private static bool MatchesContents(JsonArray blocks, ChatMessage message)
    {
        var text = new StringBuilder();
        var calls = new List<JsonObject>();
        foreach (var block in blocks.OfType<JsonObject>())
        {
            switch (Str(block["type"]))
            {
                case "text":
                    text.Append(Str(block["text"]));
                    break;
                case "tool_use":
                    calls.Add(block);
                    break;
            }
        }

        var visible = message.Contents.OfType<FunctionCallContent>().ToList();

        return string.Equals(text.ToString(), string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text)), StringComparison.Ordinal)
            && calls.Count == visible.Count
            && calls.Zip(visible).All(c => (Str(c.First["name"]) ?? "") == c.Second.Name && (Str(c.First["id"]) ?? "") == c.Second.CallId
                && ZiarnoJson.SameArguments(c.First["input"]?.ToJsonString(), c.Second));
    }

    private static JsonArray UserBlocks(ChatMessage message, string? cacheTtl)
    {
        var results = new JsonArray();
        var other = new JsonArray();
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case FunctionResultContent result:
                    results.AddNode(ToolResult(result));
                    break;
                case TextContent text when message.Role != ChatRole.Tool && !string.IsNullOrWhiteSpace(text.Text):
                    var textBlock = new JsonObject { ["type"] = "text", ["text"] = text.Text };
                    if (IsCacheBreakpoint(text) && !string.IsNullOrWhiteSpace(text.Text))
                    {
                        // A stable text block (e.g. assistant memory at the start of a conversation): a new conversation with the same beginning
                        // reads it from the cache; without the marker it is an ordinary block.
                        textBlock["cache_control"] = CreateCacheControl(cacheTtl);
                    }

                    other.AddNode(textBlock);
                    break;
                case DataContent or UriContent:
                    var media = Media(content);
                    if (IsCacheBreakpoint(content))
                    {
                        // The same large content in successive calls (e.g. page windows of one PDF) is read from the cache at 10% of the price.
                        media["cache_control"] = CreateCacheControl(cacheTtl);
                    }

                    other.AddNode(media);
                    break;
                // Approvals from Suggest mode stay in the application history, and the tool loop turns them into a call and a result; the provider
                // does not need them, and they must not cause an exception in the turn after an approval.
                case TextContent or TextReasoningContent or UsageContent or ErrorContent or ToolApprovalRequestContent or ToolApprovalResponseContent:
                    break;
                default:
                    throw new NotSupportedException($"Anthropic: content of type {content.GetType().Name} in a user message is not supported.");
            }
        }

        foreach (var block in other)
        {
            results.AddNode(block?.DeepClone());
        }

        return results;
    }

    private static JsonObject Media(AIContent content) => content switch
    {
        DataContent data when data.HasTopLevelMediaType("image") => new JsonObject
        {
            ["type"] = "image",
            ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = data.MediaType, ["data"] = data.Base64Data.ToString() },
        },
        DataContent { MediaType: "text/plain" } data => new JsonObject
        {
            ["type"] = "document",
            ["source"] = new JsonObject { ["type"] = "text", ["media_type"] = "text/plain", ["data"] = Encoding.UTF8.GetString(data.Data.Span) },
        },
        DataContent data => new JsonObject
        {
            ["type"] = "document",
            ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = data.MediaType, ["data"] = data.Base64Data.ToString() },
        },
        UriContent uri when uri.HasTopLevelMediaType("image") => new JsonObject
        {
            ["type"] = "image",
            ["source"] = new JsonObject { ["type"] = "url", ["url"] = uri.Uri.AbsoluteUri },
        },
        UriContent uri => new JsonObject
        {
            ["type"] = "document",
            ["source"] = new JsonObject { ["type"] = "url", ["url"] = uri.Uri.AbsoluteUri },
        },
        _ => throw new NotSupportedException($"Anthropic: content of type {content.GetType().Name} is not supported."),
    };

    private static JsonObject ToolResult(FunctionResultContent result)
    {
        var block = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = ToolId(result.CallId) };
        var value = ZiarnoJson.RestoreToolResult(result.Result);
        IEnumerable<AIContent>? files = value switch
        {
            DataContent or UriContent => [(AIContent)value],
            IEnumerable<AIContent> list => list,
            _ => null,
        };

        if (files is null)
        {
            block["content"] = ZiarnoJson.ToolResultToString(value);
        }
        else
        {
            var parts = new JsonArray();
            foreach (var item in files)
            {
                if (item is DataContent or UriContent)
                {
                    parts.AddNode(Media(item));
                }
                else if (ZiarnoJson.ToolResultToString(new[] { item }) is var text && !string.IsNullOrWhiteSpace(text))   // blank text: refused with a 400, and the result stays in the history for good
                {
                    parts.AddNode(new JsonObject { ["type"] = "text", ["text"] = text });
                }
            }

            block["content"] = parts.Count > 0 ? parts : "";
        }

        if (ZiarnoJson.IsFailedToolResult(result))
        {
            block["is_error"] = true;
        }

        return block;
    }

    /// <summary>Limit of cache breakpoints in one Messages API request (explicit markers and the automatic one at request level).</summary>
    internal const int MaxCacheBreakpoints = 4;

    /// <summary>Cache breakpoint on content (<see cref="ZiarnoKeys.CacheBreakpoint"/> = <c>true</c>, also as a <c>JsonElement</c> after serialization).</summary>
    internal static bool IsCacheBreakpoint(AIContent content) =>
        content.AdditionalProperties?.TryGetValue(ZiarnoKeys.CacheBreakpoint, out var value) == true
        && value is true or JsonElement { ValueKind: JsonValueKind.True };

    /// <summary>
    /// System message with a cache marker on part of its text: the text is split after every marked part; consecutive unmarked parts are joined
    /// without a separator, as in <c>ChatMessage.Text</c>; the numbers of the marked parts are added to <paramref name="breaks"/>.
    /// </summary>
    private static void SystemParts(ChatMessage message, List<string> system, HashSet<int> breaks)
    {
        var current = new StringBuilder();
        foreach (var text in message.Contents.OfType<TextContent>())
        {
            current.Append(text.Text);
            // The API rejects a whitespace-only block (400), so such text joins the next part instead of forming its own block.
            if (IsCacheBreakpoint(text) && !string.IsNullOrWhiteSpace(current.ToString()))
            {
                breaks.Add(system.Count);
                system.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            system.Add(current.ToString());
        }
    }

    /// <summary><c>off</c>: no automatic cache markers in this call; markers set by the application stay.</summary>
    private static bool IsPromptCacheOff(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.PromptCacheTtl, out var raw) == true
        && string.Equals(AsString(raw)?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    internal static string? ResolvePromptCacheTtl(ChatOptions? options, AnthropicSettings settings)
    {
        if (options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.PromptCacheTtl, out var raw) == true
            && AsString(raw)?.Trim() is { Length: > 0 } requested)
        {
            if (string.Equals(requested, "1h", StringComparison.OrdinalIgnoreCase))
            {
                return "1h";
            }

            if (string.Equals(requested, "5m", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return string.Equals(settings.PromptCacheTtl?.Trim(), "1h", StringComparison.OrdinalIgnoreCase) ? "1h" : null;
    }

    internal static JsonObject CreateCacheControl(string? ttl) => ttl == "1h"
        ? new JsonObject { ["type"] = "ephemeral", ["ttl"] = "1h" }
        : new JsonObject { ["type"] = "ephemeral" };

    internal static bool ShouldCacheConversationPrefix(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.CacheConversationPrefix, out var value) == true
        && IsTrue(value);

    /// <summary>
    /// Puts a moving <c>cache_control</c> marker on the last cacheable block of the history before the current turn.
    /// Skips <c>thinking</c>/<c>redacted_thinking</c> blocks and empty or whitespace-only text blocks, empty <c>tool_result</c> blocks and empty text documents (Anthropic returns a 400 for them).
    /// </summary>
    private static void ApplyConversationPrefixCacheBreakpoint(JsonArray turns, string? cacheTtl)
    {
        // The message with new tools (tool_addition) stands after the current question and is not a turn of its own.
        var last = turns.Count - 1;
        while (last >= 0 && Str(turns[last]?["role"]) == "system")
        {
            last--;
        }

        for (var i = last - 1; i >= 0; i--)
        {
            if (turns[i] is not JsonObject turn || turn["content"] is not JsonArray blocks)
            {
                continue;
            }

            for (var j = blocks.Count - 1; j >= 0; j--)
            {
                if (blocks[j] is not JsonObject block || !CanHoldCacheControl(block))
                {
                    continue;
                }

                if (!block.ContainsKey("cache_control"))
                {
                    block["cache_control"] = CreateCacheControl(cacheTtl);
                }

                return;
            }
        }

        static bool CanHoldCacheControl(JsonObject block) => Str(block["type"]) switch
        {
            "text" => !string.IsNullOrWhiteSpace(Str(block["text"])),
            "image" or "tool_use" => true,
            "document" => block["source"] is JsonObject src
                && (!string.Equals(Str(src["type"]), "text", StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(Str(src["data"]))),
            "tool_result" => block["content"] switch
            {
                JsonValue val when val.TryGetValue<string>(out var s) => !string.IsNullOrWhiteSpace(s),
                JsonArray arr => arr.OfType<JsonObject>().Any(CanHoldCacheControl),
                _ => false,
            },
            _ => false,
        };
    }

    /// <summary>
    /// <c>system</c> blocks when parts of the system carry cache markers, e.g. a stable prompt plus a separate block of assistant memory:
    /// a block ends at every marked part and at the instructions (<c>ChatOptions.Instructions</c>, the beginning shared by all conversations,
    /// like the only block when there are no markers); parts within a block are joined with <c>\n\n</c>. Marked blocks always get
    /// <c>cache_control</c>, the instructions block gets it when the provider has <c>PromptCaching</c> on (like the only system block).
    /// The last unmarked block (e.g. page context, a format instruction) gets no breakpoint of its own: the automatic breakpoint at the end of
    /// the request covers it, and a breakpoint on a variable tail would take one of the four places. Whitespace-only text does not form
    /// a separate block (the API rejects such a block); it joins the next one.
    /// </summary>
    private static JsonArray SystemBlocks(List<string> system, HashSet<int> breaks, int instructionsPart, bool promptCaching, string? cacheTtl)
    {
        var blocks = new JsonArray();
        var pending = new List<string>();
        for (var i = 0; i < system.Count; i++)
        {
            pending.Add(system[i]);
            var marked = breaks.Contains(i);
            var last = i == system.Count - 1;
            if (last && string.IsNullOrWhiteSpace(string.Concat(pending)) && blocks.Count > 0 && blocks[^1] is JsonObject previous)
            {
                // A whitespace-only tail goes into the previous block, as in a single system block (no separate block and no 400).
                previous["text"] = Str(previous["text"]) + "\n\n" + string.Join("\n\n", pending);
                break;
            }

            if ((marked || i == instructionsPart || last) && (last || !string.IsNullOrWhiteSpace(string.Concat(pending))))
            {
                var block = new JsonObject { ["type"] = "text", ["text"] = string.Join("\n\n", pending) };
                if (marked || (promptCaching && i == instructionsPart))
                {
                    block["cache_control"] = CreateCacheControl(cacheTtl);
                }

                blocks.AddNode(block);
                pending.Clear();
            }
        }

        return blocks;
    }

    /// <summary>
    /// The API accepts at most <see cref="MaxCacheBreakpoints"/> cache breakpoints (the automatic one at request level takes one), and more is
    /// a 400 error. Above the limit, the earliest markers in messages are removed first (they serve one conversation, while <c>system</c>
    /// blocks serve every conversation with the same beginning), then markers in <c>system</c> after the first block, and the first block
    /// (constant instructions) last. Requests within the limit are unchanged.
    /// </summary>
    private static void LimitCacheBreakpoints(JsonObject body)
    {
        var marked = new List<JsonObject>();
        foreach (var block in (body["messages"] as JsonArray ?? []).OfType<JsonObject>()
            .SelectMany(m => m["content"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (block.ContainsKey("cache_control"))
            {
                marked.Add(block);
            }
        }

        var system = (body["system"] as JsonArray ?? []).OfType<JsonObject>().Where(b => b.ContainsKey("cache_control")).ToList();
        marked.AddRange(system.Skip(1));
        marked.AddRange(system.Take(1));
        var excess = marked.Count + (body.ContainsKey("cache_control") ? 1 : 0) - MaxCacheBreakpoints;
        for (var i = 0; i < excess && i < marked.Count; i++)
        {
            marked[i].Remove("cache_control");
        }
    }

    /// <summary>Models whose thinking can be turned off (<c>thinking: disabled</c>), currently the Haiku 5 family.</summary>
    internal static bool ThinkingCanBeDisabled(string model) => AnthropicModels.Normalize(model).StartsWith("claude-haiku-5", StringComparison.Ordinal);

    /// <summary>The level from <see cref="ZiarnoKeys.Effort"/>; an unknown text is ignored, as with the other providers.</summary>
    private static string? RawEffort(ChatOptions options) =>
        AsString(options.AdditionalProperties?.GetValueOrDefault(ZiarnoKeys.Effort))?.Trim().ToLowerInvariant()
            is ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max") and var level ? level : null;

    private static void ApplyOutput(ChatOptions options, JsonObject output, List<string> system, string model, StrictBudget budget, StrictComplexityReport? report)
    {
        string? requested = null;
        if (RawEffort(options) is { } explicitEffort)
        {
            requested = explicitEffort is "none" or "minimal" ? "low" : explicitEffort;
        }
        else if (options.Reasoning?.Effort is { } effort)
        {
            // There is no "none": Claude Opus 5.5 and Fable 5.2 do not allow thinking to be turned off, and the lowest level is "low".
            requested = effort switch
            {
                ReasoningEffort.None or ReasoningEffort.Low => "low",
                ReasoningEffort.Medium => "medium",
                ReasoningEffort.High => "high",
                _ => "xhigh",
            };
        }

        // Level matched to the model: "max" only where it exists, "xhigh" lowered on Opus/Sonnet 4.6 and Opus 4.5,
        // and models without effort (Sonnet 4.5, Haiku 4.5) do not get the field at all (AnthropicModels.Effort).
        if (requested is not null && AnthropicModels.Effort(model, requested) is { } level)
        {
            output["effort"] = level;
        }

        switch (options.ResponseFormat)
        {
            case ChatResponseFormatJson { Schema: { } schema }:
                if (StrictSchema.TryCreate(schema, requireAll: false, Unsupported, allowRecursion: false) is { } created
                    && NullableEnumsAsAnyOf(ForModel(created, model)) is { } strict
                    && Complexity(strict) is var complexity
                    && (budget.TryAdd(complexity) || DemoteFormat(report, complexity)))
                {
                    output["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = strict };
                }
                else
                {
                    // A schema outside the structured outputs subset (e.g. a dictionary) or above the strict complexity limits (more than
                    // 16 fields with a union or 24 optional ones in total per request; the API rejects it with a 400): the format is requested through
                    // an instruction, and Ziarno checks the result when reading it.
                    system.Add(FormatInstruction(schema.GetRawText()));
                }

                break;
            case ChatResponseFormatJson:
                system.Add((ZiarnoTexts.Language == ZiarnoLanguage.Polish
                    ? "Odpowiedz wyłącznie poprawnym obiektem JSON, bez żadnego innego tekstu."
                    : "Respond only with a valid JSON object, with no other text."));
                break;
        }
    }

    // Only for models that need it: changing tool schemas on older ones would change the beginning of the request in ongoing conversations.
    private static JsonNode ForModel(JsonNode schema, string model) =>
        AnthropicModels.IsLaterThan55(model) ? StrictSchema.WithStandardKeywordsOnly(schema) : schema;

    private static void ApplyTools(
        ChatOptions options, JsonObject body, string model, AnthropicSettings settings, List<string>? strictDemoted, StrictBudget budget,
        StrictComplexityReport? report, JsonNode? format = null, Func<string, int?>? weightBudget = null, ToolChanges? toolChanges = null)
    {
        if (options.Tools is not { Count: > 0 } tools)
        {
            return;
        }

        // Strict schemas for all functions first; the limit of strict tools per request then decides which of them keep it.
        var useStrict = StrictToolsFor(options, settings.StrictTools);
        var strictSchemas = new Dictionary<AIFunctionDeclaration, JsonNode?>(ReferenceEqualityComparer.Instance);
        foreach (var function in tools.OfType<AIFunctionDeclaration>())
        {
            strictSchemas[function] = useStrict
                && StrictSchema.TryCreate(function.JsonSchema, requireAll: false, Unsupported, allowRecursion: false) is { } created
                    ? NullableEnumsAsAnyOf(ForModel(created, model))
                    : null;
        }

        // The strict tool count limit, the schema complexity limits and the grammar weight budget after a rejection apply together, in strict
        // priority order: a tool stays strict as long as there is room in the count limit, its schema fits in what structured output left
        // over, and it fits in the weight budget. A tool dropped because of complexity does not take a place in the count limit; one dropped
        // because of the weight budget still takes both its place and its share of the complexity limits. The set with a budget is therefore
        // exactly the set without a budget minus the tools removed because of the grammar, and their counter does not include tools above the
        // count or complexity limits.
        // The weight budget takes the longest prefix of the priority order that fits: the first tool above the budget ends the allocation, so
        // tools are removed in exactly the reverse order of allocation: first tools outside the list (largest first), then marked ones, and
        // finally the list from its end. Skipping a listed tool that does not fit and filling the rest of the budget with smaller unlisted
        // ones would take strict away from a prioritized write tool and give it to a read tool.
        // Rejected tools are sent without strict (the schema does not guarantee valid arguments).
        var candidates = tools.OfType<AIFunctionDeclaration>().Where(f => strictSchemas[f] is not null).ToList();
        var limit = MaxStrictToolsFor(options, settings.StrictLimits(model).Tools);
        var weights = new Dictionary<AIFunctionDeclaration, int>(ReferenceEqualityComparer.Instance);
        foreach (var function in candidates)
        {
            weights[function] = AnthropicStrictGrammar.Weight(strictSchemas[function]);
        }

        var ranked = RankStrictTools(candidates, options, f => weights[f]);
        if (toolChanges is not null)
        {
            // A tool added later must not take strict away from an earlier one: that would also change the beginning of the request.
            ranked = [.. ranked.OrderBy(f => toolChanges.Group(f.Name))];
        }

        // Fingerprint: the candidates in priority order and the other tools of the request. Tools without strict also count toward the API
        // grammar (measured), so catalogs that differ only in them do not share a remembered budget.
        var others = tools.Where(t => t is not AIFunctionDeclaration f || strictSchemas[f] is null)
            .Select(t => (t.Name, t is AIFunctionDeclaration f
                ? f.JsonSchema.ValueKind == JsonValueKind.Undefined ? null : (JsonNode?)JsonValue.Create(f.JsonSchema.GetRawText())
                : JsonValue.Create(t.GetType().Name)));
        var fingerprint = candidates.Count == 0 ? null
            : AnthropicStrictGrammar.Fingerprint(model, ranked.Select(f => (f.Name, strictSchemas[f])).Append(("|", null)).Concat(others), format, limit);
        var allowed = fingerprint is null ? null : weightBudget?.Invoke(fingerprint);
        var overCount = new HashSet<AIFunctionDeclaration>(ReferenceEqualityComparer.Instance);
        var kept = 0;
        var used = 0;
        var slots = 0;
        var capReached = false;
        var priorityUsed = 0;
        foreach (var function in ranked)
        {
            if (limit > 0 && slots >= limit)
            {
                overCount.Add(function);
            }
            else if (!budget.TryAdd(Complexity(strictSchemas[function])))
            {
                report?.DemotedTools.Add(function.Name);
            }
            else if (allowed is { } cap && (capReached || cap <= 0 || used + weights[function] > cap))
            {
                // Zero or negative budget: the last recovery steps, no strict tools. After the first tool above the budget no later one is
                // admitted, even if it is smaller.
                capReached = true;
                slots++;
                report?.GrammarDemoted.Add(function.Name);
            }
            else
            {
                slots++;
                kept++;
                used += weights[function];
                if (HasStrictPriority(function, options))
                {
                    priorityUsed += weights[function];
                }

                continue;
            }

            strictSchemas[function] = null;
        }

        strictDemoted?.AddRange(candidates.Where(overCount.Contains).Select(f => f.Name));   // in catalog order
        if (report is not null)
        {
            report.Fingerprint = fingerprint;
            report.WeightBudget = allowed;
            report.StrictWeight = used;
            report.PriorityWeight = priorityUsed;
        }

        var array = new JsonArray();
        foreach (var tool in tools)
        {
            switch (tool)
            {
                case AIFunctionDeclaration function:
                    var strict = strictSchemas[function];
                    var definition = new JsonObject
                    {
                        ["name"] = function.Name,
                        ["input_schema"] = strict ?? (function.JsonSchema.ValueKind == JsonValueKind.Object
                            ? JsonNode.Parse(function.JsonSchema.GetRawText())
                            : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),
                    };
                    if (!string.IsNullOrWhiteSpace(function.Description))
                    {
                        definition["description"] = function.Description;
                    }

                    if (strict is not null)
                    {
                        definition["strict"] = true;
                        report?.StrictTools.Add(function.Name);
                    }

                    if (toolChanges?.Group(function.Name) > 0)
                    {
                        definition["defer_loading"] = true;
                    }

                    array.AddNode(definition);
                    break;
                case HostedWebSearchTool:
                    array.AddNode(new JsonObject
                    {
                        ["type"] = AnthropicModels.SupportsDynamicWebSearch(model) ? "web_search_20260209" : "web_search_20250305",
                        ["name"] = "web_search",
                        ["max_uses"] = settings.WebSearchMaxUses,
                    });
                    break;
                default:
                    throw new NotSupportedException($"Anthropic: a tool of type {tool.GetType().Name} is not supported.");
            }
        }

        body["tools"] = array;
        ApplyToolChoice(options, body, model);
    }

    // The application replaces the whole catalog. Keep its explicit settings on the first attempt. On recovery
    // remove only strict flags, and only from the copy going on the wire.
    private static void ApplyRawToolBudget(JsonArray tools, ChatOptions options, string model, JsonNode? format,
        StrictComplexityReport? report, Func<string, int?>? weightBudget)
    {
        if (report is null && weightBudget is null) return;

        var priority = PriorityNames(options.AdditionalProperties?.TryGetValue(ZiarnoKeys.StrictToolPriority, out var raw) == true ? raw : null);
        var strict = tools.OfType<JsonObject>()
            .Where(tool => tool["strict"]?.GetValueKind() == JsonValueKind.True && Str(tool["name"]) is { Length: > 0 })
            .Select(tool => (Tool: tool, Name: Str(tool["name"])!, Weight: AnthropicStrictGrammar.Weight(tool["input_schema"])))
            .ToList();
        if (strict.Count == 0) return;

        var ranked = strict.Select(item => (item.Tool, item.Name, item.Weight, Priority: priority.IndexOf(item.Name)))
            .OrderBy(item => item.Priority < 0 ? int.MaxValue : item.Priority)
            .ThenBy(item => item.Weight)
            .ThenBy(item => item.Name, StringComparer.Ordinal)
            .ToArray();
        var catalog = ranked.Select(item => (item.Name, (JsonNode?)item.Tool["input_schema"]))
            .Prepend(("|raw", null)).Append(("|all", tools));
        var fingerprint = AnthropicStrictGrammar.Fingerprint(model, catalog, format, 0);
        var allowed = weightBudget?.Invoke(fingerprint);
        var used = 0;
        var priorityUsed = 0;
        var over = false;
        foreach (var item in ranked)
        {
            if (allowed is { } cap && (over || used + item.Weight > cap))
            {
                over = true;
                item.Tool.Remove("strict");
                report?.GrammarDemoted.Add(item.Name);
            }
            else
            {
                used += item.Weight;
                if (item.Priority >= 0) priorityUsed += item.Weight;
            }
        }

        if (report is null) return;
        report.Fingerprint = fingerprint;
        report.WeightBudget = allowed;
        report.StrictWeight = used;
        report.PriorityWeight = priorityUsed;
        report.StrictTools.AddRange(strict.Where(item => item.Tool.ContainsKey("strict")).Select(item => item.Name));
    }

    private static void ApplyToolChoice(ChatOptions options, JsonObject body, string model)
    {
        var noForced = AnthropicModels.RejectsForcedToolChoice(model);
        JsonObject? choice = options.ToolMode switch
        {
            NoneChatToolMode => new JsonObject { ["type"] = "none" },
            AutoChatToolMode => new JsonObject { ["type"] = "auto" },
            RequiredChatToolMode when noForced => new JsonObject { ["type"] = "auto" },
            RequiredChatToolMode { RequiredFunctionName: { } name } => new JsonObject { ["type"] = "tool", ["name"] = name },
            RequiredChatToolMode => new JsonObject { ["type"] = "any" },
            _ => null,
        };

        if (options.AllowMultipleToolCalls == false && Str(choice?["type"]) != "none")
        {
            choice ??= new JsonObject { ["type"] = "auto" };
            choice["disable_parallel_tool_use"] = true;
        }

        if (choice is not null)
        {
            body["tool_choice"] = choice;
        }
    }

    /// <summary>
    /// Strict mode of the request's tools: <see cref="ZiarnoKeys.StrictTools"/> from <c>ChatOptions.AdditionalProperties</c> (set in code or
    /// by the task through the model settings layer) as a <c>bool</c>, text, or a <c>JsonElement</c> after serialization; any other value means
    /// the provider setting.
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

    /// <summary>
    /// Priority order for strict mode: first the <see cref="ZiarnoKeys.StrictToolPriority"/> list in the options (in its order), then tools
    /// marked with that key, then the rest; marked tools and the rest are each ordered from the smallest grammar weight
    /// (<see cref="AnthropicStrictGrammar.Weight"/>), then by name. The position in the catalog does not matter, so a tool added in the middle
    /// of the list does not shift which tools get strict, and smaller schemas (cheaper in the grammar) go first. The choice depends only on
    /// the options and the tool set, so the same turn gives the same set (a stable request prefix for the cache and thinking signatures).
    /// </summary>
    internal static List<AIFunctionDeclaration> RankStrictTools(
        List<AIFunctionDeclaration> candidates, ChatOptions options, Func<AIFunctionDeclaration, int> weight)
    {
        var priority = PriorityNames(options.AdditionalProperties?.TryGetValue(ZiarnoKeys.StrictToolPriority, out var raw) == true ? raw : null);
        return [.. candidates
            .Select((function, index) => (Function: function, Index: index,
                Rank: priority.IndexOf(function.Name) is >= 0 and var listed ? listed
                    : IsMarked(function) ? priority.Count
                    : priority.Count + 1,
                Weight: weight(function)))
            .OrderBy(t => t.Rank)
            .ThenBy(t => t.Rank < priority.Count ? 0 : t.Weight)
            .ThenBy(t => t.Rank < priority.Count ? "" : t.Function.Name, StringComparer.Ordinal)
            .ThenBy(t => t.Index)
            .Select(t => t.Function)];
    }

    /// <summary>A tool with strict priority: on the <see cref="ZiarnoKeys.StrictToolPriority"/> list in the options, or marked with that key.</summary>
    internal static bool HasStrictPriority(AIFunctionDeclaration function, ChatOptions options) =>
        PriorityNames(options.AdditionalProperties?.TryGetValue(ZiarnoKeys.StrictToolPriority, out var raw) == true ? raw : null)
            .Contains(function.Name, StringComparer.Ordinal)
        || IsMarked(function);

    private static bool IsMarked(AIFunctionDeclaration function) =>
        function.AdditionalProperties.TryGetValue(ZiarnoKeys.StrictToolPriority, out var value) && IsTrue(value);

    /// <summary>Limit from <see cref="ZiarnoKeys.MaxStrictTools"/> in the options (a number, text or <c>JsonElement</c>) or from the provider settings.</summary>
    internal static int MaxStrictToolsFor(ChatOptions options, int providerDefault) =>
        options.AdditionalProperties?.TryGetValue(ZiarnoKeys.MaxStrictTools, out var value) == true
            ? value switch
            {
                int number => number,
                long number => (int)Math.Clamp(number, int.MinValue, int.MaxValue),
                JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt32(out var number) => number,
                _ when int.TryParse(AsString(value) ?? value?.ToString(), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => providerDefault,
            }
            : providerDefault;

    /// <summary>Tool names from <see cref="ZiarnoKeys.StrictToolPriority"/>: text (comma-separated), a list of texts, or a JSON array.</summary>
    private static List<string> PriorityNames(object? value)
    {
        IEnumerable<string?> names = value switch
        {
            string text => text.Split(','),
            JsonElement { ValueKind: JsonValueKind.String } element => (element.GetString() ?? "").Split(','),
            JsonElement { ValueKind: JsonValueKind.Array } element => element.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null),
            IEnumerable<string> list => list,
            _ => [],
        };

        var result = new List<string>();
        foreach (var name in names)
        {
            if (name?.Trim() is { Length: > 0 } trimmed && !result.Contains(trimmed, StringComparer.Ordinal))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static bool IsTrue(object? value) => value switch
    {
        bool flag => flag,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        _ => bool.TryParse(AsString(value), out var parsed) && parsed,
    };

    /// <summary>
    /// An enumeration that allows null (<c>"type": ["string", "null"]</c> with <c>"enum"</c>, as written by the Ziarno generator and
    /// <c>AIFunctionFactory</c>) as <c>anyOf</c> of the enumeration without null and the <c>null</c> type. In strict mode (strict tools,
    /// structured outputs) Anthropic rejects a type array next to <c>enum</c> ("Enum value … does not match declared type"), while without
    /// strict it accepts it (measured in November 2026 on Haiku 5.5), hence strict schemas only. Description, title and default value stay on
    /// the node, type keywords go to the branch with the type. Changes the node in place and returns it.
    /// </summary>
    internal static JsonNode? NullableEnumsAsAnyOf(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject schema:
                if (schema["type"] is JsonArray types && schema["enum"] is JsonArray values && schema["anyOf"] is null
                    && types.Count == 2 && types.Count(t => Str(t) == "null") == 1 && types.FirstOrDefault(t => Str(t) is { } x && x != "null") is { } single)
                {
                    var choices = new JsonArray();
                    foreach (var value in values)
                    {
                        if (value is not null && value.GetValueKind() != JsonValueKind.Null)
                        {
                            choices.AddNode(value.DeepClone());
                        }
                    }

                    schema.Remove("type");
                    schema.Remove("enum");
                    if (choices.Count == 0)
                    {
                        // Only null in the list: the node is simply null (the API rejects an empty enum).
                        schema["type"] = "null";
                    }
                    else
                    {
                        // Type keywords (format, pattern, minLength…) go to the branch with the type; only annotations stay next to anyOf.
                        var typed = new JsonObject { ["type"] = Str(single), ["enum"] = choices };
                        foreach (var (key, keyword) in schema.ToList())
                        {
                            if (key is not ("description" or "title" or "default" or "examples" or "$comment" or "deprecated" or "readOnly" or "writeOnly"))
                            {
                                schema.Remove(key);
                                typed[key] = keyword;
                            }
                        }

                        schema["anyOf"] = new JsonArray().AddNode(typed).AddNode(new JsonObject { ["type"] = "null" });
                    }
                }

                foreach (var (key, child) in schema.ToList())
                {
                    if (key is "properties" or "$defs" or "definitions" or "patternProperties" && child is JsonObject named)
                    {
                        foreach (var (_, subschema) in named.ToList())
                        {
                            NullableEnumsAsAnyOf(subschema);
                        }
                    }
                    else if (key is not ("enum" or "const" or "default" or "examples" or "required"))
                    {
                        NullableEnumsAsAnyOf(child);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    NullableEnumsAsAnyOf(item);
                }

                break;
        }

        return node;
    }

    /// <summary>JSON format instruction for a schema that is not sent as <c>output_config.format</c>.</summary>
    /// <remarks>
    /// Given only "respond with JSON matching this schema", Haiku 5.5 returned a copy of the schema instead of data (for a schema with unions
    /// above the limit), so the instruction says explicitly that the schema describes the fields, and the <c>$schema</c> keyword is removed.
    /// </remarks>
    internal static string FormatInstruction(string schema)
    {
        try
        {
            if (JsonNode.Parse(schema) is JsonObject parsed && parsed.Remove("$schema"))
            {
                schema = parsed.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // The schema is unreadable; it is sent unchanged.
        }

        return (ZiarnoTexts.Language == ZiarnoLanguage.Polish
            ? "Odpowiedz wyłącznie poprawnym JSON-em zgodnym z tym schematem JSON, bez żadnego innego tekstu. Zwróć dane (wartości pól), "
            : "Respond only with valid JSON that conforms to this JSON schema, with no other text. Return the data (field values), ")
            + (ZiarnoTexts.Language == ZiarnoLanguage.Polish
                ? "a nie sam schemat — schemat tylko opisuje pola i typy odpowiedzi:\n"
                : "not the schema itself; the schema only describes the fields and types of the response:\n") + schema;
    }

    /// <summary>
    /// Strict schema complexity as Anthropic counts it (measured in November 2026 on Haiku 5.5): <c>Unions</c> is the number of object fields
    /// (<c>properties</c> entries at every level, also in <c>anyOf</c> branches and array items) whose schema has <c>anyOf</c> or a type
    /// array; the root itself and the schema of array items do not count (a field <c>u</c> with a union of two object cases and nullable
    /// fields a, a2, b in those cases is 4 parameters). <c>Optional</c> is the number of fields not in their object's <c>required</c>.
    /// </summary>
    internal static StrictComplexity Complexity(JsonNode? schema)
    {
        var unions = 0;
        var optional = 0;
        Walk(schema);
        return new StrictComplexity(unions, optional);

        void Walk(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj["properties"] is JsonObject properties)
                    {
                        var required = (obj["required"] as JsonArray ?? []).Select(Str).OfType<string>().ToHashSet(StringComparer.Ordinal);
                        foreach (var (name, property) in properties)
                        {
                            if (property is JsonObject p && (p["anyOf"] is JsonArray || p["oneOf"] is JsonArray || p["type"] is JsonArray))
                            {
                                unions++;
                            }

                            if (!required.Contains(name))
                            {
                                optional++;
                            }

                            Walk(property);
                        }
                    }

                    foreach (var (key, child) in obj)
                    {
                        if (key is not ("properties" or "enum" or "const" or "default" or "examples" or "required"))
                        {
                            Walk(child);
                        }
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Walk(item);
                    }

                    break;
            }
        }
    }

    private static bool DemoteFormat(StrictComplexityReport? report, StrictComplexity complexity)
    {
        if (report is not null)
        {
            report.DemotedFormat = complexity;
        }

        return false;
    }

    /// <summary>
    /// Leaves strict mode after a 400 about schema complexity ("too many parameters with union types", "too many optional parameters",
    /// "Schema is too complex"), i.e. internal API limits that cannot be computed in advance: turns <c>output_config.format</c> into a format
    /// instruction in the system prompt and removes <c>strict</c> from the tools. Returns <c>false</c> when there was nothing to remove.
    /// </summary>
    internal static bool DropStrict(JsonObject body)
    {
        var changed = false;
        if (body["output_config"] is JsonObject output && output["format"] is JsonObject format)
        {
            output.Remove("format");
            if (output.Count == 0)
            {
                body.Remove("output_config");
            }

            var instruction = new JsonObject { ["type"] = "text", ["text"] = FormatInstruction(format["schema"]?.ToJsonString() ?? "{}") };
            if (body["system"] is JsonArray system)
            {
                system.AddNode(instruction);
            }
            else
            {
                // A system prompt given as text (e.g. overridden by the application's RawRepresentationFactory) stays as the first block.
                var blocks = new JsonArray();
                if (Str(body["system"]) is { Length: > 0 } text)
                {
                    blocks.AddNode(new JsonObject { ["type"] = "text", ["text"] = text });
                }

                body["system"] = blocks.AddNode(instruction);
            }

            changed = true;
        }

        foreach (var tool in (body["tools"] as JsonArray ?? []).OfType<JsonObject>())
        {
            changed |= tool.Remove("strict");
        }

        return changed;
    }

    /// <summary>
    /// A tool_use identifier must match <c>^[a-zA-Z0-9_-]+$</c> (matters for history from other providers). The result depends only on
    /// <paramref name="callId"/>, because the call and its result are converted separately.
    /// </summary>
    internal static string ToolId(string callId)
    {
        var clean = ToolIdCleaner().Replace(callId, "_");
        return clean.Length == 0 ? "tool_without_id" : clean;
    }

    internal static string? AsString(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };

    internal static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    [GeneratedRegex("[^a-zA-Z0-9_-]")]
    private static partial Regex ToolIdCleaner();
}

/// <summary>Number of fields with a union (<c>anyOf</c> or a type array) and of optional fields in a strict schema.</summary>
internal readonly record struct StrictComplexity(int Unions, int Optional);

/// <summary>
/// Joint complexity limit of the strict schemas in one Anthropic request: structured output and all strict tools together.
/// A limit of 0 or less means no limit.
/// </summary>
internal sealed class StrictBudget(int maxUnions, int maxOptional)
{
    public int Unions { get; private set; }

    public int Optional { get; private set; }

    /// <summary>Whether a schema fits in what is left (without adding it).</summary>
    public bool Fits(StrictComplexity complexity) =>
        !((maxUnions > 0 && Unions + complexity.Unions > maxUnions) || (maxOptional > 0 && Optional + complexity.Optional > maxOptional));

    public bool TryAdd(StrictComplexity complexity)
    {
        if (!Fits(complexity))
        {
            return false;
        }

        Unions += complexity.Unions;
        Optional += complexity.Optional;
        return true;
    }
}

/// <summary>
/// What building the request took out of strict mode because of the complexity limits and the grammar weight budget; used for the log
/// warning, usage counters and retries after a grammar rejection.
/// </summary>
internal sealed class StrictComplexityReport
{
    /// <summary>Fingerprint of the strict candidates (<see cref="AnthropicStrictGrammar.Fingerprint"/>); null for a request without candidates.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>Weight budget applied to the request (after a grammar rejection, from memory or from history); null means no budget.</summary>
    public int? WeightBudget { get; set; }

    /// <summary>Total weight of the strict tools in the request.</summary>
    public int StrictWeight { get; set; }

    /// <summary>
    /// Weight of the strict tools with priority (the <see cref="ZiarnoKeys.StrictToolPriority"/> list and the marker on a tool), a part of
    /// <see cref="StrictWeight"/>; the first recovery step does not go below it when the request also had other tools.
    /// </summary>
    public int PriorityWeight { get; set; }

    /// <summary>Strict tools in the request, in catalog order.</summary>
    public List<string> StrictTools { get; } = [];

    /// <summary>Tools without strict because of the grammar weight budget.</summary>
    public List<string> GrammarDemoted { get; } = [];

    /// <summary>Complexity of a structured output schema sent as an instruction instead of <c>output_config.format</c>; null means unchanged.</summary>
    public StrictComplexity? DemotedFormat { get; set; }

    /// <summary>Tools sent without strict because their schema did not fit in the limit.</summary>
    public List<string> DemotedTools { get; } = [];

    public bool Any => DemotedFormat is not null || DemotedTools.Count > 0;
}

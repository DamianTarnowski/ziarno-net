using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.Google;

/// <summary>
/// Gemini Live protocol (<c>BidiGenerateContent</c>: Vertex <c>LlmBidiService</c> and Gemini API <c>GenerativeService</c> — the same
/// camelCase fields, verified on gemini-3.8-live in November 2026) without the network: the <c>setup</c> message from MEAI session options,
/// client events and usage from <c>usageMetadata</c>. Mapping server events to MEAI messages needs turn state, see
/// <see cref="GeminiLiveTranslator"/>.
/// </summary>
internal static class GeminiLiveProtocol
{
    /// <summary>PCM16 sample rate sent by Ziarno applications (as in OpenAI Realtime); Gemini resamples it itself (verified).</summary>
    public const int DefaultInputRate = 24000;

    /// <summary>
    /// <c>{"setup": …}</c>. When <see cref="RealtimeSessionOptions.RawRepresentationFactory"/> returns a <c>setup</c> object
    /// (<see cref="JsonObject"/> or JSON text), it is the starting point and the options only fill in missing fields (MEAI convention).
    /// The model always comes from the Ziarno route.
    /// </summary>
    /// <param name="options">Session options merged with the task configuration.</param>
    /// <param name="modelPath">Full model name (Vertex: <c>projects/…/models/…</c>, Gemini API: <c>models/…</c>).</param>
    /// <param name="settings">Live route settings (thinking, context window).</param>
    /// <param name="resumeHandle">Resumption handle (a new connection of the same conversation) or null.</param>
    public static JsonObject Setup(RealtimeSessionOptions options, string modelPath, GeminiLiveSettings settings, string? resumeHandle)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.SessionKind == RealtimeSessionKind.Transcription)
        {
            throw new NotSupportedException("Ziarno.Google: transcription-only sessions (RealtimeSessionKind.Transcription) are not supported in Gemini Live.");
        }

        var extra = options as ZiarnoRealtimeSessionOptions;
        var setup = Raw(options.RawRepresentationFactory?.Invoke()) ?? [];
        setup["model"] = modelPath;

        var generation = setup["generationConfig"] as JsonObject ?? [];
        if (options.OutputModalities is { Count: > 0 } modalities)
        {
            var list = new JsonArray();
            foreach (var modality in modalities)
            {
                list.AddNode(JsonValue.Create(modality.ToUpperInvariant()));
            }

            SetIfMissing(generation, "responseModalities", list);
        }
        else
        {
            var audio = new JsonArray();
            audio.AddNode(JsonValue.Create("AUDIO"));
            SetIfMissing(generation, "responseModalities", audio);
        }

        var audioOut = generation["responseModalities"] is JsonArray final
            && final.Any(m => m is JsonValue v && v.TryGetValue<string>(out var name) && string.Equals(name, "AUDIO", StringComparison.OrdinalIgnoreCase));

        if (audioOut)
        {
            var speech = generation["speechConfig"] as JsonObject ?? [];
            if (!string.IsNullOrWhiteSpace(options.Voice))
            {
                SetIfMissing(speech, "voiceConfig", new JsonObject
                {
                    ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = options.Voice },
                });
            }

            if (!string.IsNullOrWhiteSpace(extra?.Language))
            {
                SetIfMissing(speech, "languageCode", extra.Language);
            }

            if (speech.Count > 0)
            {
                generation["speechConfig"] = speech;
            }
        }

        if (options.MaxOutputTokens is { } max)
        {
            SetIfMissing(generation, "maxOutputTokens", max);
        }

        // Vertex rejects thinkingConfig in Live models for projects that are not allowlisted (close 1007 "Current project is not
        // allowlisted to customize the thinking level", as of November 2026), so reasoning is sent only where the route allows it.
        if (settings.Thinking && extra?.Reasoning is { } effort
            && GeminiRequest.Thinking(ThinkingFamily(modelPath), new ReasoningOptions { Effort = effort }) is { } thinking)
        {
            SetIfMissing(generation, "thinkingConfig", thinking);
        }

        if (generation.Count > 0)
        {
            setup["generationConfig"] = generation;
        }

        if (!string.IsNullOrWhiteSpace(options.Instructions))
        {
            var parts = new JsonArray();
            parts.AddNode(new JsonObject { ["text"] = options.Instructions });
            SetIfMissing(setup, "systemInstruction", new JsonObject { ["parts"] = parts });
        }

        if (extra?.Continuation?.History is { Length: > 0 } history)
        {
            // The transcript of the conversation being taken over goes in a separate part, also when the application gave the instructions in the raw configuration.
            if (setup["systemInstruction"] is not JsonObject system)
            {
                setup["systemInstruction"] = system = [];
            }

            if (system["parts"] is not JsonArray parts)
            {
                system["parts"] = parts = [];
            }

            parts.AddNode(new JsonObject { ["text"] = history });
        }

        // Live has no function calling mode, so "no tools" and "only this function" can only be expressed by omitting the declarations.
        if (options.Tools is { Count: > 0 } tools && options.ToolMode is not NoneChatToolMode)
        {
            SetIfMissing(setup, "tools", Tools(options.ToolMode is RequiredChatToolMode { RequiredFunctionName: { } required }
                ? tools.Where(tool => tool is AIFunctionDeclaration && tool.Name == required)
                : tools));
        }

        if (RealtimeInputConfig(extra?.TurnDetection, options.VoiceActivityDetection) is { } input)
        {
            SetIfMissing(setup, "realtimeInputConfig", input);
        }

        // Transcription is part of the model (billed in its tokens as text output). It is always on, because without it
        // the application does not know what the model heard and what it said.
        SetIfMissing(setup, "inputAudioTranscription", new JsonObject());
        if (audioOut)
        {
            SetIfMissing(setup, "outputAudioTranscription", new JsonObject());
        }

        // Every Live turn pays for the whole conversation context (Vertex pricing: "Session Context Window"); a sliding window keeps the cost
        // of a turn under control in a long conversation.
        if (settings.CompressionTriggerTokens > 0)
        {
            SetIfMissing(setup, "contextWindowCompression", new JsonObject
            {
                ["triggerTokens"] = settings.CompressionTriggerTokens,
                ["slidingWindow"] = new JsonObject { ["targetTokens"] = Math.Max(settings.CompressionTargetTokens, 1) },
            });
        }

        if (settings.Resumption)
        {
            setup["sessionResumption"] = resumeHandle is null ? new JsonObject() : new JsonObject { ["handle"] = resumeHandle };
        }
        else
        {
            setup.Remove("sessionResumption");
        }
        return new JsonObject { ["setup"] = setup };
    }

    /// <summary>
    /// Gemini API ephemeral token for the browser: <c>POST v1beta/auth_tokens</c> with <c>uses: 1</c>, <c>expireTime</c> (until
    /// when messages may be sent, i.e. the call time limit), <c>newSessionExpireTime</c> (the window for starting) and
    /// <c>bidiGenerateContentSetup</c> — the same <c>setup</c> as a server session. Without <c>fieldMask</c> the provider locks the whole
    /// configuration: the browser's <c>setup</c> message does not change it (verified live in November 2026). <c>sessionResumption</c>
    /// stays (the provider sends handles), but resuming with the same token is rejected — "Token has been used too many times",
    /// and after the window "new_session_expire_time deadline exceeded" (November 2026); to resume, issue a new token with the handle
    /// in the locked <c>setup</c>.
    /// </summary>
    public static JsonObject AuthTokenRequest(JsonObject setupMessage, DateTimeOffset expireTime, DateTimeOffset newSessionExpireTime) => new()
    {
        ["uses"] = 1,
        ["expireTime"] = Timestamp(expireTime),
        ["newSessionExpireTime"] = Timestamp(newSessionExpireTime),
        ["bidiGenerateContentSetup"] = (setupMessage["setup"] ?? setupMessage).DeepClone(),
    };

    /// <summary><c>auth_tokens</c> response: the token is in <c>name</c> (<c>auth_tokens/…</c>); null when missing.</summary>
    public static string? AuthToken(JsonElement root) => Str(root, "name") is { Length: > 0 } name ? name : null;

    /// <summary>Time as a protobuf Timestamp (RFC 3339, UTC).</summary>
    private static string Timestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Model family for <see cref="GeminiRequest.Thinking"/>: 2.x — token budget, 3+ — level.</summary>
    private static string ThinkingFamily(string modelPath)
    {
        var name = modelPath[(modelPath.LastIndexOf('/') + 1)..];
        return name.Contains("-2.", StringComparison.Ordinal) || name.StartsWith("gemini-2", StringComparison.OrdinalIgnoreCase)
            ? "gemini-2.5"
            : name;
    }

    /// <summary>
    /// End-of-utterance detection: <c>none</c> or VAD disabled → <c>automaticActivityDetection.disabled</c> (push-to-talk:
    /// the application commits the utterance and Ziarno sends <c>activityStart</c>/<c>activityEnd</c>); in automatic mode threshold →
    /// start-of-speech sensitivity, "eagerness" → end-of-speech sensitivity, silence and prefix audio in ms; barge-in →
    /// <c>activityHandling</c>. Gemini has no <c>semantic_vad</c>: detection is always automatic on the model side.
    /// </summary>
    internal static JsonObject? RealtimeInputConfig(RealtimeTurnDetectionOptions? turn, VoiceActivityDetectionOptions? vad)
    {
        if (turn is null && vad is null)
        {
            return null;
        }

        var config = new JsonObject();
        var detection = new JsonObject();
        if (IsManual(turn, vad))
        {
            detection["disabled"] = true;
        }
        else
        {
            if (turn?.Threshold is { } threshold && threshold is >= 0.6 or <= 0.4)
            {
                // Higher threshold = less reaction to background noise = lower sensitivity.
                detection["startOfSpeechSensitivity"] = threshold >= 0.6 ? "START_SENSITIVITY_LOW" : "START_SENSITIVITY_HIGH";
            }

            switch (turn?.Eagerness?.Trim().ToLowerInvariant())
            {
                case "high":
                    detection["endOfSpeechSensitivity"] = "END_SENSITIVITY_HIGH";
                    break;
                case "low":
                    detection["endOfSpeechSensitivity"] = "END_SENSITIVITY_LOW";
                    break;
            }

            if (turn?.PrefixPaddingMs is { } prefix)
            {
                detection["prefixPaddingMs"] = prefix;
            }

            if (turn?.SilenceMs is { } silence)
            {
                detection["silenceDurationMs"] = silence;
            }
        }

        if (detection.Count > 0)
        {
            config["automaticActivityDetection"] = detection;
        }

        if ((turn?.Interrupt ?? vad?.AllowInterruption) is { } interrupt)
        {
            config["activityHandling"] = interrupt ? "START_OF_ACTIVITY_INTERRUPTS" : "NO_INTERRUPTION";
        }

        return config.Count > 0 ? config : null;
    }

    /// <summary>Push-to-talk: <c>TurnDetection:Type = none</c> or <c>VoiceActivityDetection.Enabled = false</c>.</summary>
    internal static bool IsManual(RealtimeTurnDetectionOptions? turn, VoiceActivityDetectionOptions? vad) =>
        string.Equals(turn?.Type?.Trim(), "none", StringComparison.OrdinalIgnoreCase) || vad is { Enabled: false };

    /// <summary>Tools: <c>functionDeclarations</c> with JSON Schema (<c>parametersJsonSchema</c>, as in chat) and Google Search.</summary>
    public static JsonArray Tools(IEnumerable<AITool> tools)
    {
        var declarations = new JsonArray();
        var result = new JsonArray();
        foreach (var tool in tools)
        {
            switch (tool)
            {
                case AIFunctionDeclaration function:
                    var declaration = new JsonObject
                    {
                        ["name"] = function.Name,
                        ["parametersJsonSchema"] = function.JsonSchema.ValueKind == JsonValueKind.Object
                            ? JsonNode.Parse(function.JsonSchema.GetRawText())
                            : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                    };
                    if (!string.IsNullOrWhiteSpace(function.Description))
                    {
                        declaration["description"] = function.Description;
                    }

                    declarations.AddNode(declaration);
                    break;
                case HostedWebSearchTool:
                    result.AddNode(new JsonObject { ["googleSearch"] = new JsonObject() });
                    break;
                default:
                    throw new NotSupportedException($"Ziarno.Google realtime: tool of type {tool.GetType().Name} is not supported (functions and Google Search only).");
            }
        }

        if (declarations.Count > 0)
        {
            result.Insert(0, new JsonObject { ["functionDeclarations"] = declarations });
        }

        return result;
    }

    // ---------------------------------------------------------------- client → provider

    public static JsonObject Audio(ReadOnlySpan<byte> pcm, int rate) => new()
    {
        ["realtimeInput"] = new JsonObject
        {
            ["audio"] = new JsonObject { ["data"] = Convert.ToBase64String(pcm), ["mimeType"] = "audio/pcm;rate=" + rate.ToString(CultureInfo.InvariantCulture) },
        },
    };

    public static JsonObject Image(ReadOnlySpan<byte> data, string mediaType) => new()
    {
        ["realtimeInput"] = new JsonObject { ["video"] = new JsonObject { ["data"] = Convert.ToBase64String(data), ["mimeType"] = mediaType } },
    };

    /// <summary>User text as live input; Live 3.x models do not accept <c>clientContent</c> as the first turn.</summary>
    public static JsonObject Text(string text) => new() { ["realtimeInput"] = new JsonObject { ["text"] = text } };

    /// <summary>The microphone went silent: the model ends the turn without waiting for silence (otherwise VAD needs about 2 s of silence in the stream).</summary>
    public static JsonObject AudioStreamEnd() => new() { ["realtimeInput"] = new JsonObject { ["audioStreamEnd"] = true } };

    public static JsonObject ActivityStart() => new() { ["realtimeInput"] = new JsonObject { ["activityStart"] = new JsonObject() } };

    public static JsonObject ActivityEnd() => new() { ["realtimeInput"] = new JsonObject { ["activityEnd"] = new JsonObject() } };

    /// <summary>Function result: <c>{id, name, response:{output|error}}</c> (as in Gemini chat).</summary>
    public static JsonObject FunctionResponse(FunctionResultContent result, string name)
    {
        JsonNode? output = result.Result switch
        {
            null => null,
            string text => text,
            JsonElement element => JsonNode.Parse(element.GetRawText()),
            JsonNode node => node.DeepClone(),
            var other => ZiarnoJson.ToolResultToString(other),
        };
        return new JsonObject
        {
            ["id"] = result.CallId,
            ["name"] = name,
            ["response"] = new JsonObject { [result.Exception is null ? "output" : "error"] = output ?? result.Exception?.Message ?? "" },
        };
    }

    public static JsonObject ToolResponse(IEnumerable<JsonObject> responses)
    {
        var list = new JsonArray();
        foreach (var response in responses)
        {
            list.AddNode(response);
        }

        return new JsonObject { ["toolResponse"] = new JsonObject { ["functionResponses"] = list } };
    }

    /// <summary>Sample rate from the audio media type (<c>audio/pcm;rate=16000</c>), from the session format, or the default 24 kHz.</summary>
    public static int InputRate(string? mediaType, RealtimeAudioFormat? sessionFormat)
    {
        if (mediaType is not null)
        {
            var index = mediaType.IndexOf("rate=", StringComparison.OrdinalIgnoreCase);
            if (index >= 0)
            {
                var digits = new string([.. mediaType[(index + 5)..].TakeWhile(char.IsDigit)]);
                if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rate) && rate > 0)
                {
                    return rate;
                }
            }
        }

        return sessionFormat is { SampleRate: > 0 } format ? format.SampleRate : DefaultInputRate;
    }

    // ---------------------------------------------------------------- usage

    /// <summary>
    /// <c>usageMetadata</c> of one turn → MEAI usage. Gemini Live reports each turn separately, and the prompt of a turn contains the whole
    /// context so far (pricing counts it the same way), so turns are summed. Vertex reports output as
    /// <c>candidatesTokenCount</c>/<c>candidatesTokensDetails</c>, the Gemini API as <c>responseTokenCount</c>/<c>responseTokensDetails</c>.
    /// Thoughts (<c>thoughtsTokenCount</c>) are text output, as in Gemini chat and in the pricing ("response and reasoning").
    /// The split into text, audio and images comes from <c>…TokensDetails</c>; the tool prompt (<c>toolUsePromptTokenCount</c>) is added
    /// to the input by its modalities (as text when there is no split).
    /// </summary>
    public static UsageDetails Usage(JsonElement usage)
    {
        var prompt = Long(usage, "promptTokenCount") ?? 0;
        var toolPrompt = Long(usage, "toolUsePromptTokenCount") ?? 0;
        var candidates = Long(usage, "candidatesTokenCount") ?? Long(usage, "responseTokenCount") ?? 0;
        var thoughts = Long(usage, "thoughtsTokenCount") ?? 0;
        var (textIn, audioIn, imageIn, hasInput) = Modalities(usage, "promptTokensDetails");
        var (toolText, toolAudio, toolImage, hasTool) = Modalities(usage, "toolUsePromptTokensDetails");
        if (toolPrompt > 0 && !hasTool)
        {
            toolText = toolPrompt;
        }

        var (textOut, audioOut, _, hasOutput) = Modalities(usage, usage.TryGetProperty("candidatesTokensDetails", out _) ? "candidatesTokensDetails" : "responseTokensDetails");
        var result = new UsageDetails
        {
            InputTokenCount = prompt + toolPrompt,
            OutputTokenCount = candidates + thoughts,
            ReasoningTokenCount = thoughts,
            TotalTokenCount = Long(usage, "totalTokenCount"),
            CachedInputTokenCount = Long(usage, "cachedContentTokenCount"),
        };
        if (hasInput || hasTool)
        {
            // The Gemini API can report a prompt larger than the sum of modalities (655 against 333 + 297 in a November 2026 recording); the rest
            // is counted as text, so that no token drops out of the cost.
            var rest = prompt + toolPrompt - (textIn + audioIn + imageIn + toolText + toolAudio + toolImage);
            if (rest > 0)
            {
                textIn += rest;
            }

            result.InputTextTokenCount = textIn + toolText;
            result.InputAudioTokenCount = audioIn + toolAudio;
            if (imageIn + toolImage > 0)
            {
                result.AdditionalCounts ??= [];
                result.AdditionalCounts[ZiarnoKeys.ImageInputTokens] = imageIn + toolImage;
            }
        }

        if (hasOutput)
        {
            // Text output includes thoughts, as in the pricing; audio is separate.
            result.OutputTextTokenCount = textOut + thoughts;
            result.OutputAudioTokenCount = audioOut;
        }

        var (_, cachedAudio, cachedImage, _) = Modalities(usage, "cacheTokensDetails");
        if (cachedAudio > 0 || cachedImage > 0)
        {
            result.AdditionalCounts ??= [];
            if (cachedAudio > 0)
            {
                result.AdditionalCounts[ZiarnoKeys.CachedAudioInputTokens] = cachedAudio;
            }

            if (cachedImage > 0)
            {
                result.AdditionalCounts[ZiarnoKeys.CachedImageInputTokens] = cachedImage;
            }
        }

        return result;
    }

    private static (long Text, long Audio, long Image, bool Present) Modalities(JsonElement usage, string field)
    {
        if (!usage.TryGetProperty(field, out var details) || details.ValueKind != JsonValueKind.Array)
        {
            return (0, 0, 0, false);
        }

        long text = 0, audio = 0, image = 0;
        foreach (var detail in details.EnumerateArray())
        {
            var count = Long(detail, "tokenCount") ?? 0;
            switch (Str(detail, "modality"))
            {
                case "AUDIO":
                    audio += count;
                    break;
                case "IMAGE" or "VIDEO" or "DOCUMENT":
                    image += count;
                    break;
                default:
                    text += count;
                    break;
            }
        }

        return (text, audio, image, true);
    }

    /// <summary>Sums usage (e.g. two messages with <c>usageMetadata</c> before the end of a turn).</summary>
    public static UsageDetails Add(UsageDetails? left, UsageDetails right)
    {
        if (left is null)
        {
            return right;
        }

        left.Add(right);
        return left;
    }

    // ---------------------------------------------------------------- helpers

    internal static JsonObject? Raw(object? raw) => raw switch
    {
        JsonObject node => (JsonObject)node.DeepClone(),
        JsonElement { ValueKind: JsonValueKind.Object } element => JsonNode.Parse(element.GetRawText()) as JsonObject,
        string text when text.TrimStart().StartsWith('{') => JsonNode.Parse(text) as JsonObject,
        _ => null,
    };

    private static void SetIfMissing(JsonObject target, string key, JsonNode? value)
    {
        if (!target.ContainsKey(key))
        {
            target[key] = value;
        }
    }

    internal static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static long? Long(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var number)
            ? number
            : null;

    internal static bool True(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>Time in protobuf Duration format (<c>"3.599687500s"</c>) → ms.</summary>
    internal static int? DurationMs(string? duration) =>
        duration is { Length: > 1 } && duration.EndsWith('s')
        && double.TryParse(duration[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            ? (int)Math.Round(seconds * 1000)
            : null;
}

/// <summary>Live route settings: whether to send <c>thinkingConfig</c>, and the context window (0 — no compression).</summary>
internal sealed record GeminiLiveSettings(bool Thinking, int CompressionTriggerTokens, int CompressionTargetTokens, bool Resumption = true);

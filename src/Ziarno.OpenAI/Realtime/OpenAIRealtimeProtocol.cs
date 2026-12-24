using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Ziarno.Providers;

namespace Ziarno.OpenAI;

/// <summary>
/// Realtime GA protocol (OpenAI <c>wss://api.openai.com/v1/realtime</c> and Azure <c>/openai/v1/realtime</c>, checked with
/// gpt-realtime-2.1 in November 2026) ↔ Microsoft.Extensions.AI messages. No network access, so every mapping can be tested on a
/// recording of a real session. The beta event names (<c>response.audio.delta</c>, <c>response.text.delta</c>) are recognized too.
/// </summary>
internal static class OpenAIRealtimeProtocol
{
    /// <summary>Default PCM16 sample rate in Realtime (input and output).</summary>
    public const int DefaultSampleRate = 24000;

    // ---------------------------------------------------------------- client → provider

    /// <summary><c>session.update</c> built from the session options (Ziarno merges them with the task configuration beforehand).</summary>
    public static JsonObject SessionUpdate(RealtimeSessionOptions options, string? eventId = null)
    {
        var session = Session(options);
        if (session.ContainsKey("model"))   // only the raw object of the application can have put it here
        {
            throw RawRequest.Refused("model", "add that model to the configuration and use it in the voice task", "Ziarno.OpenAI realtime", options.Model);
        }

        var update = new JsonObject { ["type"] = "session.update", ["session"] = session };
        if (eventId is not null)
        {
            update["event_id"] = eventId;
        }

        return update;
    }

    /// <summary>
    /// The <c>truncation</c> field of a GA session: <c>"auto"</c>, <c>"disabled"</c> or
    /// <c>{"type":"retention_ratio","retention_ratio":…,"token_limits":{"post_instructions":…}}</c>.
    /// </summary>
    internal static JsonNode Truncation(RealtimeTruncationOptions truncation)
    {
        var type = (truncation.Type ?? "auto").Trim().ToLowerInvariant();
        if (type != "retention_ratio")
        {
            return JsonValue.Create(type);
        }

        var node = new JsonObject { ["type"] = type, ["retention_ratio"] = truncation.RetentionRatio ?? 1.0 };
        if (truncation.PostInstructionsTokens is { } limit)
        {
            node["token_limits"] = new JsonObject { ["post_instructions"] = limit };
        }

        return node;
    }

    /// <summary>
    /// The <c>session</c> object. When <see cref="RealtimeSessionOptions.RawRepresentationFactory"/> returns a <see cref="JsonObject"/>
    /// (or JSON text), it is the starting point and the options only fill in what it does not contain (MEAI convention).
    /// </summary>
    public static JsonObject Session(RealtimeSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.SessionKind == RealtimeSessionKind.Transcription)
        {
            throw new NotSupportedException("Ziarno.OpenAI: transcription-only sessions (RealtimeSessionKind.Transcription) are not supported yet.");
        }

        var session = Raw(options.RawRepresentationFactory?.Invoke()) ?? [];
        var extra = options as ZiarnoRealtimeSessionOptions;
        SetIfMissing(session, "type", "realtime");
        if (!string.IsNullOrWhiteSpace(options.Instructions))
        {
            SetIfMissing(session, "instructions", options.Instructions);
        }

        if (options.OutputModalities is { Count: > 0 } modalities)
        {
            var list = new JsonArray();
            foreach (var modality in modalities)
            {
                list.AddNode(JsonValue.Create(modality.ToLowerInvariant()));
            }

            SetIfMissing(session, "output_modalities", list);
        }

        if (options.MaxOutputTokens is { } max)
        {
            SetIfMissing(session, "max_output_tokens", max);
        }

        if (extra?.Reasoning is { } effort)
        {
            SetIfMissing(session, "reasoning", new JsonObject { ["effort"] = ReasoningLevels.ToApiString(effort) });
        }

        if (extra?.Truncation is { } truncation)
        {
            SetIfMissing(session, "truncation", Truncation(truncation));
        }

        if (options.Tools is { Count: > 0 } tools)
        {
            SetIfMissing(session, "tools", Tools(tools));
        }

        if (ToolChoice(options.ToolMode) is { } choice)
        {
            SetIfMissing(session, "tool_choice", choice);
        }

        var audio = session["audio"] as JsonObject ?? [];
        var input = audio["input"] as JsonObject ?? [];
        var output = audio["output"] as JsonObject ?? [];
        if (options.InputAudioFormat is { } inputFormat)
        {
            SetIfMissing(input, "format", Format(inputFormat));
        }

        if (options.TranscriptionOptions is { ModelId.Length: > 0 } transcription)
        {
            var node = new JsonObject { ["model"] = transcription.ModelId };
            if (!string.IsNullOrWhiteSpace(transcription.SpeechLanguage))
            {
                node["language"] = transcription.SpeechLanguage;
            }

            if (!string.IsNullOrWhiteSpace(transcription.Prompt))
            {
                node["prompt"] = transcription.Prompt;
            }

            SetIfMissing(input, "transcription", node);
        }

        if (extra?.NoiseReduction is { Length: > 0 } noise)
        {
            SetIfMissing(input, "noise_reduction", string.Equals(noise, "none", StringComparison.OrdinalIgnoreCase)
                ? null
                : new JsonObject { ["type"] = noise.ToLowerInvariant() });
        }

        if (TurnDetection(extra?.TurnDetection, options.VoiceActivityDetection, out var turn))
        {
            SetIfMissing(input, "turn_detection", turn);
        }

        if (options.OutputAudioFormat is { } outputFormat)
        {
            SetIfMissing(output, "format", Format(outputFormat));
        }

        if (!string.IsNullOrWhiteSpace(options.Voice))
        {
            SetIfMissing(output, "voice", options.Voice);
        }

        if (input.Count > 0)
        {
            audio["input"] = input;
        }

        if (output.Count > 0)
        {
            audio["output"] = output;
        }

        if (audio.Count > 0)
        {
            session["audio"] = audio;
        }

        return session;
    }

    // ---------------------------------------------------------------- direct browser connection

    /// <summary>
    /// Session configuration for setup outside the WebSocket (ephemeral token, SDP exchange): the same <c>session</c> object as in
    /// <c>session.update</c> plus the model, which always comes from the Ziarno route, even when a raw object from code gives another one.
    /// </summary>
    public static JsonObject SessionWithModel(RealtimeSessionOptions options, string model)
    {
        var session = Session(options);
        session["model"] = model;
        return session;
    }

    /// <summary>
    /// <c>POST /v1/realtime/client_secrets</c>: <c>{"expires_after":{"anchor":"created_at","seconds":…},"session":{…}}</c>
    /// (checked in November 2026 with gpt-realtime-2.1-mini: the provider echoes the whole session including the tools).
    /// </summary>
    public static JsonObject ClientSecretRequest(RealtimeSessionOptions options, string model, TimeSpan lifetime) => new()
    {
        ["expires_after"] = new JsonObject
        {
            ["anchor"] = "created_at",
            ["seconds"] = (int)Math.Clamp(Math.Round(lifetime.TotalSeconds), 10, 7200),
        },
        ["session"] = SessionWithModel(options, model),
    };

    /// <summary>
    /// <c>client_secrets</c> response: the token in <c>value</c> and <c>expires_at</c> (Unix seconds) at the top level (GA); the older
    /// <c>client_secret.value</c> form is recognized too. Returns null when there is no token.
    /// </summary>
    public static (string Value, DateTimeOffset? ExpiresAt)? ClientSecret(JsonElement root)
    {
        var holder = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("value", out _) ? root
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("client_secret", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested
            : default;
        if (Str(holder, "value") is not { Length: > 0 } value)
        {
            return null;
        }

        DateTimeOffset? expires = holder.TryGetProperty("expires_at", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var unix) && unix > 0
            ? DateTimeOffset.FromUnixTimeSeconds(unix)
            : null;
        return (value, expires);
    }

    /// <summary>
    /// Call identifier from the <c>Location</c> header of the <c>POST /v1/realtime/calls</c> response
    /// (<c>/v1/realtime/calls/rtc_…</c>, Azure: <c>/openai/v1/realtime/calls/…</c>): the last segment, safe characters only
    /// (it later becomes part of the side channel and hangup addresses).
    /// </summary>
    public static string? CallIdFromLocation(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            return null;
        }

        var path = location.Split('?', 2)[0].TrimEnd('/');
        var marker = path.LastIndexOf("/realtime/calls/", StringComparison.Ordinal);
        if (marker < 0)
        {
            return null;
        }

        var id = path[(marker + "/realtime/calls/".Length)..];
        return IsCallId(id) ? id : null;
    }

    /// <summary>
    /// <c>session.update</c> of the side channel without the voice: the voice was set when the call was created (the same one from the
    /// configuration), and the provider rejects a voice change once the model has spoken; the browser may have started the conversation
    /// before the server attached.
    /// </summary>
    public static JsonObject WithoutVoice(JsonObject update)
    {
        if (update["session"]?["audio"] is JsonObject audio && audio["output"] is JsonObject output)
        {
            output.Remove("voice");
            if (output.Count == 0)
            {
                audio.Remove("output");
            }

            if (audio.Count == 0)
            {
                ((JsonObject)update["session"]!).Remove("audio");
            }
        }

        return update;
    }

    /// <summary>Call identifier: 1–160 characters, ASCII letters, digits, "_" and "-" (OpenAI: <c>rtc_…</c>).</summary>
    public static bool IsCallId(string? id) =>
        id is { Length: > 0 and <= 160 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    /// <summary>
    /// End-of-utterance detection: <c>none</c> or VAD disabled → <c>null</c> (push-to-talk); <c>server_vad</c> with a threshold and a
    /// silence duration; <c>semantic_vad</c> with eagerness. Returns false when nothing is set (provider default: server_vad).
    /// </summary>
    internal static bool TurnDetection(RealtimeTurnDetectionOptions? turn, VoiceActivityDetectionOptions? vad, out JsonNode? node)
    {
        node = null;
        if (turn is null && vad is null)
        {
            return false;
        }

        var type = turn?.Type?.Trim().ToLowerInvariant();
        if (type == "none" || vad is { Enabled: false })
        {
            return true;
        }

        type ??= "server_vad";
        var detection = new JsonObject { ["type"] = type };
        if (type == "server_vad")
        {
            if (turn?.Threshold is { } threshold)
            {
                detection["threshold"] = threshold;
            }

            if (turn?.PrefixPaddingMs is { } prefix)
            {
                detection["prefix_padding_ms"] = prefix;
            }

            if (turn?.SilenceMs is { } silence)
            {
                detection["silence_duration_ms"] = silence;
            }
        }
        else if (turn?.Eagerness is { Length: > 0 } eagerness)
        {
            detection["eagerness"] = eagerness.ToLowerInvariant();
        }

        if (turn?.CreateResponse is { } create)
        {
            detection["create_response"] = create;
        }

        if ((turn?.Interrupt ?? vad?.AllowInterruption) is { } interrupt)
        {
            detection["interrupt_response"] = interrupt;
        }

        node = detection;
        return true;
    }

    /// <summary>Provider events for a client message (an item with several function results → several events).</summary>
    public static List<JsonObject> ClientEvents(RealtimeClientMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var events = message switch
        {
            SessionUpdateRealtimeClientMessage update => [SessionUpdate(update.Options)],
            InputAudioBufferAppendRealtimeClientMessage append =>
                [new JsonObject { ["type"] = "input_audio_buffer.append", ["audio"] = Convert.ToBase64String(append.Content.Data.Span) }],
            InputAudioBufferCommitRealtimeClientMessage => [new JsonObject { ["type"] = "input_audio_buffer.commit" }],
            ClearInputAudioBufferRealtimeClientMessage => [new JsonObject { ["type"] = "input_audio_buffer.clear" }],
            CancelResponseRealtimeClientMessage cancel => [Cancel(cancel)],
            TruncateConversationItemRealtimeClientMessage truncate =>
            [
                new JsonObject
                {
                    ["type"] = "conversation.item.truncate",
                    ["item_id"] = truncate.ItemId,
                    ["content_index"] = truncate.ContentIndex,
                    ["audio_end_ms"] = Math.Max(truncate.AudioEndMs, 0),
                },
            ],
            CreateConversationItemRealtimeClientMessage create =>
                Items(create.Item).Select(item => new JsonObject { ["type"] = "conversation.item.create", ["item"] = item }).ToList(),
            CreateResponseRealtimeClientMessage response => [CreateResponse(response)],
            _ when Raw(message.RawRepresentation) is { } raw => [raw],
            _ => throw new NotSupportedException(
                $"Ziarno.OpenAI realtime: message {message.GetType().Name} is not supported; send a raw event in RawRepresentation (JsonObject)."),
        };

        if (message.MessageId is { Length: > 0 } id && events.Count == 1)
        {
            events[0]["event_id"] = id;
        }

        return events;
    }

    private static JsonObject Cancel(CancelResponseRealtimeClientMessage cancel)
    {
        var node = new JsonObject { ["type"] = "response.cancel" };
        if (cancel.ResponseId is { Length: > 0 } id)
        {
            node["response_id"] = id;
        }

        return node;
    }

    private static JsonObject CreateResponse(CreateResponseRealtimeClientMessage message)
    {
        var node = new JsonObject { ["type"] = "response.create" };
        var response = new JsonObject();
        if (!string.IsNullOrWhiteSpace(message.Instructions))
        {
            response["instructions"] = message.Instructions;
        }

        if (message.OutputModalities is { Count: > 0 } modalities)
        {
            var list = new JsonArray();
            foreach (var modality in modalities)
            {
                list.AddNode(JsonValue.Create(modality.ToLowerInvariant()));
            }

            response["output_modalities"] = list;
        }

        if (message.MaxOutputTokens is { } max)
        {
            response["max_output_tokens"] = max;
        }

        if (message.Tools is { Count: > 0 } tools)
        {
            response["tools"] = Tools(tools);
        }

        if (ToolChoice(message.ToolMode) is { } choice)
        {
            response["tool_choice"] = choice;
        }

        var output = new JsonObject();
        if (!string.IsNullOrWhiteSpace(message.OutputVoice))
        {
            output["voice"] = message.OutputVoice;
        }

        if (message.OutputAudioOptions is { } format)
        {
            output["format"] = Format(format);
        }

        if (output.Count > 0)
        {
            response["audio"] = new JsonObject { ["output"] = output };
        }

        if (message.ExcludeFromConversation == true)
        {
            // A response outside the conversation (e.g. a background summary) does not enter the session history.
            response["conversation"] = "none";
        }

        if (message.Items is { Count: > 0 } items)
        {
            var input = new JsonArray();
            foreach (var item in items.SelectMany(Items))
            {
                input.AddNode(item);
            }

            response["input"] = input;
        }

        if (response.Count > 0)
        {
            node["response"] = response;
        }

        return node;
    }

    /// <summary>
    /// Conversation item → provider items: function results (<c>function_call_output</c>) and calls separately, the remaining content as
    /// one message (text, audio, image).
    /// </summary>
    public static List<JsonObject> Items(RealtimeConversationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var result = new List<JsonObject>();
        var role = item.Role ?? ChatRole.User;
        var parts = new JsonArray();
        foreach (var content in item.Contents)
        {
            switch (content)
            {
                case FunctionResultContent output:
                    result.Add(new JsonObject
                    {
                        ["type"] = "function_call_output",
                        ["call_id"] = output.CallId,
                        ["output"] = ZiarnoJson.ToolResultToString(output.Result),
                    });
                    break;
                case FunctionCallContent call:
                    result.Add(new JsonObject
                    {
                        ["type"] = "function_call",
                        ["call_id"] = call.CallId,
                        ["name"] = call.Name,
                        ["arguments"] = ZiarnoJson.SerializeArguments(call.Arguments),
                    });
                    break;
                case TextContent text:
                    parts.AddNode(new JsonObject
                    {
                        ["type"] = role == ChatRole.Assistant ? "output_text" : "input_text",
                        ["text"] = text.Text,
                    });
                    break;
                case DataContent data when data.HasTopLevelMediaType("audio"):
                    parts.AddNode(new JsonObject { ["type"] = "input_audio", ["audio"] = Convert.ToBase64String(data.Data.Span) });
                    break;
                case DataContent data when data.HasTopLevelMediaType("image"):
                    parts.AddNode(new JsonObject { ["type"] = "input_image", ["image_url"] = data.Uri });
                    break;
                default:
                    throw new NotSupportedException($"Ziarno.OpenAI realtime: content {content.GetType().Name} in a conversation item is not supported.");
            }
        }

        if (parts.Count > 0)
        {
            result.Insert(0, new JsonObject
            {
                ["type"] = "message",
                ["role"] = role == ChatRole.Assistant ? "assistant" : role == ChatRole.System ? "system" : "user",
                ["content"] = parts,
            });
        }

        if (item.Id is { Length: > 0 } id && result.Count > 0)
        {
            result[0]["id"] = id;
        }

        return result;
    }

    /// <summary>Flat tool definitions (<c>{type:"function", name, description, parameters}</c>), as in the Responses API.</summary>
    public static JsonArray Tools(IEnumerable<AITool> tools)
    {
        var list = new JsonArray();
        foreach (var tool in tools)
        {
            if (tool is not AIFunctionDeclaration function)
            {
                throw new NotSupportedException($"Ziarno.OpenAI realtime: a tool of type {tool.GetType().Name} is not supported (functions only).");
            }

            var schema = function.JsonSchema.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(function.JsonSchema.GetRawText()) ?? new JsonObject()
                : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            var node = new JsonObject { ["type"] = "function", ["name"] = function.Name, ["parameters"] = schema };
            if (!string.IsNullOrWhiteSpace(function.Description))
            {
                node["description"] = function.Description;
            }

            list.AddNode(node);
        }

        return list;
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

    /// <summary>Audio format: <c>audio/pcm</c> with a sample rate (Realtime GA accepts 24 kHz), G.711 without a sample rate.</summary>
    internal static JsonObject Format(RealtimeAudioFormat format)
    {
        var type = format.MediaType.ToLowerInvariant() switch
        {
            "audio/pcm" or "audio/l16" or "pcm16" => "audio/pcm",
            "audio/pcmu" or "audio/g711-ulaw" or "g711_ulaw" => "audio/pcmu",
            "audio/pcma" or "audio/g711-alaw" or "g711_alaw" => "audio/pcma",
            var other => other,
        };
        var node = new JsonObject { ["type"] = type };
        if (type == "audio/pcm")
        {
            node["rate"] = format.SampleRate > 0 ? format.SampleRate : DefaultSampleRate;
        }

        return node;
    }

    private static JsonObject? Raw(object? raw) => raw switch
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

    // ---------------------------------------------------------------- provider → client

    /// <summary>
    /// Provider event → MEAI message. The raw event is always in <see cref="RealtimeServerMessage.RawRepresentation"/>
    /// (a <see cref="JsonElement"/> independent of the document). Events without an MEAI counterpart use the types from
    /// <see cref="ZiarnoRealtimeMessageTypes"/> or the event name.
    /// </summary>
    public static RealtimeServerMessage ServerMessage(JsonElement root)
    {
        var raw = root.Clone();
        var type = Str(raw, "type") ?? "";
        RealtimeServerMessage message = type switch
        {
            "response.output_audio.delta" or "response.audio.delta" => Audio(raw, RealtimeServerMessageType.OutputAudioDelta, audio: Str(raw, "delta")),
            "response.output_audio.done" or "response.audio.done" => Audio(raw, RealtimeServerMessageType.OutputAudioDone),
            "response.output_audio_transcript.delta" or "response.audio_transcript.delta" =>
                Audio(raw, RealtimeServerMessageType.OutputAudioTranscriptionDelta, text: Str(raw, "delta")),
            "response.output_audio_transcript.done" or "response.audio_transcript.done" =>
                Audio(raw, RealtimeServerMessageType.OutputAudioTranscriptionDone, text: Str(raw, "transcript")),
            "response.output_text.delta" or "response.text.delta" => Audio(raw, RealtimeServerMessageType.OutputTextDelta, text: Str(raw, "delta")),
            "response.output_text.done" or "response.text.done" => Audio(raw, RealtimeServerMessageType.OutputTextDone, text: Str(raw, "text")),
            "conversation.item.input_audio_transcription.delta" => Transcription(raw, RealtimeServerMessageType.InputAudioTranscriptionDelta, "delta"),
            "conversation.item.input_audio_transcription.completed" => Transcription(raw, RealtimeServerMessageType.InputAudioTranscriptionCompleted, "transcript"),
            "conversation.item.input_audio_transcription.failed" => Transcription(raw, RealtimeServerMessageType.InputAudioTranscriptionFailed, null),
            "response.created" => Response(raw, RealtimeServerMessageType.ResponseCreated),
            "response.done" => Response(raw, RealtimeServerMessageType.ResponseDone),
            "response.output_item.added" => OutputItem(raw, RealtimeServerMessageType.ResponseOutputItemAdded),
            "response.output_item.done" => OutputItem(raw, RealtimeServerMessageType.ResponseOutputItemDone),
            "conversation.item.added" or "conversation.item.created" => OutputItem(raw, RealtimeServerMessageType.ConversationItemAdded),
            "conversation.item.done" => OutputItem(raw, RealtimeServerMessageType.ConversationItemDone),
            "error" => Error(raw),
            "input_audio_buffer.speech_started" => new SpeechActivityRealtimeServerMessage(ZiarnoRealtimeMessageTypes.SpeechStarted)
            {
                ItemId = Str(raw, "item_id"),
                AudioMs = Int(raw, "audio_start_ms"),
            },
            "input_audio_buffer.speech_stopped" => new SpeechActivityRealtimeServerMessage(ZiarnoRealtimeMessageTypes.SpeechStopped)
            {
                ItemId = Str(raw, "item_id"),
                AudioMs = Int(raw, "audio_end_ms"),
            },
            "input_audio_buffer.committed" => new SpeechActivityRealtimeServerMessage(ZiarnoRealtimeMessageTypes.InputAudioCommitted)
            {
                ItemId = Str(raw, "item_id"),
            },
            "session.created" => new RealtimeServerMessage { Type = ZiarnoRealtimeMessageTypes.SessionCreated },
            "session.updated" => new RealtimeServerMessage { Type = ZiarnoRealtimeMessageTypes.SessionUpdated },
            "rate_limits.updated" => new RealtimeServerMessage { Type = ZiarnoRealtimeMessageTypes.RateLimitsUpdated },
            _ => new RealtimeServerMessage { Type = new RealtimeServerMessageType(type.Length == 0 ? "unknown" : type) },
        };

        message.MessageId ??= Str(raw, "event_id");
        message.RawRepresentation = raw;
        return message;
    }

    private static OutputTextAudioRealtimeServerMessage Audio(JsonElement raw, RealtimeServerMessageType type, string? text = null, string? audio = null) =>
        new(type)
        {
            ResponseId = Str(raw, "response_id"),
            ItemId = Str(raw, "item_id"),
            OutputIndex = Int(raw, "output_index"),
            ContentIndex = Int(raw, "content_index"),
            Text = text,
            Audio = audio,
        };

    private static InputAudioTranscriptionRealtimeServerMessage Transcription(JsonElement raw, RealtimeServerMessageType type, string? textField)
    {
        var message = new InputAudioTranscriptionRealtimeServerMessage(type)
        {
            ItemId = Str(raw, "item_id"),
            ContentIndex = Int(raw, "content_index"),
            Transcription = textField is null ? null : Str(raw, textField),
        };
        if (raw.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            message.Usage = TranscriptionUsage(usage);
        }

        if (raw.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            message.Error = ErrorContent(error);
        }

        return message;
    }

    private static ResponseCreatedRealtimeServerMessage Response(JsonElement raw, RealtimeServerMessageType type)
    {
        var message = new ResponseCreatedRealtimeServerMessage(type);
        if (!raw.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
        {
            return message;
        }

        message.ResponseId = Str(response, "id");
        message.Status = Str(response, "status");
        message.MaxOutputTokens = response.TryGetProperty("max_output_tokens", out var max) && max.ValueKind == JsonValueKind.Number ? max.GetInt32() : null;
        if (response.TryGetProperty("output_modalities", out var modalities) && modalities.ValueKind == JsonValueKind.Array)
        {
            message.OutputModalities = [.. modalities.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.String).Select(m => m.GetString()!)];
        }

        if (response.TryGetProperty("audio", out var audio) && audio.ValueKind == JsonValueKind.Object
            && audio.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object)
        {
            message.OutputVoice = Str(output, "voice");
        }

        if (response.TryGetProperty("output", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            message.Items = [.. items.EnumerateArray().Select(Item)];
        }

        if (response.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            message.Usage = Usage(usage);
        }

        if (response.TryGetProperty("status_details", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            if (details.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                message.Error = ErrorContent(error);
            }

            if (Str(details, "reason") is { } reason)
            {
                // Reason for an interrupted or incomplete response (turn_detected, client_cancelled, max_output_tokens, content_filter).
                message.AdditionalProperties ??= [];
                message.AdditionalProperties["status_reason"] = reason;
            }
        }

        return message;
    }

    private static ResponseOutputItemRealtimeServerMessage OutputItem(JsonElement raw, RealtimeServerMessageType type) => new(type)
    {
        ResponseId = Str(raw, "response_id"),
        OutputIndex = Int(raw, "output_index"),
        Item = raw.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object ? Item(item) : null,
    };

    /// <summary>Provider item → MEAI conversation item: a function call becomes <see cref="FunctionCallContent"/> (MEAI tool loop).</summary>
    internal static RealtimeConversationItem Item(JsonElement item)
    {
        var contents = new List<AIContent>();
        ChatRole? role = null;
        switch (Str(item, "type"))
        {
            case "function_call":
                role = ChatRole.Assistant;
                contents.Add(ResponsesParser.FunctionCall(item));   // the tool loop returns unreadable arguments to the model as an error
                break;
            case "function_call_output":
                role = ChatRole.Tool;
                contents.Add(new FunctionResultContent(Str(item, "call_id") ?? "", Str(item, "output")));
                break;
            default:
                role = Str(item, "role") switch
                {
                    "assistant" => ChatRole.Assistant,
                    "system" => ChatRole.System,
                    "user" => ChatRole.User,
                    _ => null,
                };
                if (item.TryGetProperty("content", out var parts) && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        // Audio in an item carries only the transcript (the audio itself arrived in delta events).
                        if ((Str(part, "text") ?? Str(part, "transcript")) is { } text)
                        {
                            contents.Add(new TextContent(text) { RawRepresentation = part.Clone() });
                        }
                    }
                }

                break;
        }

        return new RealtimeConversationItem(contents, Str(item, "id"), role) { RawRepresentation = item.Clone() };
    }

    private static ErrorRealtimeServerMessage Error(JsonElement raw)
    {
        var message = new ErrorRealtimeServerMessage();
        if (raw.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            message.Error = ErrorContent(error);
            message.OriginatingMessageId = Str(error, "event_id");
        }

        return message;
    }

    private static ErrorContent ErrorContent(JsonElement error) =>
        new(Str(error, "message") ?? "provider error")
        {
            ErrorCode = Str(error, "code") ?? Str(error, "type"),
            Details = Str(error, "param"),
            RawRepresentation = error.Clone(),
        };

    /// <summary>
    /// Response usage: input and output broken down into text, audio, images and cache (<c>input_token_details</c>,
    /// <c>output_token_details</c>), reasoning from <c>reasoning_tokens</c>.
    /// </summary>
    public static UsageDetails Usage(JsonElement usage)
    {
        var result = new UsageDetails
        {
            InputTokenCount = Long(usage, "input_tokens"),
            OutputTokenCount = Long(usage, "output_tokens"),
            TotalTokenCount = Long(usage, "total_tokens"),
        };
        if (usage.TryGetProperty("input_token_details", out var input) && input.ValueKind == JsonValueKind.Object)
        {
            result.InputTextTokenCount = Long(input, "text_tokens");
            result.InputAudioTokenCount = Long(input, "audio_tokens");
            result.CachedInputTokenCount = Long(input, "cached_tokens");
            AddCount(result, ZiarnoKeys.ImageInputTokens, Long(input, "image_tokens"));
            if (input.TryGetProperty("cached_tokens_details", out var cached) && cached.ValueKind == JsonValueKind.Object)
            {
                AddCount(result, ZiarnoKeys.CachedAudioInputTokens, Long(cached, "audio_tokens"));
                AddCount(result, ZiarnoKeys.CachedImageInputTokens, Long(cached, "image_tokens"));
            }
        }

        if (usage.TryGetProperty("output_token_details", out var output) && output.ValueKind == JsonValueKind.Object)
        {
            result.OutputTextTokenCount = Long(output, "text_tokens");
            result.OutputAudioTokenCount = Long(output, "audio_tokens");
            result.ReasoningTokenCount = Long(output, "reasoning_tokens");
        }

        return result;
    }

    /// <summary>
    /// Input transcription usage: tokens (<c>{"type":"tokens", input_token_details{text_tokens, audio_tokens}, …}</c>,
    /// e.g. gpt-4o-transcribe) or time (<c>{"type":"duration","seconds":…}</c>, e.g. gpt-live-transcribe, whisper-1).
    /// </summary>
    public static UsageDetails TranscriptionUsage(JsonElement usage)
    {
        if (usage.TryGetProperty("seconds", out var seconds) && seconds.ValueKind == JsonValueKind.Number)
        {
            var details = new UsageDetails();
            AddCount(details, ZiarnoKeys.AudioDurationMs, (long)Math.Round(seconds.GetDouble() * 1000, MidpointRounding.AwayFromZero));
            return details;
        }

        var result = new UsageDetails
        {
            InputTokenCount = Long(usage, "input_tokens"),
            OutputTokenCount = Long(usage, "output_tokens"),
            TotalTokenCount = Long(usage, "total_tokens"),
        };
        if (usage.TryGetProperty("input_token_details", out var input) && input.ValueKind == JsonValueKind.Object)
        {
            result.InputTextTokenCount = Long(input, "text_tokens");
            result.InputAudioTokenCount = Long(input, "audio_tokens");
        }

        return result;
    }

    private static void AddCount(UsageDetails usage, string key, long? value)
    {
        if (value is > 0)
        {
            usage.AdditionalCounts ??= [];
            usage.AdditionalCounts[key] = value.Value;
        }
    }

    internal static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
            ? number
            : null;

    private static long? Long(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var number)
            ? number
            : null;

    /// <summary>Culture-invariant text for the log (numbers with a decimal point).</summary>
    internal static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

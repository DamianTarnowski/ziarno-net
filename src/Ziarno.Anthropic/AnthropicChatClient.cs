using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ziarno.Providers;
using Ziarno.Pipeline;

namespace Ziarno.Anthropic;

/// <summary>
/// <see cref="IChatClient"/> for Claude (Messages API). It continues a long turn with a server tool (<c>pause_turn</c>) on its own:
/// it sends the assistant content back unchanged and joins the segments into one response. The <c>fallbacks</c> and <c>speed</c> parameters
/// go only to models that support them (<see cref="AnthropicModels"/>); requesting fast mode on a model without it logs one warning per
/// model and omits the <c>speed</c> field. If the API still rejects <c>fallbacks</c> or <c>speed</c> (an account without the feature), the
/// client retries once without the parameter and remembers the rejection for that model. This is a safety net, not the primary mechanism.
/// </summary>
internal sealed partial class AnthropicChatClient(
    AnthropicSettings settings, IHttpClientFactory httpClientFactory, ILogger? logger = null, TimeProvider? time = null) : IChatClient
{
    private readonly ChatClientMetadata _metadata = new("anthropic", settings.BaseUri);
    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, byte> _fallbackRejectedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _speedRejectedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _speedWarnedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _optionsWarned = new(StringComparer.OrdinalIgnoreCase);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): {Omitted} set by the application are not sent, because the Claude API refuses or does not have them.")]
    private static partial void LogOptionsOmitted(ILogger logger, string provider, string model, string omitted);

    private readonly ConcurrentDictionary<string, byte> _strictLimitWarned = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _bindingWarned = new(StringComparer.Ordinal);

    // Strict grammar weight budget with which a request succeeded after a rejection, per model and tool set fingerprint.
    private readonly ConcurrentDictionary<string, int> _grammarBudgets = new(StringComparer.Ordinal);

    // Warnings about a changed conversation prefix with thinking blocks are remembered up to this number of changes/blocks.
    private const int MaxBindingWarnings = 1024;

    // Warnings about the strict tool limit are remembered up to this number of tool sets, so dynamic catalogs do not fill up memory.
    private const int MaxStrictLimitWarnings = 256;

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? throw new InvalidOperationException($"{settings.ProviderName}: ChatOptions.ModelId is missing.");
        var progress = ProviderUsageProgress.BeginInvocation(settings.ProviderName, model);
        var (body, binding) = BuildBody(messages, options, model, stream: false);
        var segments = new List<AnthropicSegment>();
        JsonArray? paused = null;
        var acceptedViaLiteLlm = false;
        while (true)
        {
            var received = await SendAsync(body, binding, model, stream: false, progress, acceptedViaLiteLlm, cancellationToken).ConfigureAwait(false);
            using var response = received.Response;
            binding.Diagnosis = AnthropicThinkingBinding.Diagnosis(response.Headers) ?? binding.Diagnosis;
            var liteLlm = AnthropicLiteLlm.Enabled(settings.LiteLlmErrors, response);
            acceptedViaLiteLlm |= liteLlm;
            var segment = await ReadMessageAsync(response, received.Progress, liteLlm, model, cancellationToken).ConfigureAwait(false);
            Report(received.Progress, segment, completed: true);
            segments.Add(segment);
            if (!Continue(segments, body, ref paused))
            {
                break;
            }
        }

        var result = BuildResponse(segments, settings.ProviderName, model);
        Bind(result, segments, body, binding, model);
        progress?.Return();
        return result;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? throw new InvalidOperationException($"{settings.ProviderName}: ChatOptions.ModelId is missing.");
        var progress = ProviderUsageProgress.BeginInvocation(settings.ProviderName, model);
        var (body, binding) = BuildBody(messages, options, model, stream: true);
        var segments = new List<AnthropicSegment>();
        string? messageId = null;
        JsonArray? paused = null;
        var acceptedViaLiteLlm = false;
        while (true)
        {
            var received = await SendAsync(body, binding, model, stream: true, progress, acceptedViaLiteLlm, cancellationToken).ConfigureAwait(false);
            using var response = received.Response;
            binding.Diagnosis = AnthropicThinkingBinding.Diagnosis(response.Headers) ?? binding.Diagnosis;
            var liteLlm = AnthropicLiteLlm.Enabled(settings.LiteLlmErrors, response);
            acceptedViaLiteLlm |= liteLlm;
            if (string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                // A gateway answered a streaming request with plain JSON (an error or a whole message), which the SSE reader would skip.
                var whole = await ReadMessageAsync(response, received.Progress, liteLlm, model, cancellationToken).ConfigureAwait(false);
                Report(received.Progress, whole, completed: true);
                segments.Add(whole);
                messageId ??= whole.Id;
                foreach (var content in whole.Blocks.Select(AnthropicParser.Content))
                {
                    if (content is not (null or FunctionCallContent))
                    {
                        yield return new ChatResponseUpdate(ChatRole.Assistant, [content]) { ResponseId = whole.Id, MessageId = messageId, ModelId = whole.Model };
                    }
                }

                if (!Continue(segments, body, ref paused))
                {
                    break;
                }

                continue;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            AnthropicStreamState? state = null;
            state = new AnthropicStreamState(settings.ProviderName, model,
                () => messageId ??= state!.Segment.Id ?? "msg-" + Guid.NewGuid().ToString("N"), liteLlm);
            await using var events = StreamReaders.ReadServerSentEventsAsync(
                stream, settings.StreamIdleTimeout, settings.ProviderName, model, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                IReadOnlyList<ChatResponseUpdate> deltas;
                try
                {
                    if (!await events.MoveNextAsync().ConfigureAwait(false))
                    {
                        if (!state.Completed)
                            throw new LlmException(LlmErrorKind.Unavailable, $"{settings.ProviderName} ({model}): the stream ended before the response was complete.",
                                settings.ProviderName, model);
                        break;
                    }
                    deltas = ProviderHttp.ParseStreamEvent(events.Current, settings.ProviderName, model, state.Apply);
                }
                catch (LlmException e)
                {
                    if (state.ErrorReceived)
                    {
                        SettleFailure(e, received.Progress, state.RefusedAtStart, state.Segment);
                    }

                    if (liteLlm && e.ChatRecovery != ChatRecoveryMode.Stop) throw e.WithoutRecovery();
                    throw;
                }
                Report(received.Progress, state.Segment, completed: false);
                foreach (var delta in deltas)
                {
                    // Calls wait until the whole turn, with its continuations, is accepted; they come from the assembled response below.
                    if (!delta.Contents.Any(c => c is FunctionCallContent))
                    {
                        yield return delta;
                    }
                }

                // message_stop ends the response; silence or a broken connection after it would lose the usage and the turn record, which are created below.
                if (state.Completed)
                {
                    break;
                }
            }

            Report(received.Progress, state.Segment, completed: true);
            segments.Add(state.Segment);
            if (!Continue(segments, body, ref paused))
            {
                break;
            }
        }

        var final = BuildResponse(segments, settings.ProviderName, model);
        Bind(final, segments, body, binding, model);
        progress?.Return();
        foreach (var call in final.Messages[0].Contents.OfType<FunctionCallContent>())
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [call])
            {
                ResponseId = final.ResponseId,
                MessageId = messageId ??= final.ResponseId,
                ModelId = final.ModelId,
            };
        }

        var update = new ChatResponseUpdate(ChatRole.Assistant, final.Usage is { } usage ? [new UsageContent(usage)] : [])
        {
            ResponseId = final.ResponseId,
            MessageId = messageId ??= final.ResponseId,
            ModelId = final.ModelId,
            FinishReason = final.FinishReason,
            AdditionalProperties = final.Messages[0].AdditionalProperties,
        };
        yield return update;
    }

    /// <summary>A whole message from a 200 response; a gateway may put an error object there, and read as a message it would be an empty success.</summary>
    private async Task<AnthropicSegment> ReadMessageAsync(
        HttpResponseMessage response, ProviderUsageProgress.Request? progress, bool liteLlm, string model, CancellationToken cancellationToken)
    {
        var refused = false;
        AnthropicSegment? rejected = null;
        try
        {
            var payload = await ProviderHttp.ReadStringAsync(response, settings.RequestTimeout, settings.ProviderName, model, cancellationToken)
                .ConfigureAwait(false);
            return ProviderHttp.ParseJson(payload, settings.ProviderName, model, root =>
            {
                refused = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object;
                if (refused)
                    throw AnthropicSegment.Charged((liteLlm ? AnthropicLiteLlm.Map(null, response.Headers, payload, settings.ProviderName, model) : null)
                        ?? AnthropicErrors.FromResponseError(liteLlm ? default : error, settings.ProviderName, model), root, out rejected);
                return AnthropicSegment.FromMessage(root, settings.ProviderName, model, out rejected);
            });
        }
        catch (LlmException e)
        {
            SettleFailure(e, progress, refused && !liteLlm, rejected);

            if (liteLlm && e.ChatRecovery != ChatRecoveryMode.Stop)
            {
                throw e.WithoutRecovery();
            }

            throw;
        }
    }

    private static void SettleFailure(LlmException e, ProviderUsageProgress.Request? progress, bool refused, AnthropicSegment? rejected)
    {
        // This request is settled from the progress; usage left on the error as well would be charged next to the estimate of the same request.
        if (progress is not null && BilledUsage.TakeAll(e) is { Answered: true } answer)
        {
            if (rejected?.FallbackAttempts is not null)
            {
                Report(progress, rejected, completed: true);
            }
            else if (answer.Billed is { } billed)
            {
                progress.Update(billed, null, completed: true);
            }
            else if (refused)
            {
                progress.Reject();   // an error instead of an answer, and no usage: nothing was generated
            }

            BilledUsage.Attach(e, null);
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

    /// <summary>
    /// After <c>pause_turn</c>, sends back the assistant content so far and asks for the rest. The content is one message built from all segments
    /// each time, because a server-side fallback in the last one also decides about the blocks of the earlier ones.
    /// </summary>
    private bool Continue(List<AnthropicSegment> segments, JsonObject body, ref JsonArray? paused)
    {
        if (segments[^1].StopReason != "pause_turn" || segments.Count > settings.MaxPauseContinuations)
        {
            return false;
        }

        if (paused is null)
        {
            paused = [];
            ((JsonArray)body["messages"]!).AddNode(new JsonObject { ["role"] = "assistant", ["content"] = paused });
        }

        paused.Clear();
        foreach (var block in AnthropicParser.ReplayBlocks([.. segments.SelectMany(s => s.Blocks)]))
        {
            paused.AddNode(block?.DeepClone());
        }

        return true;
    }

    internal static ChatResponse BuildResponse(List<AnthropicSegment> segments, string provider, string model)
    {
        var allBlocks = segments.SelectMany(s => s.Blocks).ToList();
        var last = segments[^1];
        var turnBlocks = AnthropicParser.TurnBlocks(allBlocks).ToList();
        var hasCalls = turnBlocks.Any(b => AnthropicParser.Str(b["type"]) == "tool_use");
        AnthropicParser.ThrowIfFailed(last.StopReason, hasCalls, provider, model);

        var contents = new List<AIContent>();
        foreach (var block in turnBlocks)
        {
            if (AnthropicParser.Content(block) is { } content)
            {
                Withhold(content, last.StopReason);
                contents.Add(content);
            }
        }

        var properties = new AdditionalPropertiesDictionary
        {
            [AnthropicRequest.ContentKey] = AnthropicParser.ReplayBlocks(allBlocks).ToJsonString(),
            [AnthropicRequest.ContentProviderKey] = provider,
        };
        static bool IsFastSegment(AnthropicSegment s) => string.Equals(s.Speed, "fast", StringComparison.OrdinalIgnoreCase);
        var anyFast = segments.Any(IsFastSegment);
        var allFast = segments.Count > 0 && segments.All(IsFastSegment);
        if (last.StopReason == "refusal")
        {
            properties[ZiarnoKeys.Refusal] = true;
            if (AnthropicParser.RefusalDetails(last.StopDetails) is { } refusal)
            {
                // Refusal category and explanation, stored the same way as the Azure and Gemini content filter (ContentFilterDetails.From).
                properties[ZiarnoKeys.ContentFilter] = refusal.ToJson();
            }
        }
        if (anyFast)
        {
            properties[ZiarnoKeys.Speed] = "fast";
        }

        var thinking = segments.Any(s => s.ThinkingTokens is not null)
            ? AnthropicParser.SumKnown(segments.Select(s => s.ThinkingTokens))
            : (long?)null;
        var id = segments[0].Id ?? "msg-" + Guid.NewGuid().ToString("N");
        var cacheWrite1h = AnthropicParser.SumRequired(segments.Select(s => s.CacheWrite1h));
        var usage = AnthropicParser.Usage(
            AnthropicParser.SumRequired(segments.Select(s => s.Input)),
            AnthropicParser.SumRequired(segments.Select(s => s.CacheRead)),
            AnthropicParser.SumRequired(segments.Select(s => s.CacheWrite)),
            AnthropicParser.SumRequired(segments.Select(s => s.Output)),
            AnthropicParser.SumKnown(segments.Select(s => (long?)s.KnownInput)),
            AnthropicParser.SumKnown(segments.Select(s => (long?)s.KnownOutput)),
            AnthropicParser.SumKnown(segments.Select(s => (long?)s.KnownWrite)),
            AnthropicParser.SumKnown(segments.Select(s => (long?)s.KnownRead)),
            thinking,
            anyFast,
            cacheWrite1h,
            AnthropicParser.SumKnown(segments.Select(s => (long?)s.KnownWrite1h)));
        // Trace of the thinking block binding check: the segments of one turn replay the same history, so the last non-empty one counts
        // (an empty array in a pause_turn continuation does not lose drops reported by an earlier segment).
        if (segments.LastOrDefault(s => s.InputTransformations is { Count: > 0 })?.InputTransformations is { Count: > 0 } transformations)
        {
            properties[ZiarnoKeys.ThinkingTransformations] = transformations.ToJsonString();
            if (AnthropicThinkingBinding.PrefixDrops(transformations) is > 0 and var dropped)
            {
                (usage.AdditionalCounts ??= [])[ZiarnoKeys.ThinkingDroppedBlocks] = dropped;
            }
        }

        if (thinking is > 0 && AnthropicModels.KeepsEarlierThinking(last.Model ?? model) && AnthropicThinkingBinding.HasThinking(turnBlocks))
        {
            // Hidden thinking comes back as input in the next turns, so the compaction threshold and the budget reservation have to see it.
            properties[ZiarnoKeys.ReasoningTokens] = thinking.Value;
        }

        // About 3 characters of the JSON per token: a search in the recordings takes some 22,000 characters and 8,000 input tokens.
        if (turnBlocks.Where(b => AnthropicParser.Str(b["type"])?.EndsWith("_tool_result", StringComparison.Ordinal) == true)
            .Sum(b => (long)b.ToJsonString().Length) is > 0 and var searched)
        {
            properties[ZiarnoKeys.ServerToolResultTokens] = searched / 3;
        }

        if (anyFast && !allFast)
        {
            var fastSegments = segments.Where(IsFastSegment).ToList();
            var counts = usage.AdditionalCounts ??= [];
            counts["ziarno.internal.fast_mixed"] = 1;
            counts["ziarno.internal.fast_input_tokens"] = AnthropicParser.SumKnown(
            [
                AnthropicParser.SumKnown(fastSegments.Select(s => s.Input)),
                AnthropicParser.SumKnown(fastSegments.Select(s => s.CacheRead)),
                AnthropicParser.SumKnown(fastSegments.Select(s => s.CacheWrite)),
            ]);
            counts["ziarno.internal.fast_cached_tokens"] = AnthropicParser.SumKnown(fastSegments.Select(s => s.CacheRead));
            counts["ziarno.internal.fast_write_tokens"] = AnthropicParser.SumKnown(fastSegments.Select(s => s.CacheWrite));
            counts["ziarno.internal.fast_write_1h_tokens"] = AnthropicParser.SumKnown(fastSegments.Select(s => s.CacheWrite1h));
            counts["ziarno.internal.fast_output_tokens"] = AnthropicParser.SumKnown(fastSegments.Select(s => s.Output));
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents) { MessageId = id, AdditionalProperties = properties })
        {
            ResponseId = id,
            ModelId = last.Model ?? model,
            FinishReason = AnthropicParser.FinishReason(last.StopReason, hasCalls),
            AdditionalProperties = ResponseProperties(anyFast, properties),
            Usage = usage,
        };
    }

    /// <summary>The calls of a refused turn stay in the content, so the stored turn still matches it, but only as information.</summary>
    private static void Withhold(AIContent content, string? stopReason)
    {
        if (stopReason == "refusal" && content is FunctionCallContent call)
        {
            call.InformationalOnly = true;
        }
    }

    private static AdditionalPropertiesDictionary? ResponseProperties(bool anyFast, AdditionalPropertiesDictionary message)
    {
        AdditionalPropertiesDictionary? result = null;
        if (anyFast)
        {
            (result ??= [])[ZiarnoKeys.Speed] = "fast";
        }

        if (message.TryGetValue(ZiarnoKeys.ThinkingTransformations, out var transformations))
        {
            (result ??= [])[ZiarnoKeys.ThinkingTransformations] = transformations;
        }

        return result;
    }

    /// <summary>State of one call for the thinking block binding check.</summary>
    private sealed class BindingCall
    {
        public ThinkingBindingMode Mode { get; init; }

        /// <summary>A model with preserved thinking; only then are the field, header, fingerprint and warnings used.</summary>
        public bool Preserved { get; init; }

        /// <summary>Fingerprint of this request's system prompt and tools (<c>s=…;t=…</c>); after the request is rebuilt, of the new one.</summary>
        public string? Fingerprint { get; set; }

        /// <summary>Recovery state after a strict grammar rejection.</summary>
        public GrammarCall Grammar { get; init; } = null!;

        /// <summary>What changed since the turn with the thinking block (fingerprint in the history); null means nothing, or a history without fingerprints.</summary>
        public string? Change { get; set; }

        /// <summary>A conversation in Recover mode switched to dropping blocks (marker in the history, or a retry after a 400 in this call).</summary>
        public bool Recovered { get; set; }

        /// <summary>This call retried the request after a 400 with blocks dropped (Recover); counted in usage.</summary>
        public bool Retried { get; set; }

        /// <summary>Diagnosis header from the last 200 response (when the API sent it).</summary>
        public string? Diagnosis { get; set; }

        /// <summary>Whether Ziarno itself added the <c>speed</c> field to the current request (not an override from <c>RawRepresentationFactory</c>).</summary>
        public bool ZiarnoFastSpeed { get; set; }
    }

    private (JsonObject Body, BindingCall Binding) BuildBody(IEnumerable<ChatMessage> messages, ChatOptions? options, string model, bool stream)
    {
        var history = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var mode = AnthropicThinkingBinding.Resolve(options, settings.ThinkingPrefixMismatch);
        var preserved = AnthropicModels.HasPreservedThinking(model, settings.PreservedThinkingModels);
        var recovered = preserved && mode == ThinkingBindingMode.Recover && AnthropicThinkingBinding.HasRecoveredMarker(history, settings.ProviderName);
        if (preserved && AnthropicThinkingBinding.IsCompacted(history))
        {
            // Ziarno's summary changed the beginning of the conversation, so the thinking blocks of the kept turns cannot match it: an account
            // that checks this would reject this turn and every later one. With drop_block the API drops only those blocks and keeps newer
            // ones. Error stays an error, because it is a deliberate choice.
            recovered = mode == ThinkingBindingMode.Recover;
            mode = mode is ThinkingBindingMode.Default or ThinkingBindingMode.Observe ? ThinkingBindingMode.DropBlock : mode;
        }

        var speedRejected = _speedRejectedModels.ContainsKey(model);
        var demoted = new List<string>();
        var complexity = new StrictComplexityReport();
        var grammarMode = AnthropicStrictGrammar.Resolve(options, settings.StrictGrammarTooLarge);

        // Strict set reduced earlier after a grammar rejection: first from this conversation's history (a stable request prefix also after
        // a restart and on another instance); the process memory for this tool catalog is used only in a new conversation. A conversation whose
        // earlier turns succeeded with the full set keeps it, because otherwise the request prefix would change. Fail mode always uses the full
        // set.
        var ongoing = history.Any(m => m.Role == ChatRole.Assistant && m.AdditionalProperties?.ContainsKey(AnthropicRequest.ContentProviderKey) == true);
        int? Remembered(string fingerprint) => grammarMode != StrictGrammarMode.Recover ? null
            : AnthropicStrictGrammar.BudgetFromHistory(history, settings.ProviderName, fingerprint)
                ?? (!ongoing && _grammarBudgets.TryGetValue(GrammarKey(model, fingerprint), out var remembered) ? remembered : null);

        var ziarnoFastSpeed = false;
        var body = AnthropicRequest.Build(
            history, options, settings, stream,
            useFallback: settings.RefusalFallback && !_fallbackRejectedModels.ContainsKey(model),
            this,
            allowSpeed: !speedRejected,
            now: _time.GetUtcNow(),
            strictDemoted: demoted,
            strictReport: complexity,
            prefixMismatchBehavior: preserved ? AnthropicThinkingBinding.Behavior(mode, recovered) : null,
            strictWeightBudget: Remembered,
            onZiarnoSpeed: v => ziarnoFastSpeed = v);
        var formatDropped = false;
        if (complexity.WeightBudget == AnthropicStrictGrammar.NoStrictNoFormat)
        {
            // Remembered: this catalog was accepted only without strict tools and without a response schema, so use the same request shape right away.
            formatDropped = AnthropicRequest.DropStrict(body);
        }

        BindingCall? binding = null;

        // Request rebuilt with a grammar weight budget (retry after a rejection). It takes the same path as the first build, so later rounds
        // and turns with a budget from memory or history send byte-for-byte identical tool definitions.
        (JsonObject Body, StrictComplexityReport Report) Rebuild(int budget)
        {
            var report = new StrictComplexityReport();
            var rebuiltZiarnoSpeed = false;
            var rebuilt = AnthropicRequest.Build(
                history, options, settings, stream,
                useFallback: settings.RefusalFallback && !_fallbackRejectedModels.ContainsKey(model),
                this,
                allowSpeed: !_speedRejectedModels.ContainsKey(model),
                now: _time.GetUtcNow(),
                strictReport: report,
                prefixMismatchBehavior: preserved ? AnthropicThinkingBinding.Behavior(mode, binding?.Recovered ?? recovered) : null,
                strictWeightBudget: _ => budget,
                onZiarnoSpeed: v => rebuiltZiarnoSpeed = v);
            if (binding is not null)
            {
                binding.ZiarnoFastSpeed = rebuiltZiarnoSpeed;
            }
            return (rebuilt, report);
        }

        var grammar = new GrammarCall
        {
            Mode = grammarMode, Report = complexity, Rebuild = Rebuild, FormatDropped = formatDropped,
            FirstStrictTools = [.. complexity.StrictTools], FirstFormat = body["output_config"]?["format"] is not null,
        };
        if (preserved)
        {
            // Fingerprint of the request prefix, compared with the fingerprints of the turns that produced thinking blocks; cheap, no network.
            var fingerprint = AnthropicThinkingBinding.Fingerprint(body);
            var change = AnthropicThinkingBinding.DescribeChange(history, settings.ProviderName, fingerprint, out var stored);
            if (change is not null && _bindingWarned.Count < MaxBindingWarnings && _bindingWarned.TryAdd(stored + "|" + fingerprint, 0))
            {
                LogPrefixChanged(_logger, settings.ProviderName, model, change, mode.ToString());
            }

            binding = new BindingCall { Mode = mode, Preserved = true, Fingerprint = fingerprint, Change = change, Recovered = recovered, Grammar = grammar, ZiarnoFastSpeed = ziarnoFastSpeed };
        }
        else
        {
            binding = new BindingCall { Mode = mode, Grammar = grammar, ZiarnoFastSpeed = ziarnoFastSpeed };
        }
        if (complexity.Any && _strictLimitWarned.Count < MaxStrictLimitWarnings
            && _strictLimitWarned.TryAdd(ComplexityKey(model, options, complexity), 0))
        {
            // Once per model, response schema and set of tools without strict.
            LogStrictComplexityLimited(
                _logger, settings.ProviderName, model, settings.StrictLimits(model).Unions, settings.StrictLimits(model).Optional,
                complexity.DemotedFormat is { } format
                    ? $"the response schema ({format.Unions} fields with a union, {format.Optional} optional) is sent as a format instruction instead of structured output"
                    : "the response schema is unchanged",
                complexity.DemotedTools.Count == 0 ? "-" : string.Join(", ", complexity.DemotedTools));
        }

        if (demoted.Count > 0 && _strictLimitWarned.Count < MaxStrictLimitWarnings
            && _strictLimitWarned.TryAdd(model + "|" + string.Join(",", demoted), 0))
        {
            // Once per model and set of tools without strict, not on every call with the same configuration.
            var limit = AnthropicRequest.MaxStrictToolsFor(options ?? new ChatOptions(), settings.StrictLimits(model).Tools);
            LogStrictToolsLimited(_logger, settings.ProviderName, model, limit, demoted.Count, string.Join(", ", demoted));
        }
        string[] missing = options is null ? [] :
        [
            .. options.Temperature is not null && !body.ContainsKey("temperature") ? ["Temperature"] : Array.Empty<string>(),
            .. options.TopP is not null && !body.ContainsKey("top_p") ? ["TopP"] : Array.Empty<string>(),
            .. options.TopK is not null && !body.ContainsKey("top_k") ? ["TopK"] : Array.Empty<string>(),
            .. options.Seed is not null ? ["Seed"] : Array.Empty<string>(),
            .. options.FrequencyPenalty is not null ? ["FrequencyPenalty"] : Array.Empty<string>(),
            .. options.PresencePenalty is not null ? ["PresencePenalty"] : Array.Empty<string>(),
        ];
        if (missing.Length > 0 && _optionsWarned.TryAdd(model, 0))
        {
            LogOptionsOmitted(_logger, settings.ProviderName, model, string.Join(", ", missing));
        }

        if (!speedRejected && !body.ContainsKey("speed") && AnthropicRequest.RequestsFastSpeed(options) && _speedWarnedModels.TryAdd(model, 0))
        {
            LogFastModeUnavailable(_logger, settings.ProviderName, model);
        }

        return (body, binding);
    }

    private static string GrammarKey(string model, string fingerprint) => model + "|" + fingerprint;

    /// <summary>State of one call for recovery after a strict grammar rejection.</summary>
    private sealed class GrammarCall
    {
        public StrictGrammarMode Mode { get; init; }

        /// <summary>Build report of the request being sent: strict set, weight, budget, fingerprint.</summary>
        public required StrictComplexityReport Report { get; set; }

        public required Func<int, (JsonObject Body, StrictComplexityReport Report)> Rebuild { get; init; }

        /// <summary>Requests rejected because of the grammar and retried in this call.</summary>
        public int Retries { get; set; }

        /// <summary>A retry removed the response schema (structured output is sent as a format instruction).</summary>
        public bool FormatDropped { get; set; }

        /// <summary>After the "priority list only" step: weight of the set before it, from which the next step takes half; null means from the rejected set.</summary>
        public int? HalvingBase { get; set; }

        /// <summary>The first response has arrived: <c>pause_turn</c> continuations already carry assistant content, so the request is not rebuilt.</summary>
        public bool Accepted { get; set; }

        /// <summary>API message of the first rejection (for the log warning).</summary>
        public string? FirstError { get; set; }

        /// <summary>Strict tools of the first request and whether it had a response schema, for the error message once retries are exhausted.</summary>
        public required List<string> FirstStrictTools { get; init; }

        public bool FirstFormat { get; init; }
    }

    /// <summary>
    /// Next request after a strict grammar rejection: half the weight of the strict set (or only the priority tools when half does not fit
    /// them, see <see cref="AnthropicStrictGrammar.NextBudget"/>), then half of that, then no strict tools, and when no strict tools are left,
    /// no response schema (a format instruction instead). The request body is replaced in place (the same instance the caller holds).
    /// Returns false when there is nothing left to reduce or the mode is <c>Fail</c>.
    /// </summary>
    private static bool TryShrink(JsonObject body, BindingCall binding)
    {
        var grammar = binding.Grammar;
        if (grammar.Mode != StrictGrammarMode.Recover || grammar.Accepted)
        {
            return false;
        }

        if (grammar.Report.StrictTools.Count > 0 && grammar.Retries < AnthropicStrictGrammar.MaxRetries)
        {
            var halvingBase = grammar.HalvingBase ?? grammar.Report.StrictWeight;
            var (budget, priorityOnly) = AnthropicStrictGrammar.NextBudget(
                grammar.Report.StrictWeight, grammar.Report.PriorityWeight, halvingBase, grammar.Retries + 1);
            grammar.HalvingBase = priorityOnly ? halvingBase : null;
            var (rebuilt, report) = grammar.Rebuild(budget);
            body.Clear();
            foreach (var (key, value) in rebuilt.ToList())
            {
                rebuilt.Remove(key);
                body[key] = value;
            }

            grammar.Report = report;
        }
        else if (grammar.Report.StrictTools.Count == 0 && body["output_config"]?["format"] is not null && AnthropicRequest.DropStrict(body))
        {
            grammar.FormatDropped = true;

            // A catalog with strict candidates of which none was strict (e.g. above the field limits): only the removal of the response schema is
            // remembered. Without tools (response schema only) there is no fingerprint, and every call recovers on its own.
            if (grammar.Report.Fingerprint is not null)
            {
                grammar.Report.WeightBudget ??= 0;
            }
        }
        else
        {
            return false;
        }

        grammar.Retries++;
        if (binding.Preserved)
        {
            // The tool definitions changed, so the fingerprint on the message with a thinking block must describe the request that succeeded.
            // Reasoning blocks from earlier turns were created with a different strict set: on a 400 about blocks the hint says why
            // (the reasoning Recover mode drops them once).
            binding.Fingerprint = AnthropicThinkingBinding.Fingerprint(body);
            binding.Change ??= "the set of strict tools (reduced after a grammar rejection)";
        }

        return true;
    }

    /// <summary>Exception for <c>Fail</c> mode or exhausted retries: API text, names of the strict tools and what to do.</summary>
    private static LlmException GrammarFailure(LlmException error, JsonObject body, BindingCall binding) =>
        new(error.Kind,
            error.Message + " — " + AnthropicStrictGrammar.Hint(binding.Grammar.Mode, binding.Grammar.FirstStrictTools,
                binding.Grammar.FirstFormat, binding.Grammar.Retries, binding.Grammar.Report.StrictTools.Count),
            error.Provider, error.ProviderModel, error.StatusCode, error.ProviderCode, error.RetryAfter, error)
        {
            ProviderMessage = error.ProviderMessage,
            ProviderStatus = error.ProviderStatus,
        };

    private static string ComplexityKey(string model, ChatOptions? options, StrictComplexityReport report) =>
        string.Join("|", model,
            report.DemotedFormat is null ? "" : options?.ResponseFormat is ChatResponseFormatJson { Schema: { } schema } json
                ? json.SchemaName + ":" + schema.GetRawText().GetHashCode(StringComparison.Ordinal).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "format",
            string.Join(",", report.DemotedTools));

    private static void Report(ProviderUsageProgress.Request? request, AnthropicSegment segment, bool completed)
    {
        if (request is null) return;
        var usage = SegmentUsage(segment);
        if (segment.FallbackAttempts is not { } attempts || string.IsNullOrWhiteSpace(segment.Model))
        {
            request.Update(usage, segment.Model, completed);
            return;
        }

        // The last entry repeats the counters of the returned message. Earlier entries have their own cache and speed.
        var hops = segment.StreamedFallbacks ?? segment.Blocks.Where(b => AnthropicParser.Str(b["type"]) == "fallback").ToList();
        List<(string Model, UsageDetails Usage)> billed = [];
        var hop = 0;
        for (var i = 0; i + 1 < attempts.Count; i++)
        {
            if (attempts[i] is not JsonObject attempt || AnthropicParser.Str(attempt["type"]) != "message"
                || AnthropicParser.Str(attempt["model"]) is not { } model || string.IsNullOrWhiteSpace(model)) continue;
            var category = hop < hops.Count && hops[hop]["trigger"] is JsonObject trigger ? AnthropicParser.Str(trigger["category"]) : null;
            hop++;
            var output = AnthropicParser.UsageCount(attempt["output_tokens"]);
            if (output is not > 0 && !BilledBeforeOutput(category)) continue;
            var earlier = new AnthropicSegment();
            earlier.ReadUsage(attempt);
            earlier.Output ??= 0;
            billed.Add((model, SegmentUsage(earlier)));
        }
        if (segment.StopReason == "refusal" && segment.Output == 0
            && !BilledBeforeOutput(AnthropicParser.Str(segment.StopDetails?["category"])))
        {
            usage = new UsageDetails { InputTokenCount = 0, OutputTokenCount = 0, TotalTokenCount = 0 };
        }
        billed.Add((segment.Model, usage));
        request.UpdateBilledAttempts(billed, completed);

        static bool BilledBeforeOutput(string? category) => category is "bio" or "frontier_llm" or "reasoning_extraction";
    }

    internal static UsageDetails SegmentUsage(AnthropicSegment segment) => AnthropicParser.Usage(
        segment.Input, segment.CacheRead, segment.CacheWrite, segment.Output,
        segment.KnownInput, segment.KnownOutput, segment.KnownWrite, segment.KnownRead,
        segment.ThinkingTokens, string.Equals(segment.Speed, "fast", StringComparison.OrdinalIgnoreCase),
        segment.CacheWrite1h, segment.KnownWrite1h);

    private async Task<(HttpResponseMessage Response, ProviderUsageProgress.Request? Progress)> SendAsync(
        JsonObject body, BindingCall binding, string model, bool stream, ProviderUsageProgress.Invocation? progress,
        bool acceptedViaLiteLlm, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return await SendOnceAsync(body, binding, model, stream, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (LlmException ex) when (ex.ChatRecovery == ChatRecoveryMode.Stop)
            {
                throw;
            }
            catch (LlmException ex) when (acceptedViaLiteLlm)
            {
                throw ex.WithoutRecovery();
            }
            catch (LlmException ex) when (binding.Mode == ThinkingBindingMode.Recover && !binding.Recovered
                && ex.ProviderCode == LlmException.ThinkingPrefixMismatchCode
                && AnthropicThinkingBinding.SetBehavior(body, AnthropicThinkingBinding.DropBlock))
            {
                // Recover mode: on a 400 "bound to a different conversation", one retry that drops the mismatched blocks.
                // A marker in the response switches this conversation to dropping right away in later turns (no further 400 per turn).
                binding.Recovered = true;
                binding.Retried = true;
                LogBindingRecovered(_logger, settings.ProviderName, model, binding.Change ?? "unknown (check the system prompt, tools and history)",
                    ex.ProviderMessage ?? ex.Message);
            }
            catch (LlmException ex) when (body.ContainsKey("fallbacks") && AnthropicErrors.IsFallbackRejected(ex))
            {
                _fallbackRejectedModels.TryAdd(model, 0);
                body.Remove("fallbacks");
            }
            catch (LlmException ex) when (binding.ZiarnoFastSpeed && body.ContainsKey("speed") && AnthropicErrors.IsSpeedRejected(ex))
            {
                _speedRejectedModels.TryAdd(model, 0);
                body.Remove("speed");
                binding.ZiarnoFastSpeed = false;
            }
            catch (LlmException ex) when (AnthropicStrictGrammar.IsRejected(ex))
            {
                // Strict schema grammar above the API limit (also "too complex"): a 400 costs nothing, and a tool without strict still works because
                // Ziarno reads and checks the arguments. Retry with a smaller set or finish with a clear error.
                binding.Grammar.FirstError ??= ex.ProviderMessage ?? ex.Message;
                if (!TryShrink(body, binding))
                {
                    throw GrammarFailure(ex, body, binding);
                }
            }
        }
    }

    private async Task<(HttpResponseMessage Response, ProviderUsageProgress.Request? Progress)> SendOnceAsync(
        JsonObject body, BindingCall binding, string model, bool stream, ProviderUsageProgress.Invocation? progress, CancellationToken cancellationToken)
    {
        var http = httpClientFactory.CreateClient(ProviderContext.HttpClientNameFor(settings.ProviderName));
        http.Timeout = Timeout.InfiniteTimeSpan;
        var fastModeBeta = false;
        if (body.ContainsKey("speed"))
        {
            var fastMode = AnthropicModels.FastModeFor(model, _time.GetUtcNow(), settings.FastModeModels);
            if (binding.ZiarnoFastSpeed && fastMode == AnthropicModels.FastMode.None)
            {
                // Fast mode retirement boundary (e.g. 2026-12-01 UTC for claude-opus-4-8 in the middle of pause_turn): remove speed when Ziarno itself
                // added it, so that speed: "fast" is not sent without the beta header.
                body.Remove("speed");
                binding.ZiarnoFastSpeed = false;
            }
            else
            {
                fastModeBeta = fastMode == AnthropicModels.FastMode.Beta;
            }
        }
        using var request = settings.CreateRequest(
            body.ToJsonString(), stream, body.ContainsKey("fallbacks"), fastModeBeta, bindingBeta: binding.Preserved && binding.Mode != ThinkingBindingMode.Default,
            toolChangesBeta: (body["tools"] as JsonArray)?.Any(ToolChanges.IsDeferred) == true);
        cancellationToken.ThrowIfCancellationRequested();
        var observed = progress?.BeginHttp();
        HttpResponseMessage response;
        try
        {
            response = await ProviderHttp.SendAsync(
                http, request, stream ? settings.HeadersTimeout : settings.RequestTimeout, settings.ProviderName, model, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded
            && string.Equals(ex.ProviderCode, LlmException.TransportAttemptLimitCode, StringComparison.Ordinal))
        {
            observed?.Reject();
            throw;
        }
        catch (LlmException ex) when (ex.InnerException is HttpRequestException
        {
            HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError,
        })
        {
            observed?.Reject();   // no connection was made, so the provider did not see the request and charged nothing
            throw;
        }
        if (response.IsSuccessStatusCode)
        {
            observed?.Accept();
            binding.Grammar.Accepted = true;
            return (response, observed);
        }

        using (response)
        {
            observed?.Reject();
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

            var status = (int)response.StatusCode;
            if (settings.LiteLlmErrors != AnthropicLiteLlmMode.Off
                && AnthropicLiteLlm.Map(status, response.Headers, error, settings.ProviderName, model,
                    AnthropicLiteLlm.Enabled(settings.LiteLlmErrors, response)) is { } refusal)
            {
                throw refusal;
            }
            throw AnthropicErrors.FromHttp(status, response.Headers, error, settings.ProviderName, model, binding.Change);
        }
    }

    /// <summary>
    /// Trace of the thinking block binding check in the response: fingerprint of the request prefix on the message with a thinking block (for
    /// comparison in later turns), marker of a conversation switched to dropping (Recover), and a warning about dropped blocks.
    /// </summary>
    private void Bind(ChatResponse response, List<AnthropicSegment> segments, JsonObject body, BindingCall binding, string model)
    {
        if (binding.Retried && response.Usage is { } retriedUsage)
        {
            // Response from a retry after a 400 (Recover): the round record must make this recognizable, and its cost is the cost of the retry.
            (retriedUsage.AdditionalCounts ??= [])[ZiarnoKeys.ThinkingRecoverRetries] = 1;
        }

        BindGrammar(response, binding.Grammar, model);

        var transformations = segments.LastOrDefault(s => s.InputTransformations is { Count: > 0 })?.InputTransformations;
        if (response.Usage is { } usage)
        {
            // Fingerprint of each dropped block: the usage record layer counts a block once per turn, although every tool round sends the same old
            // blocks back and the API drops them again in each round. Done before the exit below; the counter from BuildResponse is always present.
            foreach (var key in AnthropicThinkingBinding.DroppedBlockKeys(body, transformations))
            {
                (usage.AdditionalCounts ??= [])[ZiarnoKeys.ThinkingDroppedBlockPrefix + key] = 1;
            }
        }

        if (!binding.Preserved || response.Messages.Count == 0)
        {
            return;
        }

        var properties = response.Messages[0].AdditionalProperties ??= [];
        if (binding.Fingerprint is { } fingerprint && AnthropicThinkingBinding.HasThinking(segments.SelectMany(s => s.Blocks)))
        {
            properties[AnthropicThinkingBinding.PrefixKey] = fingerprint;
        }

        if (binding.Mode == ThinkingBindingMode.Recover && AnthropicThinkingBinding.BehaviorOf(body) == AnthropicThinkingBinding.DropBlock)
        {
            properties[AnthropicThinkingBinding.RecoveredKey] = AnthropicThinkingBinding.DropBlock;
        }

        if (AnthropicThinkingBinding.PrefixDrops(transformations) is > 0 and var dropped)
        {
            // Once per conversation: the key is the signature of the first dropped block (stable across later turns). A second change later in the
            // same conversation adds no new entry; the trace in the response and the usage counter are present on every turn.
            var key = AnthropicThinkingBinding.FirstBlockKey(body, transformations) ?? "-";
            if (_bindingWarned.Count < MaxBindingWarnings && _bindingWarned.TryAdd("drop|" + key, 0))
            {
                LogBlocksDropped(_logger, settings.ProviderName, model, dropped, AnthropicThinkingBinding.Paths(transformations),
                    binding.Change ?? "-", binding.Diagnosis ?? "-");
            }
        }
        else if (AnthropicThinkingBinding.Allowed(transformations) is > 0 and var allowed
            && _bindingWarned.Count < MaxBindingWarnings
            && _bindingWarned.TryAdd("allowed|" + (AnthropicThinkingBinding.FirstBlockKey(body, transformations) ?? "-"), 0))
        {
            LogBlocksAllowed(_logger, settings.ProviderName, model, allowed, AnthropicThinkingBinding.Paths(transformations), binding.Change ?? "-");
        }
    }

    /// <summary>
    /// Trace of a reduced strict set in the response: counters in the round usage, a budget marker on the assistant message (later turns of
    /// this conversation send the same set), the budget in process memory for this tool catalog, and one warning per catalog.
    /// </summary>
    private void BindGrammar(ChatResponse response, GrammarCall grammar, string model)
    {
        var report = grammar.Report;
        if (response.Usage is { } usage)
        {
            if (grammar.Retries > 0)
            {
                (usage.AdditionalCounts ??= [])[ZiarnoKeys.StrictGrammarRetries] = grammar.Retries;
            }

            if (report.GrammarDemoted.Count > 0)
            {
                (usage.AdditionalCounts ??= [])[ZiarnoKeys.StrictGrammarDemotedTools] = report.GrammarDemoted.Count;
            }
        }

        var key = GrammarKey(model, report.Fingerprint ?? "format");
        if (grammar.Retries > 0 && _strictLimitWarned.Count < MaxStrictLimitWarnings && _strictLimitWarned.TryAdd("grammar|" + key, 0))
        {
            // Also when only the response schema was removed and there were no strict tools (no fingerprint; that case is not remembered).
            LogGrammarRecovered(_logger, settings.ProviderName, model, grammar.FirstError ?? "-", grammar.Retries,
                report.StrictTools.Count == 0 ? "-" : string.Join(", ", report.StrictTools),
                report.GrammarDemoted.Count == 0 ? "-" : string.Join(", ", report.GrammarDemoted),
                grammar.FormatDropped ? "yes" : "no");
        }

        if (grammar.Mode != StrictGrammarMode.Recover || report is not { WeightBudget: { } budget, Fingerprint: { } fingerprint })
        {
            return;
        }

        // Remember the removed response schema together with the set; otherwise every later turn would get the same 400.
        var stored = grammar.FormatDropped ? AnthropicStrictGrammar.NoStrictNoFormat : budget;
        if (response.Messages.Count > 0)
        {
            (response.Messages[0].AdditionalProperties ??= [])[AnthropicStrictGrammar.BudgetKey] = AnthropicStrictGrammar.Marker(fingerprint, stored);
        }

        // Process memory: the outcome of retries overwrites, a set from the conversation history only fills a gap (it never undoes a lower budget).
        if (grammar.Retries > 0)
        {
            if (_grammarBudgets.Count < AnthropicStrictGrammar.MaxRemembered || _grammarBudgets.ContainsKey(key))
            {
                _grammarBudgets[key] = stored;
            }
        }
        else if (_grammarBudgets.Count < AnthropicStrictGrammar.MaxRemembered)
        {
            _grammarBudgets.TryAdd(key, stored);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): the API rejected the strict schema grammar ({Error}); the request succeeded " +
        "with a smaller set (retries: {Retries}). Still strict: {Kept}; not strict (Ziarno still reads and checks the arguments): " +
        "{Demoted}; response schema removed: {FormatDropped}. A set with strict tools is remembered for this tool catalog " +
        "in the process and in the conversation history, so later turns are not rejected. To use fewer strict tools: ZiarnoKeys.StrictToolPriority, Settings:MaxStrictTools.")]
    private static partial void LogGrammarRecovered(ILogger logger, string provider, string model, string error, int retries, string kept,
        string demoted, string formatDropped);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): since the turn with the Claude reasoning block, this has changed: {Change}; " +
        "the API will reject the turn with a 400 or drop that reasoning (mode {Mode}). The system prompt and tools of a conversation with reasoning must " +
        "stay constant between turns; add variable content (date, memory, events) to the turn (TurnContext).")]
    private static partial void LogPrefixChanged(ILogger logger, string provider, string model, string change, string mode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): a reasoning block does not match the beginning of the conversation (400: {Error}); " +
        "Recover mode retries once with the mismatched blocks dropped, and the conversation keeps dropping them. Detected change: {Change}.")]
    private static partial void LogBindingRecovered(ILogger logger, string provider, string model, string change, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): the API dropped reasoning blocks (count: {Count}) because the beginning " +
        "of the conversation changed after they were created ({Paths}); detected change: {Change}; API diagnosis: {Diagnosis}. The application's requests are not constant " +
        "between turns: the model rebuilds its reasoning from scratch and the prompt cache is lost from that point on.")]
    private static partial void LogBlocksDropped(ILogger logger, string provider, string model, int count, string paths, string change, string diagnosis);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): reasoning blocks (count: {Count}) do not match the beginning of the conversation, but " +
        "the account does not reject them, so the model reads reasoning about content that has changed ({Paths}); detected change: {Change}.")]
    private static partial void LogBlocksAllowed(ILogger logger, string provider, string model, int count, string paths, string change);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): the model has no fast mode; the speed: fast request runs in standard mode, " +
        "without the speed field and without the higher rate. Fast mode is available on claude-opus-5-5, claude-fable-5-2 and claude-mythos-5-2, and with a beta header on " +
        "claude-opus-5 and, until 2026-11-30, claude-opus-4-8; other models can be added in this provider's Settings:FastModeModels.")]
    private static partial void LogFastModeUnavailable(ILogger logger, string provider, string model);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): strict schemas exceed Anthropic's complexity limits (limit: {Unions} fields " +
        "with a union, meaning anyOf or a type array, including every nullable field, and {Optional} optional fields in total per request; 0 means no limit): {Format}; " +
        "tools without strict: {Tools}. The result is still checked when it is read; limits: the provider's Settings:MaxStrictUnionParameters and Settings:MaxStrictOptionalParameters.")]
    private static partial void LogStrictComplexityLimited(ILogger logger, string provider, string model, int unions, int optional, string format, string tools);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Provider} ({Model}): limit of {Limit} strict tools per request; {Count} tools are sent without strict " +
        "(the schema does not guarantee valid arguments): {Tools}. Priority for strict: ZiarnoKeys.StrictToolPriority; limit: the provider's Settings:MaxStrictTools " +
        "or ZiarnoKeys.MaxStrictTools.")]
    private static partial void LogStrictToolsLimited(ILogger logger, string provider, string model, int limit, int count, string tools);
}

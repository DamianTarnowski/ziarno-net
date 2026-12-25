namespace Ziarno;

/// <summary>Keys under which Ziarno stores data in the <c>AdditionalProperties</c> of responses and messages.</summary>
public static class ZiarnoKeys
{
    /// <summary>
    /// Marks a user message that comes from a speech transcript (<c>AdditionalProperties[SpeechTranscript] = true</c>).
    /// Ziarno's voice conversation sets it for tools; an application that builds history from transcripts itself should set it too.
    /// Long-term memory treats such an utterance as the user's own words except for risky content (payments, accounts, consents, standing
    /// rules…): risky content supported only by speech gets an "unconfirmed" origin, because speech means "said into the microphone of this
    /// conversation", not "said by the signed-in person".
    /// </summary>
    public const string SpeechTranscript = "ziarno.speech";

    /// <summary>Configured name of the provider that handled the call.</summary>
    public const string Provider = "ziarno.provider";

    /// <summary>Configured alias of the model that handled the call (after a failover, if any).</summary>
    public const string Model = "ziarno.model";

    /// <summary>Cost of the call (decimal) in the currency <see cref="Currency"/>.</summary>
    public const string Cost = "ziarno.cost";

    public const string Currency = "ziarno.currency";

    /// <summary>The model refused to answer (a "refusal" part).</summary>
    public const string Refusal = "ziarno.refusal";

    /// <summary>
    /// Phase of an assistant message returned by the OpenAI / Azure Responses API (<c>TextContent.AdditionalProperties</c>, for example
    /// <c>commentary</c> for a working comment next to a tool call or <c>final_answer</c> for the final answer).
    /// Set only when the provider sent a non-empty text field <c>phase</c> on the <c>message</c> item; for convenient reading
    /// (also after JSON serialization) use <see cref="ZiarnoExtensions.GetMessagePhase"/>. Note: when a stream is assembled with
    /// <c>ToChatResponse()</c>, Microsoft.Extensions.AI merges adjacent <c>TextContent</c> items that have no item of another type between
    /// them (keeping the properties of the first one), so in streaming mode distinguish the phases of adjacent messages directly on the
    /// <c>ChatResponseUpdate</c> updates. When the request requires JSON, a working comment arrives as <c>TextReasoningContent</c> with this
    /// phase, so that the response text is JSON only.
    /// </summary>
    public const string MessagePhase = "ziarno.message_phase";

    /// <summary>
    /// Raw text of tool call arguments that could not be read as a JSON object (<c>string</c> in
    /// <c>FunctionCallContent.AdditionalProperties</c>). Present when the call has an <c>Exception</c> (argument parsing error);
    /// <c>Arguments</c> is then <c>null</c> and the tool cannot be executed. Also present, as blank text next to empty <c>Arguments</c> and
    /// without an <c>Exception</c>, when the provider sent blank text: only a tool without parameters may then run. It lets an application with its own tool loop return an error
    /// to the model together with what the model actually produced (for example "InvalidInput + RawInput"), and it helps diagnostics.
    /// This is text from the model, that is untrusted data: do not execute it, do not insert it into HTML or SQL, and treat it in logs like
    /// conversation content. Text longer than <see cref="Providers.ZiarnoJson.MaxRawToolArgumentsChars"/> characters is truncated with an
    /// explicit marker at the end (<see cref="Providers.ZiarnoJson.RawToolArgumentsTruncatedMarker"/>). It is not sent back to the provider in the next round.
    /// </summary>
    public const string RawToolArguments = "ziarno.raw_tool_arguments";

    /// <summary>
    /// Marks a failed tool result with <c>true</c> in its additional properties. Conversation JSON omits exceptions.
    /// Read the flag with <see cref="Providers.ZiarnoJson.IsFailedToolResult"/>.
    /// </summary>
    public const string ToolFailed = "ziarno.tool_failed";

    /// <summary>
    /// Details of the provider's content filter as JSON text (<see cref="ContentFilterDetails.ToJson"/>) in the <c>AdditionalProperties</c>
    /// of a message with <see cref="Microsoft.Extensions.AI.ChatFinishReason.ContentFilter"/>; read it with
    /// <see cref="ContentFilterDetails.From(Microsoft.Extensions.AI.ChatResponse)"/>.
    /// </summary>
    public const string ContentFilter = "ziarno.content_filter";

    /// <summary>
    /// Kind of text for embeddings (<c>EmbeddingGenerationOptions.AdditionalProperties</c>): <see cref="EmbeddingQuery"/>
    /// or <see cref="EmbeddingDocument"/>. Models with a "task type" (Gemini) then give better vectors; others ignore it.
    /// </summary>
    public const string EmbeddingTask = "ziarno.embedding_task";

    public const string EmbeddingQuery = "query";

    public const string EmbeddingDocument = "document";

    /// <summary>
    /// Confirmed lower bound of OpenAI/Azure embedding input tokens (<c>UsageDetails.AdditionalCounts</c>).
    /// For incomplete batches InputTokenCount stays null; this counter is NOT complete usage for the application's settlement.
    /// Ziarno does not lower its own estimate below the sum of the valid prompt_tokens already received from the provider.
    /// </summary>
    public const string EmbeddingProviderInputTokens = "ziarno.embedding_provider_input_tokens";

    /// <summary>
    /// Prompt cache point on message content (<c>AIContent.AdditionalProperties</c>, value <c>true</c>): the same large content
    /// (for example a PDF file) is sent in several calls. Anthropic places an explicit <c>cache_control</c> there, and GPT-6 in OpenAI and Azure
    /// a <c>prompt_cache_breakpoint</c> (without it, the same content with a different question in one message does not hit the cache).
    /// Providers with an implicit cache (Gemini) benefit from the identical start of the request on their own. The <c>OpenAICompatible</c>
    /// provider forwards the explicit marker when <c>Settings:ForwardCacheBreakpoints</c> is enabled.
    /// </summary>
    public const string CacheBreakpoint = "ziarno.cache_breakpoint";

    /// <summary>
    /// Prompt cache lifetime in <c>ChatOptions.AdditionalProperties</c> (text <c>5m</c>, <c>1h</c> or <c>off</c>):
    /// Anthropic sets <c>ttl: "1h"</c> on the <c>cache_control</c> markers (for long sessions with pauses above 5 min;
    /// a 1h write is billed at <see cref="ModelPricing.CacheWrite1hInputPerMillion"/>, 2 × the input price). The value <c>5m</c>
    /// keeps the default 5-minute cache without the <c>ttl</c> field. The value <c>off</c> turns off the automatic cache write, for which
    /// providers charge 1.25 × the input price: Anthropic without automatic markers, GPT-6 with <c>prompt_cache_options.mode: explicit</c>,
    /// Gemini 4 with <c>cacheControl: OFF</c>. It is meant for single-use prompts; markers placed by the application still work.
    /// Takes precedence over <see cref="TaskOptions.PromptCacheTtl"/> and the provider setting <c>Settings:PromptCacheTtl</c>.
    /// An <c>OpenAICompatible</c> route with <c>Settings:ForwardCacheBreakpoints</c> enabled also uses the call option.
    /// </summary>
    public const string PromptCacheTtl = "ziarno.prompt_cache_ttl";

    /// <summary>
    /// Single-use prompt in <c>ChatOptions.AdditionalProperties</c> (value <c>true</c>): the content is different in every call, so
    /// a cache write (1.25 × the input price) never pays off. It works like <see cref="PromptCacheTtl"/> = <c>off</c>, but only when neither the
    /// call nor the task sets a cache lifetime, the call has no tools, and <c>ChatOptions.Instructions</c> are short (up to 3000 characters
    /// together with the task instructions; longer ones are worth reading from the cache). Ziarno sets it on conversation compaction summaries.
    /// Do not set it where a large response schema repeats in many calls, because the schema also comes back from the cache.
    /// </summary>
    public const string SingleUsePrompt = "ziarno.single_use_prompt";

    /// <summary>
    /// Explicit rolling cache point on the conversation history in <c>ChatOptions.AdditionalProperties</c> (<c>bool</c> or text
    /// <c>true</c>/<c>false</c>): with <c>true</c>, Anthropic places an additional <c>cache_control</c> marker on the last
    /// cacheable block before the current turn (skipping <c>thinking</c> blocks and empty texts and respecting the limit of 4 points),
    /// so the conversation prefix stays in the cache even when the tail of the turn changes. Takes precedence over
    /// <see cref="TaskOptions.CacheConversationPrefix"/>; other providers ignore it.
    /// </summary>
    public const string CacheConversationPrefix = "ziarno.cache_conversation_prefix";

    /// <summary>
    /// Strict mode of tool schemas in the request's <c>ChatOptions.AdditionalProperties</c> (<c>bool</c> or text <c>true</c>/<c>false</c>):
    /// replaces the provider setting <c>Settings:StrictTools</c> for OpenAI, Azure and Anthropic, for example a chat with tool declarations
    /// without strict next to invoice reading with strict at the same provider. Takes precedence over <see cref="TaskOptions.StrictTools"/>;
    /// <c>RawRepresentationFactory</c> takes precedence over both. Gemini and Ollama ignore it.
    /// </summary>
    public const string StrictTools = "ziarno.strict_tools";

    /// <summary>
    /// Maximum number of tools with <c>strict: true</c> in one request, in <c>ChatOptions.AdditionalProperties</c> (number or text):
    /// replaces the provider setting <c>Settings:MaxStrictTools</c> (Anthropic: 20 by default and 256 for models newer than 5.5, the API limit; above it the API returns 400
    /// "Too many strict tools"). Tools above the limit are sent without strict (the schema stays). 0 or less means no limit. Other providers ignore it.
    /// </summary>
    public const string MaxStrictTools = "ziarno.max_strict_tools";

    /// <summary>
    /// Priority for strict mode under a limit of strict tools (<see cref="MaxStrictTools"/>): in <c>ChatOptions.AdditionalProperties</c>,
    /// tool names (an array or list of strings, or text with comma-separated names) in order of importance; on the tool itself
    /// (<c>AIFunction.AdditionalProperties</c>, for example through <c>AIFunctionFactoryOptions.AdditionalProperties</c>), the value <c>true</c>.
    /// Strict goes first to the tools from the list, then to the marked ones, then to the rest in catalog order.
    /// </summary>
    public const string StrictToolPriority = "ziarno.strict_tool_priority";

    /// <summary>
    /// Tools added to the conversation in this turn (<see cref="ToolOptions.StablePreselection"/>): on the user's question
    /// (<c>ChatMessage.AdditionalProperties</c>) a JSON text with an array of names, written by tool preselection. In
    /// <c>ChatOptions.AdditionalProperties</c> the value <c>true</c> tells the provider that the tool list was built from these records.
    /// </summary>
    public const string ToolSet = "ziarno.tool_set";

    /// <summary>
    /// Image detail on <c>DataContent</c>/<c>UriContent</c> content (<c>AIContent.AdditionalProperties</c>, value
    /// <c>low</c>, <c>high</c> or <c>auto</c>): OpenAI and Azure send it as <c>detail</c> on <c>input_image</c>; small handwriting, for
    /// example, is read more reliably with <c>high</c> (more tokens). Without an entry the provider decides; other providers ignore it.
    /// </summary>
    public const string ImageDetail = "detail";

    /// <summary>
    /// Verbosity of the answer in <c>ChatOptions.AdditionalProperties</c> (text <c>low</c>, <c>medium</c>, <c>high</c>): OpenAI
    /// and Azure send it as <c>text.verbosity</c> of the Responses API; other providers ignore it. Takes precedence over
    /// <see cref="TaskOptions.Verbosity"/>; <c>RawRepresentationFactory</c> takes precedence over both.
    /// </summary>
    public const string Verbosity = "ziarno.verbosity";

    /// <summary>
    /// Reasoning context in <c>ChatOptions.AdditionalProperties</c> (text <c>auto</c>, <c>all_turns</c>, <c>current_turn</c>):
    /// OpenAI and Azure send it as <c>reasoning.context</c> of the Responses API next to <c>reasoning.effort</c>; other providers
    /// ignore it. Takes precedence over <see cref="TaskOptions.ReasoningContext"/>.
    /// </summary>
    public const string ReasoningContext = "ziarno.reasoning_context";

    /// <summary>
    /// Textual reasoning effort in <c>ChatOptions.AdditionalProperties</c>: <c>none</c>, <c>minimal</c>, <c>low</c>, <c>medium</c>, <c>high</c>,
    /// <c>xhigh</c> or <c>max</c>, which is above <see cref="Microsoft.Extensions.AI.ReasoningEffort.ExtraHigh"/>. A level that the model does
    /// not have is replaced. On Claude the lowest level is <c>low</c>, and a level that is too high is lowered to the highest one the model
    /// supports. In the OpenAI and Azure Responses API <c>max</c> is sent to GPT-6 and becomes <c>xhigh</c> on other models; on GPT-6
    /// <c>minimal</c> becomes <c>low</c>, and on Sol and Astra <c>none</c> does too. In Gemini (Vertex and the Gemini API) it is passed
    /// literally to <c>thinkingLevel</c> for <c>minimal</c>/<c>low</c>/<c>medium</c>/<c>high</c>/<c>xhigh</c> (with safe clamping kept for <c>none</c>/<c>max</c> and the regular <c>Reasoning.Effort</c>). The model's lower bound
    /// (<c>Models:{m}:MinReasoning</c>) still applies.
    /// </summary>
    public const string Effort = "ziarno.effort";

    /// <summary>
    /// Speed mode in the request's <c>ChatOptions.AdditionalProperties</c> (<c>standard</c> or <c>fast</c>) and in the response, when the
    /// provider executed the call in fast mode (<c>fast</c>, for example Anthropic Fast Mode, about 2.5 × faster at 2 × the rate).
    /// Anthropic receives the <c>speed</c> field only for <c>fast</c> and only on models with a fast mode; <c>standard</c> is not sent.
    /// Takes precedence over <see cref="TaskOptions.Speed"/> and <see cref="ModelOptions.Speed"/>.
    /// </summary>
    public const string Speed = "ziarno.speed";

    /// <summary>
    /// Behavior of Claude with reasoning when a thinking block does not match the start of the conversation, in the
    /// <c>ChatOptions.AdditionalProperties</c> of a single call; replaces the provider setting <c>Settings:ThinkingPrefixMismatch</c>.
    /// Values: <c>Default</c> (no beta header), <c>Observe</c> (beta header without the field: only a trace in the response),
    /// <c>Error</c> (always 400), <c>DropBlock</c> (the API drops mismatched blocks and the response succeeds), <c>Recover</c> (400, then
    /// one retry with dropping, and dropping from then on in this conversation). Any other value or a non-text type means the provider setting.
    /// Works only for Anthropic, on models with "preserved thinking"; other providers ignore it.
    /// </summary>
    public const string ThinkingPrefixMismatch = "ziarno.thinking_prefix_mismatch";

    /// <summary>
    /// Trace of dropped or passed-through reasoning blocks in the <c>AdditionalProperties</c> of the response and the assistant message:
    /// JSON text of the <c>input_transformations</c> array from the Anthropic response (entries <c>type</c>, <c>path</c>, <c>reason</c>, for example
    /// <c>thinking_dropped</c> / <c>prefix_binding_mismatch</c>). Present only when the array is not empty, that is when the application changed
    /// the start of the conversation (or the model). Requires a mode other than <c>Default</c> (<see cref="ThinkingPrefixMismatch"/>).
    /// </summary>
    public const string ThinkingTransformations = "ziarno.thinking_transformations";

    /// <summary>
    /// Number of reasoning blocks dropped by Anthropic because the start of the conversation changed (<c>UsageDetails.AdditionalCounts</c>;
    /// <c>thinking_dropped</c> entries with the reason <c>prefix_binding_mismatch</c>). The same block counts once per chat call
    /// (turn), even when the API drops it in every tool round: the number is on the round in which the block was first dropped and later
    /// rounds have 0, so the sum over rounds (and the usage of the whole response after the tool loop) is the number of distinct blocks dropped in the turn.
    /// The same number is in <see cref="LlmUsageRecord.ThinkingDroppedBlocks"/> and in stored usage. A value above zero means that the
    /// application's requests are not stable between turns: the model rebuilds its reasoning (more output tokens) and the prompt cache is
    /// lost from the first dropped block onward.
    /// </summary>
    public const string ThinkingDroppedBlocks = "thinking_dropped_blocks";

    /// <summary>
    /// A request retried in <c>Recover</c> mode after the 400 error "bound to a different conversation" (<c>UsageDetails.AdditionalCounts</c>):
    /// 1 in the usage of the round whose response came from the retry with dropped blocks. The rejected request (400) has no provider usage
    /// and no record of its own; the round's cost is the cost of the retry, usually without cache (the start of the conversation changed).
    /// The same number is in <see cref="LlmUsageRecord.ThinkingRecoverRetries"/> and in stored usage.
    /// </summary>
    public const string ThinkingRecoverRetries = "thinking_recover_retries";

    /// <summary>
    /// Prefix of the counters of individual dropped blocks (<c>{prefix}{block fingerprint}</c> = 1 in the <c>UsageDetails.AdditionalCounts</c>
    /// of the provider response). The usage record layer compares the fingerprints with blocks counted earlier in the same chat call,
    /// sets <see cref="ThinkingDroppedBlocks"/> to the number of new blocks and removes these counters; the application does not see them.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ZiarnoDiagnostics.ProviderKit)]
    public const string ThinkingDroppedBlockPrefix = "ziarno.internal.thinking_dropped_block:";

    /// <summary>
    /// Anthropic behavior when the grammar of strict schemas is rejected (400 "The compiled grammar is too large", "Schema is too complex"),
    /// in the <c>ChatOptions.AdditionalProperties</c> of a single call; replaces the provider setting <c>Settings:StrictGrammarTooLarge</c>.
    /// Values: <c>Recover</c> (default: retry with a smaller set of strict tools: half the weight, a quarter, no strict; remembered
    /// for this tool set in the process and in the conversation history) and <c>Fail</c> (an exception with the code
    /// <see cref="LlmException.StrictGrammarTooLargeCode"/> and the names of the strict tools). Other providers ignore it.
    /// </summary>
    public const string StrictGrammarTooLarge = "ziarno.strict_grammar_too_large";

    /// <summary>
    /// Requests rejected by the strict grammar in this round and retried with a smaller strict set (<c>UsageDetails.AdditionalCounts</c>):
    /// 1–4 (three reductions of the set and possibly removal of the response schema). Rejected requests (400) have no provider usage, so the
    /// round's cost is the cost of the retry, but the round's duration includes the rejections (0.2–1 s for "too large", about 10–30 s for
    /// "too complex"). The same number is in <see cref="LlmUsageRecord.StrictGrammarRetries"/> and in stored usage.
    /// </summary>
    public const string StrictGrammarRetries = "strict_grammar_retries";

    /// <summary>
    /// Tools sent without strict in this round because the strict set was reduced after a grammar rejection (<c>UsageDetails.AdditionalCounts</c>),
    /// also in later rounds and turns that take the reduced set from memory or from the history (without a retry then). Does not
    /// count tools above <c>MaxStrictTools</c> or above the field limits. The same number is in
    /// <see cref="LlmUsageRecord.StrictGrammarDemotedTools"/> and in stored usage.
    /// </summary>
    public const string StrictGrammarDemotedTools = "strict_grammar_demoted_tools";

    /// <summary>
    /// Lower limit of tool rounds for a single call in <c>ChatOptions.AdditionalProperties</c> (<c>int</c> ≥ 1), for example 3 for a
    /// task with <see cref="TaskOptions.MaxToolRounds"/> = 8. It only lowers the task limit: a value that is higher, below 1 or of a type
    /// other than <c>int</c> is ignored. Once exhausted, the last round is sent with <c>tool_choice: none</c>, as with the task limit.
    /// The tool loop removes the entry before the request reaches the provider.
    /// </summary>
    public const string MaxToolRounds = "ziarno.max_tool_rounds";

    /// <summary>
    /// Request text of the last tool loop round for a single call in <c>ChatOptions.AdditionalProperties</c> (<c>string</c>), in the
    /// language of the conversation. When the limit of tool rounds or tool calls is exhausted, the last round is sent with
    /// <c>tool_choice: none</c> and this text as a user message at the end of the request. The default is a fixed built-in text (the tool
    /// limit of this turn is exhausted, call no more tools, answer the user now); its language can switch the language of the model's
    /// answer. An empty value or a non-text type means the default. The text goes only into the request of the last round, not into the
    /// history; the tool loop removes the entry before the request reaches the provider.
    /// </summary>
    public const string FinalRoundNote = "ziarno.final_round_text";

    /// <summary>Text from an <c>AdditionalProperties</c> value: a <c>string</c> or text in a <c>JsonElement</c> (after deserialization); null when empty.</summary>
    internal static string? AsText(object? value) => value switch
    {
        string text when !string.IsNullOrWhiteSpace(text) => text.Trim(),
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } element
            when element.GetString() is { } text && !string.IsNullOrWhiteSpace(text) => text.Trim(),
        _ => null,
    };

    /// <summary>
    /// Timeout of a single model call in <c>ChatOptions.AdditionalProperties</c> (number of seconds &gt; 0: <c>int</c>, <c>long</c>,
    /// <c>double</c> or a number in a <c>JsonElement</c>). For this call it replaces the task's <see cref="TaskOptions.TimeoutSeconds"/>
    /// and the provider's <see cref="ProviderOptions.TimeoutSeconds"/>, up or down, for example an invoice reading limit from the
    /// application's current configuration instead of the value at startup. It works like the task limit: it covers one non-streaming request
    /// to one model (every retry and the fallback model get it anew), and exceeding it is an <see cref="LlmException"/> with
    /// <see cref="LlmErrorKind.Timeout"/> (transient: a retry or an immediate failover). It does not apply to streaming, where
    /// <c>HeadersTimeoutSeconds</c>, <c>StreamIdleTimeoutSeconds</c> and <see cref="TaskOptions.RoundTimeoutSeconds"/> apply; the key leaves
    /// them unchanged (in a non-streaming call the round limit also works alongside it). A value other than a positive number
    /// is ignored (the task limit applies); above one day it is capped at one day. The model layer removes the entry before the request reaches the provider.
    /// </summary>
    public const string TimeoutSeconds = "ziarno.timeout_seconds";

    /// <summary>
    /// Marks execution in fast mode (<c>UsageDetails.AdditionalCounts</c>: 1 = <c>usage.speed == "fast"</c>); pricing then
    /// multiplies the rate by <see cref="ModelPricing.FastRate"/> (2.0 by default). When the provider handles the call in standard mode
    /// (<c>standard</c>), the marker is absent and the call is charged at the regular price.
    /// </summary>
    public const string FastSpeed = "fast_speed";

    /// <summary>
    /// Marks a call that OpenAI handled in the <c>flex</c> service tier (<c>UsageDetails.AdditionalCounts</c>: 1); pricing then multiplies the
    /// rate by <see cref="ModelPricing.BatchRate"/>, because flex costs as much as a batch. The <c>fast</c> and <c>priority</c> tiers are marked with
    /// <see cref="FastSpeed"/>.
    /// </summary>
    public const string FlexTier = "flex_tier";

    /// <summary>
    /// Input tokens written to the prompt cache (<c>UsageDetails.AdditionalCounts</c>; named as in the Anthropic API): a part of
    /// <c>InputTokenCount</c>, more expensive than regular input (<see cref="ModelPricing.CacheWriteInputPerMillion"/>).
    /// </summary>
    public const string CacheWriteTokens = "cache_creation_input_tokens";

    /// <summary>
    /// The part of <see cref="CacheWriteTokens"/> written to the 1-hour prompt cache (<c>UsageDetails.AdditionalCounts</c>,
    /// Anthropic <c>usage.cache_creation.ephemeral_1h_input_tokens</c>), billed at
    /// <see cref="ModelPricing.CacheWrite1hInputPerMillion"/> (2 × input instead of 1.25 × for the 5-minute cache).
    /// </summary>
    public const string CacheWrite1hTokens = "cache_creation_1h_input_tokens";

    /// <summary>
    /// Cost of the call reported by the provider in the response (<c>UsageDetails.AdditionalCounts</c>), in billionths of the pricing
    /// currency (OpenRouter: <c>usage.cost</c> in USD × 10⁹). It is used instead of the rates only with
    /// <see cref="ModelPricing.UseProviderCost"/> = true; without this value the cost comes from pricing as usual.
    /// </summary>
    public const string ProviderCostNanos = "provider_cost_nanos";

    /// <summary>Audio input tokens read from the cache (<c>UsageDetails.AdditionalCounts</c>, realtime): a part of <c>CachedInputTokenCount</c>.</summary>
    public const string CachedAudioInputTokens = "cached_audio_tokens";

    /// <summary>Image input tokens (<c>AdditionalCounts</c>, realtime with an image): a part of <c>InputTokenCount</c>.</summary>
    public const string ImageInputTokens = "image_tokens";

    /// <summary>Image input tokens read from the cache (<c>AdditionalCounts</c>): a part of <c>CachedInputTokenCount</c>.</summary>
    public const string CachedImageInputTokens = "cached_image_tokens";

    /// <summary>
    /// Audio duration in milliseconds (<c>AdditionalCounts</c>): transcription billed by time instead of tokens
    /// (<see cref="ModelPricing.AudioInputPerMinute"/>).
    /// </summary>
    public const string AudioDurationMs = "audio_duration_ms";

    /// <summary>
    /// Characters of text converted to speech (<c>AdditionalCounts</c>): synthesis billed by characters (Azure Speech, OpenAI tts-1;
    /// <see cref="ModelPricing.CharactersPerMillion"/>). SSML tags are not counted.
    /// </summary>
    public const string Characters = "characters";

    /// <summary>
    /// Chunk index (from 0) in sentence-by-sentence streaming synthesis (<see cref="ZiarnoTextToSpeechOptions.StreamBySentence"/>,
    /// <c>int</c> in <c>TextToSpeechResponseUpdate.AdditionalProperties</c>).
    /// </summary>
    public const string SpeechChunkIndex = "ziarno.speech.chunk_index";

    /// <summary>
    /// Total number of chunks in sentence-by-sentence streaming synthesis (<see cref="ZiarnoTextToSpeechOptions.StreamBySentence"/>,
    /// <c>int</c> in <c>TextToSpeechResponseUpdate.AdditionalProperties</c>).
    /// </summary>
    public const string SpeechChunkCount = "ziarno.speech.chunk_count";

    /// <summary>
    /// Silence that Ziarno added between the lines of a dialog, in milliseconds (<c>long</c> in <c>TextToSpeechResponse.AdditionalProperties</c>).
    /// Lines that the provider read in one request have none, because it sets their rhythm itself.
    /// </summary>
    public const string SpeechPausesMs = "ziarno.speech.pauses_ms";

    /// <summary>
    /// Image output tokens (<c>AdditionalCounts</c>): a part of <c>OutputTokenCount</c>, billed at
    /// <see cref="ModelPricing.ImageOutputPerMillion"/> (image generation).
    /// </summary>
    public const string ImageOutputTokens = "image_output_tokens";

    /// <summary>Number of generated images (<c>AdditionalCounts</c>), for the usage record and <see cref="ModelPricing.PerImage"/>.</summary>
    public const string Images = "images";

    /// <summary>Image width in pixels from the file header (<c>AdditionalProperties</c> of an image in a Ziarno response, <c>int</c>).</summary>
    public const string ImageWidth = "ziarno.image_width";

    /// <summary>Image height in pixels from the file header (<c>AdditionalProperties</c> of an image in a Ziarno response, <c>int</c>).</summary>
    public const string ImageHeight = "ziarno.image_height";

    /// <summary>
    /// Video output tokens (<c>AdditionalCounts</c>, for example Gemini Omni 1.2 Flash in the Interactions API): a part of
    /// <c>OutputTokenCount</c>, billed at <see cref="ModelPricing.VideoOutputPerMillion"/>.
    /// </summary>
    public const string VideoOutputTokens = "video_output_tokens";

    /// <summary>Duration of the generated video clip in milliseconds (<c>AdditionalCounts</c>), for per-second billing (Veo).</summary>
    public const string VideoDurationMs = "video_duration_ms";

    /// <summary>Number of video clips generated in the request (<c>AdditionalCounts</c>).</summary>
    public const string Videos = "videos";

    /// <summary>Marks AI-generated content in <c>AdditionalProperties</c> (<c>bool</c> = <c>true</c>; transparency obligation, AI Act art. 50).</summary>
    public const string AiGenerated = "ziarno.ai_generated";

    /// <summary>Resolution of the generated video clip in <c>AdditionalProperties</c> (for example <c>360p</c>, <c>720p</c>).</summary>
    public const string VideoResolution = "ziarno.video_resolution";

    /// <summary>Duration of the generated video clip in seconds in <c>AdditionalProperties</c> (<c>int</c>).</summary>
    public const string VideoDurationSeconds = "ziarno.video_duration_seconds";

    /// <summary>Whether the video clip was ordered with audio (<c>AdditionalCounts</c>: 1 = yes, 0 = no; per-second Veo pricing).</summary>
    public const string VideoWithAudio = "video_with_audio";

    /// <summary>
    /// Conversation compaction in the <c>AdditionalProperties</c> of the response (read it with <see cref="ZiarnoExtensions.GetCompaction"/>):
    /// <c>bool</c>, whether the request was sent with a summary. Related keys: token estimate before and after, number of summarized messages,
    /// summarizing calls and their cost, summary error. Present only in tasks with <c>Compaction</c>.
    /// </summary>
    public const string CompactionApplied = "ziarno.compaction";

    /// <summary>Token estimate of the request before compaction (<c>long</c>, <see cref="Compaction.CompactionTokens"/>).</summary>
    public const string CompactionTokensBefore = "ziarno.compaction.tokens_before";

    /// <summary>Token estimate of the request after compaction (<c>long</c>).</summary>
    public const string CompactionTokensAfter = "ziarno.compaction.tokens_after";

    /// <summary>How many conversation messages the summary replaced (<c>int</c>).</summary>
    public const string CompactionSummarizedMessages = "ziarno.compaction.summarized_messages";

    /// <summary>How many summarizing calls this call made (<c>int</c>; 0 means the summary came from the store).</summary>
    public const string CompactionSummaryCalls = "ziarno.compaction.summary_calls";

    /// <summary>Cost of the summarizing calls made by this call (<c>decimal</c>, a part of <c>GetCost()</c>).</summary>
    public const string CompactionSummaryCost = "ziarno.compaction.summary_cost";

    public const string CompactionSummaryCurrency = "ziarno.compaction.summary_currency";

    /// <summary>
    /// The summary of the current step is being computed in the background (<c>true</c>); the request was sent with the last stored step or
    /// with the full history.
    /// </summary>
    public const string CompactionPending = "ziarno.compaction.pending";

    /// <summary>Kind of the summary error (text); the request was then sent with the previous state.</summary>
    public const string CompactionError = "ziarno.compaction.error";

    /// <summary>Marks the summary message in a request after compaction (<c>ChatMessage.AdditionalProperties</c>, value <c>"true"</c>).</summary>
    public const string CompactionSummary = "ziarno.compaction_summary";

    /// <summary>
    /// How many tokens the reasoning in an assistant message had (<c>ChatMessage.AdditionalProperties</c>, a number). Claude returns its text
    /// empty or shortened but counts all of it as input in the following turns; without this number the conversation estimate would be too low.
    /// </summary>
    public const string ReasoningTokens = "ziarno.reasoning_tokens";

    /// <summary>
    /// How many tokens the results of tools that ran at the provider (Claude's web search) take in the following turns, as an estimate from their
    /// length (<c>ChatMessage.AdditionalProperties</c>, a number). They are not in the visible contents, but they go back with the message.
    /// </summary>
    public const string ServerToolResultTokens = "ziarno.server_tool_result_tokens";

    /// <summary>Default task when the code gives no name.</summary>
    public const string DefaultTask = "default";

    /// <summary>Default embedding model.</summary>
    public const string DefaultEmbeddings = "default";
}

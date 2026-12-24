using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Ziarno.Anthropic;

/// <summary>Behavior on a 400 about the size of the strict schema grammar (<c>Settings:StrictGrammarTooLarge</c>).</summary>
internal enum StrictGrammarMode
{
    /// <summary>
    /// Default: retry with a smaller set of strict tools (at most <see cref="AnthropicStrictGrammar.MaxRetries"/> times, and finally without
    /// the response schema), remembered for this tool set in the process and in the conversation history.
    /// </summary>
    Recover,

    /// <summary>No retries: <see cref="LlmException"/> with the code <see cref="LlmException.StrictGrammarTooLargeCode"/> and the names of the strict tools.</summary>
    Fail,
}

/// <summary>
/// Size of the strict schema grammar at Anthropic. The API compiles structured outputs and tools with <c>strict: true</c> into one grammar
/// per request; besides the explicit limits (20 strict tools, 24 optional fields, 16 fields with a union) it has internal ones: a 400 "The
/// compiled grammar is too large" (after about 0.2–1 s) or "Schema is too complex." (after compilation, about 10 s on Haiku and up to
/// about 30 s on Sonnet). Measured in November 2026 on Haiku 5.5 and Sonnet 5.5 (same thresholds): 18 tools with 3 text fields each pass,
/// 19 give "too complex", 20 give "too large"; one tool without strict next to those 18 also gives "too complex". The boundary depends on
/// the number of fields, their shape (a field with a nested object costs less than a flat one) and the tools without strict, so an estimate
/// before sending would often be wrong. <see cref="Weight"/> is used only for ordering and for halving the set after a rejection.
/// </summary>
internal static class AnthropicStrictGrammar
{
    /// <summary>
    /// Marker on an assistant message (<c>AdditionalProperties</c>): <c>{fingerprint}:{budget}</c>, the strict set reduced after a 400
    /// in this conversation. Later turns (also in another process, once the thread is saved) send the same set, so the request prefix stays
    /// constant (cache, reasoning signatures) and there is no further rejection.
    /// </summary>
    public const string BudgetKey = "ziarno.anthropic.strict_budget";

    /// <summary>
    /// Maximum number of retries that reduce the strict tool set in one request: half the weight (not less than the weight of the priority
    /// tools), half of that, no strict tools; then one more without the response schema when the request has one (at most 4 in total).
    /// </summary>
    public const int MaxRetries = 3;

    /// <summary>Budget in memory and in the marker: no strict tools and no response schema (the format is sent as an instruction).</summary>
    public const int NoStrictNoFormat = -1;

    /// <summary>Maximum number of sets remembered by one client (dynamic catalogs do not fill up memory).</summary>
    public const int MaxRemembered = 1024;

    /// <summary>Reads the setting: empty means <see cref="StrictGrammarMode.Recover"/>; case-insensitive.</summary>
    public static bool TryParse(string? value, out StrictGrammarMode mode)
    {
        mode = StrictGrammarMode.Recover;
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "" or "recover":
                return true;
            case "fail":
                mode = StrictGrammarMode.Fail;
                return true;
            default:
                return false;
        }
    }

    public static StrictGrammarMode ParseOrDefault(string? value) => TryParse(value, out var mode) ? mode : StrictGrammarMode.Recover;

    /// <summary>Mode of a call: <see cref="ZiarnoKeys.StrictGrammarTooLarge"/> from the options, or the provider's mode when it is missing or unreadable.</summary>
    public static StrictGrammarMode Resolve(ChatOptions? options, StrictGrammarMode configured) =>
        options?.AdditionalProperties?.TryGetValue(ZiarnoKeys.StrictGrammarTooLarge, out var raw) == true
        && AnthropicRequest.AsString(raw) is { } text && !string.IsNullOrWhiteSpace(text) && TryParse(text, out var mode)
            ? mode
            : configured;

    /// <summary>
    /// Whether a 400 message is a strict grammar rejection: size ("compiled grammar is too large"), complexity ("Schema is too complex") or
    /// the explicit API limits (fields with a union, optional fields, number of strict tools); all of them go away once the strict set is
    /// reduced.
    /// </summary>
    public static bool IsGrammarMessage(string? message) =>
        message is not null
        && (message.Contains("compiled grammar is too large", StringComparison.OrdinalIgnoreCase)
            || message.Contains("schema is too complex", StringComparison.OrdinalIgnoreCase)
            || message.Contains("too complex for compilation", StringComparison.OrdinalIgnoreCase)
            || message.Contains("too many parameters with union types", StringComparison.OrdinalIgnoreCase)
            || message.Contains("too many optional parameters", StringComparison.OrdinalIgnoreCase)
            || message.Contains("too many strict tools", StringComparison.OrdinalIgnoreCase));

    public static bool IsRejected(LlmException error) =>
        error.StatusCode == 400 && error.ProviderCode == LlmException.StrictGrammarTooLargeCode;

    /// <summary>
    /// Approximate weight of a strict schema in the grammar: 2 × the number of fields (<c>properties</c> entries at every level, also in array
    /// items) + the number of fields with a union − 2, at least 1. For flat tools, measurements put the boundary at about 72–74 for the sum of
    /// a request (18 × 3 fields = 72 passes, 19 × 3 = 76 does not), but nested objects and tools without strict shift it. The weight
    /// therefore decides only the order (smaller schemas first) and half of the set after a rejection, not a threshold before sending. The
    /// minimum is 1 because every tool costs something and half the budget must always remove part of the set, also for single-field tools.
    /// </summary>
    public static int Weight(JsonNode? schema)
    {
        var complexity = AnthropicRequest.Complexity(schema);
        return Math.Max(1, (2 * Properties(schema)) + complexity.Unions - 2);
    }

    /// <summary>Number of schema fields at all levels (as in <see cref="AnthropicRequest.Complexity"/>).</summary>
    internal static int Properties(JsonNode? node)
    {
        var count = 0;
        Walk(node);
        return count;

        void Walk(JsonNode? current)
        {
            switch (current)
            {
                case JsonObject obj:
                    foreach (var (key, child) in obj)
                    {
                        if (key == "properties" && child is JsonObject properties)
                        {
                            count += properties.Count;
                            foreach (var (_, property) in properties)
                            {
                                Walk(property);
                            }
                        }
                        else if (key is not ("enum" or "const" or "default" or "examples" or "required"))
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

    /// <summary>
    /// Weight budget of the next retry: half the weight of the rejected set, and 0 (no strict tools) in the last retry. When the rejected set
    /// contained other tools besides the priority ones and half does not fit all priority tools, the step uses only the priority tools, so
    /// everything outside the list is removed first; if that is rejected too, the next step is half the weight from before the "priority list
    /// only" step, i.e. the beginning of the list. The set is always a prefix of the priority order
    /// (<see cref="AnthropicRequest.RankStrictTools"/>), and every step is smaller than the rejected one.
    /// </summary>
    /// <param name="rejectedWeight">Weight of the strict set of the rejected request.</param>
    /// <param name="priorityWeight">Weight of the priority tools in that set.</param>
    /// <param name="halvingBase">Weight to take half of: normally <paramref name="rejectedWeight"/>, and after the "priority list only" step the
    /// weight of the set before it (a list rejected on its own loses strict from its end as if that step had not happened).</param>
    /// <param name="retry">Retry number (from 1).</param>
    /// <returns>The budget, and whether this is the "priority list only" step (the next one takes half of the same base).</returns>
    public static (int Budget, bool PriorityOnly) NextBudget(int rejectedWeight, int priorityWeight, int halvingBase, int retry)
    {
        if (retry >= MaxRetries)
        {
            return (0, false);
        }

        var step = halvingBase / 2;
        return priorityWeight < rejectedWeight && priorityWeight > step ? (priorityWeight, true) : (step, false);
    }

    /// <summary>
    /// Fingerprint of everything that selects the strict set: model, candidates in priority order (name and strict schema), strict response
    /// schema and count limit; 16 characters of SHA-256. The same tool catalog and options give the same fingerprint in every process.
    /// </summary>
    public static string Fingerprint(string model, IEnumerable<(string Name, JsonNode? Schema)> candidates, JsonNode? format, int limit)
    {
        var text = new StringBuilder();
        // Version 2 also separates the history per model, so a restriction does not carry over between models.
        text.Append("v2;m=").Append(model.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(model);
        text.Append(";l=").Append(limit.ToString(CultureInfo.InvariantCulture)).Append(";f=").Append(format?.ToJsonString() ?? "-");
        foreach (var (name, schema) in candidates)
        {
            text.Append(";t=").Append(name).Append(':').Append(schema?.ToJsonString() ?? "-");
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    /// <summary>Budget stored in the conversation history for this fingerprint (this provider's latest assistant message with a marker).</summary>
    public static int? BudgetFromHistory(IEnumerable<ChatMessage> messages, string provider, string fingerprint)
    {
        int? found = null;
        foreach (var message in messages)
        {
            if (message.Role == ChatRole.Assistant
                && message.AdditionalProperties?.TryGetValue(AnthropicRequest.ContentProviderKey, out var recorded) == true
                && string.Equals(AnthropicRequest.AsString(recorded), provider, StringComparison.OrdinalIgnoreCase)
                && message.AdditionalProperties.TryGetValue(BudgetKey, out var raw)
                && AnthropicRequest.AsString(raw) is { } value
                && TryParseMarker(value, out var markerFingerprint, out var budget)
                && string.Equals(markerFingerprint, fingerprint, StringComparison.Ordinal))
            {
                found = budget;
            }
        }

        return found;
    }

    public static string Marker(string fingerprint, int budget) => fingerprint + ":" + budget.ToString(CultureInfo.InvariantCulture);

    internal static bool TryParseMarker(string value, out string fingerprint, out int budget)
    {
        var separator = value.LastIndexOf(':');
        fingerprint = separator > 0 ? value[..separator] : "";
        budget = 0;
        return separator > 0 && int.TryParse(value[(separator + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out budget)
            && budget >= NoStrictNoFormat;
    }

    /// <summary>
    /// Hint added to the error (<c>Fail</c> mode or exhausted retries), without the words by which other rejections are recognized. Tools and
    /// response schema come from the first rejected request (the application's full set), the number of strict tools from the last one.
    /// </summary>
    public static string Hint(StrictGrammarMode mode, IReadOnlyCollection<string> firstStrict, bool format, int retries, int lastStrict) =>
        "The Anthropic API rejected the strict schema grammar of this request (an internal size limit that depends on the number of fields, the shape "
        + "of the schemas and all tools in the request). "
        + (mode == StrictGrammarMode.Fail
            ? "Settings:StrictGrammarTooLarge is set to Fail, so there were no retries. "
            : retries > 0
                ? $"Retries with a smaller strict set: {retries}, without success (strict tools in the last request: {lastStrict}). "
                : "Recover mode had nothing to reduce (no strict tools and no response schema, or the continuation of a long turn). ")
        + (firstStrict.Count > 0
            ? $"Strict tools in the first rejected request ({firstStrict.Count}): {string.Join(", ", firstStrict)}. "
            : "The first rejected request had no strict tools. ")
        + (format ? "The request also had a response schema (structured output). " : "")
        + "Solutions: the provider's Settings:StrictGrammarTooLarge = Recover (default), fewer strict tools (Settings:MaxStrictTools, "
        + "ZiarnoKeys.StrictToolPriority only for write tools), simpler schemas (fewer fields, no nullable fields) or fewer tools "
        + "in the conversation.";
}

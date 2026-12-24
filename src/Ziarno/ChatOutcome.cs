using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Ziarno;

/// <summary>
/// Unambiguous classification of a chat model response, consistent across all Ziarno providers
/// (OpenAI/Azure Responses, OpenAICompatible, Anthropic Messages, Google Gemini, Ollama).
/// </summary>
public enum ChatOutcomeKind
{
    /// <summary>The model returned a complete response (non-empty text or multimodal content).</summary>
    Completed = 0,

    /// <summary>The response was truncated by the output limit (<see cref="ChatFinishReason.Length"/>).</summary>
    Truncated = 1,

    /// <summary>The model explicitly refused to answer (<see cref="ZiarnoKeys.Refusal"/> or Anthropic <c>stop_reason: refusal</c>).</summary>
    Refused = 2,

    /// <summary>The provider's content filter stopped the response or the request (<see cref="ChatFinishReason.ContentFilter"/>).</summary>
    ContentFiltered = 3,

    /// <summary>The last assistant message is waiting for tool calls to be executed or for a proposed write to be approved.</summary>
    ToolCallsPending = 4,

    /// <summary>Normal completion without response content (for example reasoning only, or an empty message).</summary>
    Empty = 5,
}

/// <summary>
/// Extensions that classify chat responses (truncation, refusal, content filter, empty turn) and safely trim a truncated
/// statement to the last complete sentence, taking Polish abbreviations into account.
/// </summary>
public static class ChatOutcomeExtensions
{
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        // Polish legal, business, editorial and measurement abbreviations
        "art", "ust", "pkt", "ppkt", "lit", "par", "poz", "nr", "dz", "dz.u", "u", "r", "w", "np", "tj", "tzw", "itp", "itd",
        "m.in", "in", "ws", "ds", "ul", "al", "pl", "os", "str", "s", "k", "t", "z", "tys", "mln", "mld",
        "sp", "o.o", "o", "s.a", "s.c", "s.j", "s.k", "prof", "dr", "mgr", "inż", "inz", "hab", "lek", "adw", "r.pr",
        "godz", "min", "sek", "zł", "zl", "gr", "ok", "wg", "dot", "zw", "por", "zob", "cdn", "ew", "tel", "fax",
        "dn", "ur", "zm", "wyd", "red", "tłum", "tlum", "rys", "tab", "zał", "zal", "rozdz",
        "k.p.c", "k.c", "k.k", "k.p", "k.s.h", "k.p.a", "k.r.o", "k.k.w", "k.w", "k.k.s",
        "p.n.e", "n.e", "n.p.m", "m.st", "j.w", "b.r", "p.o", "ś.p", "s.p", "o.p", "p.s",
        // Common English abbreviations
        "e.g", "i.e", "etc", "vs", "mr", "mrs", "ms", "st", "no", "fig", "inc", "ltd", "corp", "vol", "pp",
        "u.s", "u.k", "ph.d", "a.m", "p.m",
    };

    private static readonly HashSet<string> ClosingCapableAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "itd", "itp", "etc", "r", "o.o", "s.a", "s.c", "s.j", "s.k", "inc", "ltd", "corp",
        "zł", "zl", "gr", "tys", "mln", "mld", "cdn",
        "k.p.c", "k.c", "k.k", "k.p", "k.s.h", "k.p.a", "k.r.o", "k.k.w", "k.w", "k.k.s",
        "p.n.e", "n.e", "n.p.m", "j.w", "b.r", "a.m", "p.m", "u.s", "u.k", "ph.d",
    };

    /// <summary>
    /// Classifies a chat response from Ziarno and MEAI signals (the last assistant message in a multi-round tool turn,
    /// <see cref="ChatResponse.FinishReason"/>, <see cref="ZiarnoKeys.Refusal"/> and <see cref="ContentFilterDetails"/>).
    /// It does not carry over filter blocks or refusals from earlier tool rounds, and it ignores non-blocking filter ratings and tool calls
    /// marked as <see cref="FunctionCallContent.InformationalOnly"/> or already resolved by a result.
    /// </summary>
    public static ChatOutcomeKind ClassifyOutcome(this ChatResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        var (lastAssistant, lastAssistantIndex) = FindLastAssistantMessage(response);
        var filter = ResolveContentFilter(response, lastAssistant);

        // 1. An explicit model refusal takes precedence over ContentFiltered (Anthropic maps stop_reason: refusal to ContentFilter + BlockReason = "refusal").
        if (HasRefusalFlag(response.AdditionalProperties)
            || (lastAssistant is not null
                ? HasRefusalFlag(lastAssistant.AdditionalProperties)
                : AnyMessageHasRefusalFlag(response.Messages))
            || string.Equals(filter?.BlockReason, "refusal", StringComparison.OrdinalIgnoreCase))
        {
            return ChatOutcomeKind.Refused;
        }

        // 2. The provider's content filter (Azure streaming content_filters, Gemini SAFETY/PROHIBITED_CONTENT and so on);
        //    non-blocking ratings (all Filtered == false and no BlockReason) do not override Completed/Truncated.
        if (response.FinishReason == ChatFinishReason.ContentFilter || IsBlockingFilter(filter))
        {
            return ChatOutcomeKind.ContentFiltered;
        }

        // 3. Truncation by the output token limit.
        if (response.FinishReason == ChatFinishReason.Length)
        {
            return ChatOutcomeKind.Truncated;
        }

        // 4. Pending tool calls or proposed writes (only from the last assistant message;
        //    InformationalOnly calls and calls already resolved by a later FunctionResultContent are not pending).
        if (lastAssistant is not null)
        {
            var resolvedCallIds = CollectResolvedCallIdsAfter(response.Messages, lastAssistantIndex);
            if (HasPendingToolAction(lastAssistant.Contents, resolvedCallIds))
            {
                return ChatOutcomeKind.ToolCallsPending;
            }

            if (response.FinishReason == ChatFinishReason.ToolCalls && !HasAnyToolCallContent(lastAssistant.Contents))
            {
                return ChatOutcomeKind.ToolCallsPending;
            }

            return HasAnswerContent(lastAssistant.Contents) ? ChatOutcomeKind.Completed : ChatOutcomeKind.Empty;
        }

        // When the response has no explicit message with the Assistant role (for example one built by hand in a test): pending tools first, then content.
        if (response.FinishReason == ChatFinishReason.ToolCalls)
        {
            return ChatOutcomeKind.ToolCallsPending;
        }

        for (var i = 0; i < response.Messages.Count; i++)
        {
            var resolvedAfter = CollectResolvedCallIdsAfter(response.Messages, i);
            if (HasPendingToolAction(response.Messages[i].Contents, resolvedAfter))
            {
                return ChatOutcomeKind.ToolCallsPending;
            }
        }

        for (var i = 0; i < response.Messages.Count; i++)
        {
            if (HasAnswerContent(response.Messages[i].Contents))
            {
                return ChatOutcomeKind.Completed;
            }
        }

        return ChatOutcomeKind.Empty;
    }

    /// <summary>Whether the model explicitly refused to answer (<see cref="ChatOutcomeKind.Refused"/>).</summary>
    public static bool IsRefusal(this ChatResponse response) => ClassifyOutcome(response) == ChatOutcomeKind.Refused;

    /// <summary>Whether the response was truncated by the output limit (<see cref="ChatOutcomeKind.Truncated"/>).</summary>
    public static bool IsTruncated(this ChatResponse response) => ClassifyOutcome(response) == ChatOutcomeKind.Truncated;

    /// <summary>
    /// Returns the text of the last assistant message (in a multi-round tool turn, without concatenating the preambles of earlier rounds).
    /// If the response was truncated (<see cref="ChatOutcomeKind.Truncated"/>), safely trims it to the last complete sentence
    /// using <see cref="TrimToCompleteSentence"/>.
    /// </summary>
    public static string GetCompleteText(this ChatResponse response, int minRetainedChars = 0)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentOutOfRangeException.ThrowIfNegative(minRetainedChars);
        var (lastAssistant, _) = FindLastAssistantMessage(response);
        var text = lastAssistant is not null ? ExtractMessageText(lastAssistant) : (response.Text ?? "");
        return ClassifyOutcome(response) == ChatOutcomeKind.Truncated
            ? TrimToCompleteSentence(text, minRetainedChars)
            : text;
    }

    /// <summary>
    /// Safely trims truncated model text to the end of the last complete sentence (<c>.</c>, <c>!</c>, <c>?</c>, <c>…</c>
    /// with an optional closing quotation mark or bracket), without cutting after typical Polish and English abbreviations
    /// (<c>art.</c>, <c>ust.</c>, <c>pkt.</c>, <c>k.p.c.</c>, <c>r.</c>, <c>np.</c>, <c>m.in.</c>, <c>sp. z o.o.</c>, <c>dr.</c>…),
    /// initials (<c>J. Kowalski</c>, <c>A.B. Nowak</c>), decimal numbers, a cut-off ellipsis (<c>..</c>),
    /// list markers (also indented) or ordinal numbers before a lowercase letter (<c>28. listopada</c>).
    /// If the text has no earlier sentence boundary, or trimming would shorten it below <paramref name="minRetainedChars"/>,
    /// returns the text unchanged except for trimmed trailing whitespace.
    /// </summary>
    public static string TrimToCompleteSentence(string? text, int minRetainedChars = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minRetainedChars);
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var trimmed = text.TrimEnd();
        if (trimmed.Length == 0)
        {
            return "";
        }

        // Search from the end for the last real sentence boundary (including the end of the text if it already ends with a complete sentence).
        for (var punctIdx = trimmed.Length - 1; punctIdx >= 0; punctIdx--)
        {
            // Go back over closing characters after the final punctuation (quotation marks, brackets, emphasis). The whole run is passed once:
            // a boundary can only stand after its last character.
            var afterEnd = punctIdx + 1;
            while (punctIdx >= 0 && IsClosingWrapper(trimmed[punctIdx]))
            {
                punctIdx--;
            }

            if (punctIdx < 0 || !IsSentenceTerminator(trimmed[punctIdx]))
            {
                continue;
            }

            // A sentence boundary requires the end of the string or whitespace after the closing character.
            if (afterEnd < trimmed.Length && !char.IsWhiteSpace(trimmed[afterEnd]))
            {
                continue;
            }

            // For the ASCII ellipsis "...", only the last period counts as the end (never cut at ".." in the middle).
            if (trimmed[punctIdx] == '.' && punctIdx + 1 < trimmed.Length && trimmed[punctIdx + 1] == '.')
            {
                continue;
            }

            // Check that the period does not belong to an abbreviation, a cut-off "..", a URL/path, an ordinal number before a lowercase letter or an initial.
            if (trimmed[punctIdx] == '.' && IsNonSentencePeriod(trimmed, punctIdx, afterEnd))
            {
                continue;
            }

            var candidateLength = afterEnd;
            if (candidateLength < minRetainedChars)
            {
                return trimmed;
            }

            return trimmed[..candidateLength].TrimEnd();
        }

        return trimmed;
    }

    internal static bool IsSentenceTerminator(char ch) => ch is '.' or '!' or '?' or '…';

    internal static bool IsClosingWrapper(char ch) => ch is '"' or '”' or '»' or '«' or '\'' or '’' or ')' or ']' or '*' or '_';

    internal static bool IsNonSentencePeriod(string text, int dotIdx, int afterEnd)
    {
        if (dotIdx == 0)
        {
            return true;
        }

        var prev = text[dotIdx - 1];

        // A run of periods: a full ASCII ellipsis ("...") is a complete ending; a cut-off ".." is NOT a sentence boundary.
        if (prev == '.')
        {
            return !(dotIdx >= 2 && text[dotIdx - 2] == '.');
        }

        // A lone period after whitespace (" .") does not end a sentence.
        if (char.IsWhiteSpace(prev))
        {
            return true;
        }

        // An ordinal number before a lowercase letter (as in Polish "28. listopada", "3. piętro") or a list marker at the start of a line (also indented: "\n  2. ").
        if (char.IsDigit(prev))
        {
            var nextNonSpace = NextNonWhitespace(text, afterEnd);
            if (nextNonSpace is { } next && char.IsLower(next))
            {
                return true;
            }

            var tokenStart = dotIdx - 1;
            while (tokenStart > 0 && char.IsDigit(text[tokenStart - 1]))
            {
                tokenStart--;
            }

            // Skip the line indentation (spaces/tabs) before the list item number.
            var lineStart = tokenStart;
            while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t')
            {
                lineStart--;
            }

            if (lineStart == 0 || text[lineStart - 1] is '\n' or '\r')
            {
                return true;
            }

            return false;
        }

        if (!char.IsLetter(prev))
        {
            return false;
        }

        // Extract the word before the period (also compound abbreviations such as "m.in", "o.o", "k.p.c", "dz.u", "e.g", "i.e", "s.a").
        var start = dotIdx - 1;
        while (start > 0 && (char.IsLetter(text[start - 1]) || text[start - 1] == '.'))
        {
            start--;
        }

        var nextChar = NextNonWhitespace(text, afterEnd);

        // Protects URLs and file paths (for example "https://example.com/a. and" or a cut-off "https://example.com/index.").
        if (start > 0 && IsUrlOrPathPrefix(text, start))
        {
            if (nextChar is { } c && char.IsLower(c))
            {
                return true;
            }

            if (text[start - 1] == '/' && nextChar is null)
            {
                return true;
            }
        }

        var token = text[start..dotIdx].TrimStart('.');
        if (token.Length == 0)
        {
            return false;
        }

        if (Abbreviations.Contains(token))
        {
            // At the end of the text, only abbreviations that can close a sentence ("itd.", "r.", "k.p.c.", "o.o."...) are a complete ending;
            // all opening abbreviations ("art.", "m.in.", "sp.", "godz.", "dr."...) indicate truncation in the middle of a phrase.
            if (nextChar is null)
            {
                return !ClosingCapableAbbreviations.Contains(token);
            }

            if (char.IsUpper(nextChar.Value) && ClosingCapableAbbreviations.Contains(token))
            {
                return false;
            }

            return true;
        }

        // Structural rule for unrecognized multi-part abbreviations with inner periods (for example "a.b.", "n.t.", "A.B."):
        if (token.Contains('.', StringComparison.Ordinal) && IsShortDottedToken(token, out var allSingleUpper))
        {
            if (allSingleUpper && nextChar is not null)
            {
                return true;
            }

            if (nextChar is { } c && char.IsLower(c))
            {
                return true;
            }
        }

        // A single capital letter of an initial before a word (for example "J. Kowalski"): do not cut before the next word.
        if (token.Length == 1 && char.IsUpper(token[0]) && nextChar is not null)
        {
            return true;
        }

        return false;
    }

    private static bool IsUrlOrPathPrefix(string text, int tokenStart)
    {
        if (text[tokenStart - 1] is '/' or ':')
        {
            return true;
        }

        var wordStart = tokenStart;
        while (wordStart > 0 && !char.IsWhiteSpace(text[wordStart - 1]))
        {
            wordStart--;
        }

        var span = text.AsSpan(wordStart, tokenStart - wordStart);
        return span.Contains("://", StringComparison.Ordinal) || span.Contains('/');
    }

    private static bool IsShortDottedToken(string token, out bool allSingleUpper)
    {
        allSingleUpper = true;
        var segmentLen = 0;
        var segments = 0;
        for (var i = 0; i <= token.Length; i++)
        {
            if (i == token.Length || token[i] == '.')
            {
                if (segmentLen is < 1 or > 3)
                {
                    allSingleUpper = false;
                    return false;
                }

                if (segmentLen != 1 || !char.IsUpper(token[i - 1]))
                {
                    allSingleUpper = false;
                }

                segments++;
                segmentLen = 0;
            }
            else if (char.IsLetter(token[i]))
            {
                segmentLen++;
            }
            else
            {
                allSingleUpper = false;
                return false;
            }
        }

        return segments >= 2;
    }

    private static char? NextNonWhitespace(string text, int fromIndex)
    {
        for (var i = fromIndex; i < text.Length; i++)
        {
            if (!char.IsWhiteSpace(text[i]))
            {
                return text[i];
            }
        }

        return null;
    }

    private static (ChatMessage? Message, int Index) FindLastAssistantMessage(ChatResponse response)
    {
        for (var i = response.Messages.Count - 1; i >= 0; i--)
        {
            if (response.Messages[i].Role == ChatRole.Assistant)
            {
                return (response.Messages[i], i);
            }
        }

        return (null, -1);
    }

    private static ContentFilterDetails? ResolveContentFilter(ChatResponse response, ChatMessage? lastAssistant)
    {
        if (ReadContentFilter(response.AdditionalProperties) is { } own)
        {
            return own;
        }

        if (lastAssistant is not null)
        {
            return ContentFilterDetails.From(lastAssistant);
        }

        for (var i = response.Messages.Count - 1; i >= 0; i--)
        {
            if (ContentFilterDetails.From(response.Messages[i]) is { } details)
            {
                return details;
            }
        }

        return null;
    }

    private static ContentFilterDetails? ReadContentFilter(AdditionalPropertiesDictionary? properties) =>
        properties?.TryGetValue(ZiarnoKeys.ContentFilter, out var value) != true ? null
        : value switch
        {
            string json => ContentFilterDetails.FromJson(json),
            JsonElement { ValueKind: JsonValueKind.String } element => ContentFilterDetails.FromJson(element.GetString()),
            _ => null,
        };

    private static bool IsBlockingFilter(ContentFilterDetails? filter) =>
        filter is not null && (filter.Filtered.Count > 0 || !string.IsNullOrWhiteSpace(filter.BlockReason));

    private static HashSet<string>? CollectResolvedCallIdsAfter(IList<ChatMessage> messages, int messageIndex)
    {
        HashSet<string>? resolved = null;
        for (var i = messageIndex + 1; i < messages.Count; i++)
        {
            var contents = messages[i].Contents;
            for (var j = 0; j < contents.Count; j++)
            {
                if (contents[j] is FunctionResultContent result && !string.IsNullOrEmpty(result.CallId))
                {
                    (resolved ??= new HashSet<string>(StringComparer.Ordinal)).Add(result.CallId);
                }
            }
        }

        return resolved;
    }

    private static bool HasAnyToolCallContent(IList<AIContent> contents)
    {
        for (var i = 0; i < contents.Count; i++)
        {
            if (contents[i] is FunctionCallContent or ToolApprovalRequestContent)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPendingToolAction(IList<AIContent> contents, HashSet<string>? resolvedCallIds)
    {
        for (var i = 0; i < contents.Count; i++)
        {
            switch (contents[i])
            {
                case ToolApprovalRequestContent:
                    return true;
                case FunctionCallContent call when !call.InformationalOnly:
                    if (string.IsNullOrEmpty(call.CallId) || resolvedCallIds is null || !resolvedCallIds.Contains(call.CallId))
                    {
                        return true;
                    }
                    break;
            }
        }

        return false;
    }

    private static bool HasAnswerContent(IList<AIContent> contents)
    {
        for (var i = 0; i < contents.Count; i++)
        {
            switch (contents[i])
            {
                case TextContent text when !string.IsNullOrWhiteSpace(text.Text):
                case DataContent:
                case UriContent:
                case HostedFileContent:
                    return true;
            }
        }

        return false;
    }

    private static string ExtractMessageText(ChatMessage message)
    {
        StringBuilder? sb = null;
        string? single = null;
        var contents = message.Contents;
        for (var i = 0; i < contents.Count; i++)
        {
            if (contents[i] is TextContent text && !string.IsNullOrEmpty(text.Text))
            {
                if (single is null && sb is null)
                {
                    single = text.Text;
                }
                else
                {
                    sb ??= new StringBuilder(single);
                    sb.Append(text.Text);
                }
            }
        }

        return sb?.ToString() ?? single ?? "";
    }

    private static bool AnyMessageHasRefusalFlag(IList<ChatMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            if (HasRefusalFlag(messages[i].AdditionalProperties))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRefusalFlag(AdditionalPropertiesDictionary? properties)
    {
        if (properties is null || !properties.TryGetValue(ZiarnoKeys.Refusal, out var raw) || raw is null)
        {
            return false;
        }

        return raw switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.String } el => string.Equals(el.GetString()?.Trim(), "true", StringComparison.OrdinalIgnoreCase),
            string s => string.Equals(s.Trim(), "true", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }
}

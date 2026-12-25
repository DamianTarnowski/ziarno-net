using System.Text;
using System.Text.RegularExpressions;
using Ziarno.Tools;

namespace Ziarno;

/// <summary>
/// Settings for cleaning the answer text before speech synthesis (<see cref="SpeechText.ToSpeakable"/>).
/// </summary>
public sealed record SpeechTextOptions
{
    private readonly int? _maxChars;

    /// <summary>Default settings: remove Markdown syntax, code blocks, citations <c>[1]</c>/<c>[S1]</c> and bare URLs.</summary>
    public static SpeechTextOptions Default { get; } = new();

    /// <summary>Removes Markdown markup (headings, bullets, blockquotes, bold, links <c>[text](url)</c> → <c>text</c>, tables).</summary>
    public bool StripMarkdown { get; init; } = true;

    /// <summary>
    /// With <see cref="StripMarkdown"/> enabled: <c>true</c> removes whole fenced code blocks (<c>```...```</c>, <c>~~~...~~~</c>), so that
    /// the narrator does not read raw code; <c>false</c> removes only the fence markers and keeps the original content of the blocks.
    /// </summary>
    public bool DropCodeBlocks { get; init; } = true;

    /// <summary>Removes citation markers from RAG answers (e.g. <c>[1]</c>, <c>[S2]</c>, <c>[1, 2]</c>, <c>[1-3]</c>).</summary>
    public bool StripCitations { get; init; } = true;

    /// <summary>Removes bare URLs (<c>https://...</c>, <c>http://...</c>, <c>www....</c>) and keeps the sentence punctuation.</summary>
    public bool StripUrls { get; init; } = true;

    /// <summary>
    /// Optional upper limit of the result length (positive): longer text is cut at the last full sentence boundary (respecting Polish and
    /// English abbreviations) or at a word boundary with an ellipsis <c>…</c>.
    /// </summary>
    public int? MaxChars
    {
        get => _maxChars;
        init => _maxChars = value is null or > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(MaxChars), value, "The character limit must be positive.");
    }
}

/// <summary>
/// Prepares the text of a model's answer for reading aloud: cleaning Markdown, citations and bare URLs (<see cref="ToSpeakable"/>), and a
/// progressive split into chunks at sentence boundaries that respects Polish and English abbreviations
/// (<see cref="SplitSentences(string?, int, int)"/>), for a fast start of streaming speech synthesis.
/// </summary>
public static partial class SpeechText
{
    /// <summary>Default character limit of the first chunk in streaming synthesis (1–2 sentences, for the lowest time to first audio).</summary>
    public const int DefaultFirstChunkMaxChars = 220;

    /// <summary>Default character limit of subsequent chunks in streaming synthesis (fewer HTTP requests and more natural prosody).</summary>
    public const int DefaultSubsequentChunkMaxChars = 800;

    private const int RegexTimeoutMs = 500;
    private const string ProtectedTokenMark = "\uE000";
    private const string ProtectedTokenPrefix = ProtectedTokenMark + "ZSP";
    private const string ProtectedTokenSuffix = "\uE001";

    /// <summary>
    /// Turns a text answer (e.g. from chat or RAG) into clean text for a speech synthesizer: without raw Markdown, fenced code blocks, citation
    /// markers (<c>[1]</c>, <c>[S1]</c>) and bare URLs. Returns an empty string for <c>null</c> or for text with nothing to read aloud.
    /// </summary>
    public static string ToSpeakable(string? text, SpeechTextOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        // The timeout of an expression is wall clock time. On a busy server an ordinary text could exceed it, and the answer was not read aloud.
        return RegexRetry.Run((text, options: options ?? SpeechTextOptions.Default), static s => Clean(s.text, s.options));
    }

    private static string Clean(string text, SpeechTextOptions opt)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var protectedLiterals = new List<string>();

        if (opt.StripMarkdown)
        {
            // Private-use characters have no reading; without them no text can look like a token of a protected literal.
            normalized = normalized.Replace(ProtectedTokenMark, "", StringComparison.Ordinal).Replace(ProtectedTokenSuffix, "", StringComparison.Ordinal);
            normalized = StripFencedCodeBlocks(normalized, opt.DropCodeBlocks, protectedLiterals);
            normalized = ProtectInlineCodeSpans(normalized, protectedLiterals);
            normalized = ReplaceMarkdownLinksAndImages(normalized, opt.StripCitations);
            normalized = StripMarkdownLinesAndEmphasis(normalized);
        }

        if (opt.StripCitations)
        {
            normalized = StripCitations(normalized);
        }

        if (opt.StripUrls)
        {
            normalized = StripBareUrls(normalized);
        }

        if (protectedLiterals.Count > 0)
        {
            normalized = RestoreProtectedTokens(normalized, protectedLiterals);
        }

        var cleaned = NormalizeWhitespace(normalized);
        if (cleaned.Length == 0)
        {
            return "";
        }

        if (opt.MaxChars is int maxChars && cleaned.Length > maxChars)
        {
            return TruncateToMax(cleaned, maxChars);
        }

        return cleaned;
    }

    /// <summary>
    /// Splits text into chunks of at most <paramref name="maxChars"/> characters at sentence and paragraph boundaries (respecting the
    /// abbreviations from <see cref="ChatOutcomeExtensions"/>, e.g. the Polish <c>art.</c>, <c>ust.</c>, <c>k.p.c.</c>, <c>m.in.</c>, <c>sp. z o.o.</c>).
    /// </summary>
    public static IReadOnlyList<string> SplitSentences(string? text, int maxChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxChars, 0);
        return SplitSentences(text, maxChars, maxChars);
    }

    /// <summary>
    /// Progressively splits text into chunks at sentence boundaries: the first chunk has a smaller limit
    /// (<paramref name="firstChunkMaxChars"/>) so that playback starts quickly, and the following ones a larger limit
    /// (<paramref name="subsequentChunkMaxChars"/>) for a natural sound and fewer provider requests. A single sentence longer than the limit
    /// is split at clause boundaries (<c>;</c>, <c>:</c>, <c>—</c>, <c>,</c>), at words, or at a hard limit that never splits a UTF-16
    /// surrogate pair.
    /// </summary>
    public static IReadOnlyList<string> SplitSentences(
        string? text,
        int firstChunkMaxChars = DefaultFirstChunkMaxChars,
        int subsequentChunkMaxChars = DefaultSubsequentChunkMaxChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(firstChunkMaxChars, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(subsequentChunkMaxChars, 0);

        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        if (normalized.Length == 0)
        {
            return [];
        }

        var units = SegmentIntoUnits(normalized);
        var chunks = new List<string>();
        var current = new StringBuilder();

        int CurrentLimit() => chunks.Count == 0 ? firstChunkMaxChars : subsequentChunkMaxChars;

        void FlushCurrent()
        {
            if (current.Length > 0)
            {
                var emitted = current.ToString().Trim();
                if (emitted.Length > 0)
                {
                    chunks.Add(emitted);
                }

                current.Clear();
            }
        }

        foreach (var (unit, separatorBefore) in units)
        {
            var separator = current.Length == 0 ? "" : separatorBefore;
            var limit = CurrentLimit();

            if (current.Length > 0 && current.Length + separator.Length + unit.Length <= limit)
            {
                current.Append(separator).Append(unit);
                continue;
            }

            if (current.Length > 0)
            {
                FlushCurrent();
                limit = CurrentLimit();
            }

            if (unit.Length <= limit)
            {
                current.Append(unit);
                continue;
            }

            // A single sentence exceeds the current limit: cut it progressively (the first fragment at firstChunkMaxChars, the rest at
            // subsequentChunkMaxChars).
            var remaining = unit.AsSpan();
            while (remaining.Length > 0)
            {
                var pieceLimit = CurrentLimit();
                if (remaining.Length <= pieceLimit)
                {
                    current.Append(remaining);
                    break;
                }

                var cut = FindOversizedSplitPoint(remaining, pieceLimit);
                var head = remaining[..cut].TrimEnd();
                if (head.Length > 0)
                {
                    chunks.Add(head.ToString());
                }

                remaining = remaining[cut..].TrimStart();
            }
        }

        FlushCurrent();
        return chunks;
    }

    private static List<(string Text, string SeparatorBefore)> SegmentIntoUnits(string text)
    {
        var result = new List<(string, string)>();
        var paragraphs = ParagraphBreakRegex().Split(text);
        var firstOverall = true;

        for (var p = 0; p < paragraphs.Length; p++)
        {
            var paragraph = paragraphs[p].Trim();
            if (paragraph.Length == 0)
            {
                continue;
            }

            // Separate lines (e.g. bullets after ToSpeakable) keep their line boundary, so that they are not joined into one long "sentence".
            var lines = paragraph.Split('\n');
            var firstInParagraph = true;
            for (var l = 0; l < lines.Length; l++)
            {
                var line = lines[l].Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                var sentences = SplitLineIntoSentences(line);
                for (var s = 0; s < sentences.Count; s++)
                {
                    var sep = firstOverall ? ""
                        : firstInParagraph && s == 0 ? "\n\n"
                        : s == 0 ? "\n"
                        : " ";
                    result.Add((sentences[s], sep));
                    firstOverall = false;
                }

                firstInParagraph = false;
            }
        }

        return result;
    }

    private static List<string> SplitLineIntoSentences(string line)
    {
        var sentences = new List<string>();
        var start = 0;
        var length = line.Length;

        for (var i = 0; i < length; i++)
        {
            var ch = line[i];
            if (!ChatOutcomeExtensions.IsSentenceTerminator(ch))
            {
                continue;
            }

            // For an ASCII ellipsis "..." only the last period is the boundary.
            if (ch == '.' && i + 1 < length && line[i + 1] == '.')
            {
                continue;
            }

            // Skip characters that close a quotation/parenthesis after the final punctuation.
            var end = i + 1;
            while (end < length && ChatOutcomeExtensions.IsClosingWrapper(line[end]))
            {
                end++;
            }

            // A sentence boundary requires the end of the line or whitespace after the closing characters.
            if (end < length && !char.IsWhiteSpace(line[end]))
            {
                continue;
            }

            if (ch == '.' && ChatOutcomeExtensions.IsNonSentencePeriod(line, i, end))
            {
                continue;
            }

            var sentence = line[start..end].Trim();
            if (sentence.Length > 0)
            {
                sentences.Add(sentence);
            }

            while (end < length && char.IsWhiteSpace(line[end]))
            {
                end++;
            }

            start = end;
            i = end - 1;
        }

        if (start < length)
        {
            var tail = line[start..].Trim();
            if (tail.Length > 0)
            {
                sentences.Add(tail);
            }
        }

        return sentences;
    }

    private static int FindOversizedSplitPoint(ReadOnlySpan<char> text, int maxChars)
    {
        var safeMax = SafeCutIndex(text, maxChars);
        var minPreferred = Math.Max(1, safeMax / 2);

        // 1. Prefer a clause boundary (semicolon, colon, dash, comma) followed by whitespace.
        for (var i = safeMax - 1; i >= minPreferred; i--)
        {
            if (text[i] is ';' or ':' or '—' or '–' or ',' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]))
            {
                return i + 1;
            }
        }

        // 2. The last whitespace within the limit (including exactly at safeMax, when a word ends at the boundary). A space between digits
        // ("12 500 zł", also a non-breaking one) only when there is no other, because otherwise two numbers are read out.
        var betweenDigits = 0;
        for (var i = safeMax; i >= 1; i--)
        {
            if (i >= text.Length || !char.IsWhiteSpace(text[i]))
            {
                continue;
            }

            if (i + 1 < text.Length && char.IsDigit(text[i - 1]) && char.IsDigit(text[i + 1]))
            {
                betweenDigits = Math.Max(betweenDigits, i);
                continue;
            }

            return i;
        }

        if (betweenDigits > 0)
        {
            return betweenDigits;
        }

        // 3. A hard cut (e.g. a continuous token without spaces) that does not split a UTF-16 surrogate pair.
        return safeMax;
    }

    private static string TruncateToMax(string text, int maxChars)
    {
        var safeMax = SafeCutIndex(text, maxChars);
        var minSentenceLen = (maxChars + 1) / 2;

        // First look for the last real sentence boundary within the limit.
        var lastBoundary = FindLastSentenceBoundary(text, safeMax);
        if (lastBoundary >= minSentenceLen)
        {
            return text[..lastBoundary].TrimEnd();
        }

        if (maxChars == 1)
        {
            return text[..safeMax];
        }

        // Otherwise go back to the last word boundary and append an ellipsis (total ≤ maxChars).
        var bodyLimit = SafeCutIndex(text, maxChars - 1);
        if (bodyLimit >= maxChars)
        {
            // E.g. MaxChars = 2 with a leading surrogate pair (2 UTF-16 units): do not append "…", which would exceed the limit.
            return text[..safeMax];
        }

        var wordEnd = -1;
        var insideNumber = -1;
        for (var i = bodyLimit; i >= 1; i--)
        {
            if (i >= text.Length || !char.IsWhiteSpace(text[i]))
            {
                continue;
            }

            if (i + 1 < text.Length && char.IsDigit(text[i - 1]) && char.IsDigit(text[i + 1]))
            {
                insideNumber = Math.Max(insideNumber, i);   // "12 500 zł" cut here would be read as "12"
                continue;
            }

            wordEnd = i;
            break;
        }

        wordEnd = wordEnd > 0 ? wordEnd : insideNumber;

        if (wordEnd > 0)
        {
            var trimmed = text[..wordEnd].TrimEnd();
            if (trimmed.Length > 0 && trimmed.Length < maxChars)
            {
                return trimmed + "…";
            }
        }

        return text[..bodyLimit].TrimEnd() + "…";
    }

    private static int FindLastSentenceBoundary(string text, int maxEnd)
    {
        for (var punctIdx = maxEnd - 1; punctIdx >= 0; punctIdx--)
        {
            // The whole run of closing characters is passed once: a boundary can only stand after its last character.
            var afterEnd = punctIdx + 1;
            while (punctIdx >= 0 && ChatOutcomeExtensions.IsClosingWrapper(text[punctIdx]))
            {
                punctIdx--;
            }

            if (punctIdx < 0 || !ChatOutcomeExtensions.IsSentenceTerminator(text[punctIdx]))
            {
                continue;
            }

            if (afterEnd < text.Length && !char.IsWhiteSpace(text[afterEnd]))
            {
                continue;
            }

            if (text[punctIdx] == '.' && punctIdx + 1 < text.Length && text[punctIdx + 1] == '.')
            {
                continue;
            }

            if (text[punctIdx] == '.' && ChatOutcomeExtensions.IsNonSentencePeriod(text, punctIdx, afterEnd))
            {
                continue;
            }

            return afterEnd;
        }

        return -1;
    }

    private static int SafeCutIndex(ReadOnlySpan<char> text, int requested)
    {
        if (requested >= text.Length)
        {
            return text.Length;
        }

        if (requested <= 0)
        {
            return 0;
        }

        // Never split a UTF-16 surrogate pair (e.g. an emoji); with requested == 1 on a pair, take 2 characters to make progress.
        if (char.IsHighSurrogate(text[requested - 1]) && char.IsLowSurrogate(text[requested]))
        {
            return requested > 1 ? requested - 1 : Math.Min(text.Length, 2);
        }

        return requested;
    }

    private static string AddProtected(List<string> store, string literal)
    {
        var idx = store.Count;
        store.Add(literal);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{ProtectedTokenPrefix}{idx}{ProtectedTokenSuffix}");
    }

    private static string RestoreProtectedTokens(string text, List<string> store)
    {
        if (!text.Contains(ProtectedTokenPrefix, StringComparison.Ordinal))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var start = text.IndexOf(ProtectedTokenPrefix, i, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(text, i, text.Length - i);
                break;
            }

            sb.Append(text, i, start - i);
            var numStart = start + ProtectedTokenPrefix.Length;
            var end = text.IndexOf(ProtectedTokenSuffix, numStart, StringComparison.Ordinal);
            if (end > numStart
                && int.TryParse(text.AsSpan(numStart, end - numStart), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var idx)
                && idx >= 0 && idx < store.Count)
            {
                sb.Append(store[idx]);
                i = end + ProtectedTokenSuffix.Length;
            }
            else
            {
                sb.Append(text[start]);
                i = start + 1;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Linear scan of fenced code blocks (<c>```</c> / <c>~~~</c>, also indented with spaces/tabs in lists). When
    /// <paramref name="dropCodeBlocks"/> = <c>false</c>, the code content goes into protected tokens, so that the later Markdown/citation
    /// rules do not eat <c>#</c> comments or array indexes <c>[0]</c>.
    /// </summary>
    private static string StripFencedCodeBlocks(string text, bool dropCodeBlocks, List<string> protectedLiterals)
    {
        if (!text.Contains("```", StringComparison.Ordinal) && !text.Contains("~~~", StringComparison.Ordinal))
        {
            return text;
        }

        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        char fenceChar = '\0';
        var fenceLen = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (fenceChar == '\0')
            {
                if (TryParseFenceOpening(line, out var ch, out var len))
                {
                    fenceChar = ch;
                    fenceLen = len;
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(line);
            }
            else
            {
                if (IsFenceClosing(line, fenceChar, fenceLen))
                {
                    fenceChar = '\0';
                    fenceLen = 0;
                    continue;
                }

                if (!dropCodeBlocks)
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(AddProtected(protectedLiterals, line));
                }
            }
        }

        return sb.ToString();
    }

    private static bool TryParseFenceOpening(string line, out char fenceChar, out int fenceLen)
    {
        fenceChar = '\0';
        fenceLen = 0;
        var pos = 0;
        while (pos < line.Length && line[pos] is ' ' or '\t')
        {
            pos++;
        }

        if (pos >= line.Length || line[pos] is not ('`' or '~'))
        {
            return false;
        }

        var ch = line[pos];
        var len = 0;
        while (pos + len < line.Length && line[pos + len] == ch)
        {
            len++;
        }

        if (len < 3)
        {
            return false;
        }

        // Backticks in the info string mean inline code on one line, not an opening fence.
        if (ch == '`' && line.AsSpan(pos + len).Contains('`'))
        {
            return false;
        }

        fenceChar = ch;
        fenceLen = len;
        return true;
    }

    private static bool IsFenceClosing(string line, char fenceChar, int minLen)
    {
        var pos = 0;
        while (pos < line.Length && line[pos] is ' ' or '\t')
        {
            pos++;
        }

        var len = 0;
        while (pos + len < line.Length && line[pos + len] == fenceChar)
        {
            len++;
        }

        if (len < minLen)
        {
            return false;
        }

        for (var i = pos + len; i < line.Length; i++)
        {
            if (line[i] is not (' ' or '\t'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// O(N) replacement of inline code (<c>`x`</c>, <c>``a `b` c``</c>) with protected tokens, so that <c>`arr[0]`</c> and
    /// <c>`https://localhost`</c> are not eaten by the removal of citations, URLs or emphasis.
    /// </summary>
    private static string ProtectInlineCodeSpans(string text, List<string> protectedLiterals)
    {
        if (!text.Contains('`', StringComparison.Ordinal))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] != '`')
            {
                sb.Append(text[i++]);
                continue;
            }

            var ticks = 0;
            while (i + ticks < text.Length && text[i + ticks] == '`')
            {
                ticks++;
            }

            // Look for a matching closing run with exactly the same number of backticks within the line.
            var search = i + ticks;
            var closeStart = -1;
            while (search < text.Length && text[search] != '\n')
            {
                if (text[search] == '`')
                {
                    var run = 0;
                    while (search + run < text.Length && text[search + run] == '`')
                    {
                        run++;
                    }

                    if (run == ticks)
                    {
                        closeStart = search;
                        break;
                    }

                    search += run;
                }
                else
                {
                    search++;
                }
            }

            if (closeStart > i + ticks)
            {
                var inner = text[(i + ticks)..closeStart].Trim();
                if (inner.Length > 0)
                {
                    sb.Append(AddProtected(protectedLiterals, inner));
                }

                i = closeStart + ticks;
            }
            else
            {
                sb.Append(text, i, ticks);
                i += ticks;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// A footnote number as a link glued to the text (<c>15[1](url)</c>, <c>**20**[S2](url)</c>); without brackets it would merge with the
    /// number. A link after a space (<c>Invoice [123](url)</c>) is content and stays.
    /// </summary>
    private static bool IsGluedCitation(ReadOnlySpan<char> text, int linkStart, ReadOnlySpan<char> label)
    {
        var digits = label.Length > 1 && label[0] is 'S' or 's' ? label[1..] : label;
        if (digits.Length is 0 or > 3 || digits.ContainsAnyExceptInRange('0', '9'))
        {
            return false;
        }

        var before = linkStart - 1;
        while (before >= 0 && text[before] is '*' or '_')
        {
            before--;
        }

        // "art.[15](url)", "§[7](url)": the number of a unit of a legal act, not a footnote.
        return before >= 0 && !LegalUnitBefore().IsMatch(text.Slice(Math.Max(0, before - 8), before + 1 - Math.Max(0, before - 8)))
            && (char.IsLetterOrDigit(text[before]) || text[before] is '.' or ',' or ';' or '?' or '!' or ')' or '%' or '"' or '”' or '»');
    }

    // Polish abbreviations of legal units, pages, tables and the like.
    [GeneratedRegex(@"(?<!\p{L})(?:art|ust|pkt|lit|par|poz|nr|str|rozdz|zał|tab|rys)\.?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegalUnitBefore();

    /// <summary>
    /// Linear parser (O(N), without regex backtracking or recursion) of images <c>![alt](url)</c> and links <c>[label](url)</c>; handles nested
    /// parentheses in URLs (e.g. Wikipedia) and images inside links (<c>[![](img)](url)</c>).
    /// </summary>
    private static string ReplaceMarkdownLinksAndImages(string text, bool keepCitationBrackets)
    {
        var separator = text.IndexOf("](", StringComparison.Ordinal);
        if (separator < 0 || !text.Contains('[', StringComparison.Ordinal) || !text.AsSpan(separator + 2).Contains(')'))
        {
            return text;
        }

        var closing = MatchBrackets(text);
        var output = new char[text.Length];   // the text without the markup; a link is always longer than what remains of it
        var length = 0;
        var before = new char[text.Length];   // '[' or ' ' to insert before a character of the output; inserting at once would copy the label at every level
        var after = new bool[text.Length];    // whether ']' goes after the preceding character of the output
        var inserted = 0;
        var open = new Stack<OpenLink>();     // links whose label is being copied, the innermost on top
        var i = 0;
        while (true)
        {
            while (open.TryPeek(out var link) && i == link.LabelEnd)
            {
                open.Pop();
                CloseLink(link);
                i = link.UrlEnd + 1;
            }

            if (i >= text.Length)
            {
                break;
            }

            var isImage = text[i] == '!' && i + 1 < text.Length && text[i + 1] == '[';
            if (isImage || text[i] == '[')
            {
                // A link inside a label must end inside that label.
                var end = open.TryPeek(out var outer) ? outer.LabelEnd : text.Length;
                var bracket = isImage ? i + 1 : i;
                var labelEnd = closing[bracket];
                if (labelEnd > 0 && labelEnd + 1 < end && text[labelEnd + 1] == '('
                    && closing[labelEnd + 1] is > 0 and var urlEnd && urlEnd < end)
                {
                    open.Push(new OpenLink(i, bracket + 1, labelEnd, urlEnd, length, isImage));
                    i = bracket + 1;
                    continue;
                }
            }

            output[length++] = text[i++];
        }

        if (inserted == 0)
        {
            return new string(output, 0, length);
        }

        var result = new StringBuilder(length + inserted);
        for (var position = 0; position <= length; position++)
        {
            if (after[position])
            {
                result.Append(']');
            }

            if (position < length)
            {
                if (before[position] != '\0')
                {
                    result.Append(before[position]);
                }

                result.Append(output[position]);
            }
        }

        return result.ToString();

        // The label is already in the output, with its own links resolved.
        void CloseLink(OpenLink link)
        {
            var start = link.OutputStart;
            var label = output.AsSpan(start, length - start);
            var (textStart, outputStart) = open.TryPeek(out var outer) ? (outer.LabelStart, outer.OutputStart) : (0, 0);
            if (link.IsImage || label.Length == 0)
            {
                return;
            }

            // A label with a character inserted inside is not one number.
            if (keepCitationBrackets && IsGluedCitation(text.AsSpan(textStart), link.Start - textStart, label)
                && !before.AsSpan(start, label.Length).ContainsAnyExcept('\0'))
            {
                before[start] = '[';
                after[length] = true;   // StripCitations removes the brackets with the number
                inserted += 2;
            }
            else if (!after[start] && before[start] == '\0' && char.IsAsciiDigit(label[0]))
            {
                // Emphasis in **15**[1](url) is stripped later.
                var previous = start - 1;
                while (previous >= outputStart && output[previous] is '*' or '_')
                {
                    previous--;
                }

                if (previous >= outputStart && char.IsAsciiDigit(output[previous]))
                {
                    before[start] = ' ';   // keep the footnote separate from the preceding number
                    inserted++;
                }
            }
        }
    }

    /// <summary>A link or an image whose label is being copied to the output: its position, its label and the closing parenthesis of its URL.</summary>
    private readonly record struct OpenLink(int Start, int LabelStart, int LabelEnd, int UrlEnd, int OutputStart, bool IsImage);

    /// <summary>
    /// For every <c>[</c> and <c>(</c> the position of its closing character in the same line (0 when there is none), found in one pass.
    /// Characters after a backslash neither nest nor close, but an escaped <c>[</c> can still start a label.
    /// </summary>
    private static int[] MatchBrackets(string text)
    {
        var closing = new int[text.Length];
        var brackets = new Stack<(int Index, bool Escaped)>();
        var parens = new Stack<int>();
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '\n':
                    brackets.Clear();
                    parens.Clear();
                    break;
                case '\\' when i + 1 < text.Length:
                    i++;
                    if (text[i] == '[')
                    {
                        brackets.Push((i, true));
                    }

                    break;
                case '[':
                    brackets.Push((i, false));
                    break;
                case ']':
                    while (brackets.TryPop(out var bracket))
                    {
                        closing[bracket.Index] = i;
                        if (!bracket.Escaped)
                        {
                            break;
                        }
                    }

                    break;
                case '(':
                    parens.Push(i);
                    break;
                case ')' when parens.TryPop(out var paren):
                    closing[paren] = i;
                    break;
            }
        }

        return closing;
    }

    private static string StripMarkdownLinesAndEmphasis(string text)
    {
        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        var inTable = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (IsTableSeparatorLine(line))
            {
                inTable = true;
                continue;
            }

            if (HorizontalRuleRegex().IsMatch(line))
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                continue;
            }

            // Order: blockquote > → heading # (closing ### is removed ONLY on heading lines) → list bullet.
            line = BlockquotePrefixRegex().Replace(line, "");
            var headingMatch = HeadingPrefixRegex().Match(line);
            if (headingMatch.Success)
            {
                line = line[headingMatch.Length..];
                line = TrailingHeadingHashRegex().Replace(line, "");
            }

            line = BulletPrefixRegex().Replace(line, "");

            // When a chunk lacks the Markdown header separator, use spaces around pipes to distinguish a table from a formula.
            var hasPipe = line.Contains('|', StringComparison.Ordinal);
            inTable &= hasPipe;
            if (hasPipe)
            {
                var trimmedLine = line.Trim();
                if (inTable || (i + 1 < lines.Length && IsTableSeparatorLine(lines[i + 1])) || IsSpacedTableRow(trimmedLine))
                {
                    var cells = trimmedLine.Trim('|').Split('|')
                        .Select(c => c.Trim())
                        .Where(c => c.Length > 0);
                    line = string.Join(", ", cells);
                }
            }

            // Inline emphasis (**text**, __text__, ~~text~~, *text*, _text_), iteratively (handles **a *b* c**).
            line = StripEmphasisLinear(line);

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(line);
        }

        return sb.ToString();
    }

    private static bool IsSpacedTableRow(string line)
    {
        var pipes = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] != '|')
            {
                continue;
            }

            pipes++;
            if ((i > 0 && line[i - 1] != '|' && !char.IsWhiteSpace(line[i - 1]))
                || (i + 1 < line.Length && line[i + 1] != '|' && !char.IsWhiteSpace(line[i + 1])))
            {
                return false;
            }
        }

        return pipes >= 2 || line.StartsWith('|') || line.EndsWith('|');
    }

    private static bool IsTableSeparatorLine(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < 3 || !trimmed.Contains('-', StringComparison.Ordinal))
        {
            return false;
        }

        if (!trimmed.Contains('|', StringComparison.Ordinal))
        {
            return false;
        }

        var parts = trimmed.Trim('|').Split('|');
        if (parts.Length == 0)
        {
            return false;
        }

        foreach (var rawPart in parts)
        {
            var cell = rawPart.Trim();
            if (cell.Length == 0)
            {
                return false;
            }

            var start = cell[0] == ':' ? 1 : 0;
            var end = cell[^1] == ':' ? cell.Length - 1 : cell.Length;
            if (end <= start)
            {
                return false;
            }

            for (var i = start; i < end; i++)
            {
                if (cell[i] != '-')
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Linear (O(N), no ReDoS risk) removal of Markdown emphasis with support for nesting (<c>**Note: *very* important**</c>), without
    /// breaking identifiers with underscores (<c>foo_bar_baz</c>) or multiplication (<c>2 * 3</c>).
    /// </summary>
    private static string StripEmphasisLinear(string line)
    {
        if (line.IndexOfAny(['*', '_', '~']) < 0)
        {
            return line;
        }

        var current = line;
        for (var pass = 0; pass < 3; pass++)
        {
            var next = StripDelimited(current, "***", requireWordBoundary: false);
            next = StripDelimited(next, "___", requireWordBoundary: true);
            next = StripDelimited(next, "**", requireWordBoundary: false);
            next = StripDelimited(next, "__", requireWordBoundary: true);
            next = StripDelimited(next, "~~", requireWordBoundary: false);
            next = StripDelimited(next, "*", requireWordBoundary: false);
            next = StripDelimited(next, "_", requireWordBoundary: true);
            if (string.Equals(next, current, StringComparison.Ordinal))
            {
                break;
            }

            current = next;
        }

        return current;
    }

    private static string StripDelimited(string line, string delimiter, bool requireWordBoundary)
    {
        if (!line.Contains(delimiter, StringComparison.Ordinal))
        {
            return line;
        }

        var delimChar = delimiter[0];
        var dLen = delimiter.Length;
        var sb = new StringBuilder(line.Length);
        var i = 0;
        var unclosed = false;   // no closing delimiter up to the end of the line, so later openings have none either

        while (i < line.Length)
        {
            // Three marks can open two spans that end separately.
            var opening = MatchesExactDelimiter(line, i, delimChar, dLen) ? i + dLen
                : dLen == 2 && MatchesExactDelimiter(line, i, delimChar, 3) ? i + 3
                : 0;
            if (opening == 0)
            {
                sb.Append(line[i++]);
                continue;
            }

            var contentStart = i + dLen;
            // An opening delimiter requires a non-whitespace character on the right and (for _) no word character on the left.
            if (unclosed
                || opening >= line.Length
                || char.IsWhiteSpace(line[opening])
                || (requireWordBoundary && i > 0 && IsWordChar(line[i - 1]))
                || IsBetweenDigits(line, i, opening, delimChar))
            {
                sb.Append(delimiter);
                i += dLen;
                continue;
            }

            // Look for the nearest closing delimiter: exactly dLen characters or the end of a longer run (e.g. "__even _more___", "**a *b***").
            var close = -1;
            var j = contentStart;
            while (j <= line.Length - dLen)
            {
                if (line[j] != delimChar)
                {
                    j++;
                    continue;
                }

                var runEnd = j;
                while (runEnd < line.Length && line[runEnd] == delimChar)
                {
                    runEnd++;
                }

                var runLen = runEnd - j;
                if (runLen >= dLen
                    && j > contentStart
                    && !char.IsWhiteSpace(line[j - 1])
                    && (!requireWordBoundary || runEnd >= line.Length || !IsWordChar(line[runEnd]))
                    && !IsBetweenDigits(line, j, runEnd, delimChar))
                {
                    // If the run is longer (e.g. ___ with dLen = 2), remove the outer dLen characters from the end of the run and leave the inner
                    // delimiter for the next pass (e.g. "even _more_").
                    close = runEnd - dLen;
                    break;
                }

                j = runEnd;
            }

            if (close > contentStart)
            {
                sb.Append(line, contentStart, close - contentStart);
                i = close + dLen;
            }
            else
            {
                unclosed = true;
                sb.Append(delimiter);
                i += dLen;
            }
        }

        return sb.ToString();
    }

    /// <summary>Asterisks between digits (<c>10*5</c>, <c>2**10</c>) are arithmetic, not emphasis; removing them would merge the numbers.</summary>
    private static bool IsBetweenDigits(string line, int runStart, int runEnd, char delimChar) =>
        delimChar == '*' && runStart > 0 && runEnd < line.Length && char.IsDigit(line[runStart - 1]) && char.IsDigit(line[runEnd]);

    private static bool MatchesExactDelimiter(string text, int index, char ch, int count)
    {
        if (index + count > text.Length)
        {
            return false;
        }

        if (index > 0 && text[index - 1] == ch)
        {
            return false;
        }

        for (var k = 0; k < count; k++)
        {
            if (text[index + k] != ch)
            {
                return false;
            }
        }

        return index + count >= text.Length || text[index + count] != ch;
    }

    private static bool IsWordChar(char ch) => char.IsLetterOrDigit(ch);

    private static string StripCitations(string text)
    {
        if (!text.Contains('[', StringComparison.Ordinal) || !text.Contains(']', StringComparison.Ordinal) || !text.Any(char.IsDigit))
        {
            return text;
        }

        // First parentheses that contain only citations, e.g. "([1])" → "", then bare citations "[1]", "[S1, S2]".
        var s = ParenthesizedCitationRegex().Replace(text, " ");
        return CitationRegex().Replace(s, " ");
    }

    /// <summary>
    /// Linear (O(N)) removal of bare URLs (<c>https://…</c>, <c>http://…</c>, <c>www.…</c>) that handles balanced parentheses inside the path
    /// (e.g. <c>https://example.com/path_(1)</c>), keeps the period that ends the sentence, and cleans up empty parentheses
    /// <c>(https://…)</c>.
    /// </summary>
    private static string StripBareUrls(string text)
    {
        if (!text.Contains("://", StringComparison.Ordinal) && !text.Contains("www.", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (StartsBareUrl(text, i))
            {
                var end = ScanUrlEnd(text, i);
                // If the URL was directly enclosed in parentheses "(https://…)", remove the empty pair of parentheses too.
                if (sb.Length > 0 && sb[^1] == '(' && end < text.Length && text[end] == ')')
                {
                    sb.Length--;
                    end++;
                }

                i = end;
                continue;
            }

            sb.Append(text[i++]);
        }

        return sb.ToString();
    }

    private static bool StartsBareUrl(string text, int index)
    {
        if (index > 0 && char.IsLetterOrDigit(text[index - 1]))
        {
            return false;
        }

        var span = text.AsSpan(index);
        return span.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || span.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || span.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
    }

    private static int ScanUrlEnd(string text, int start)
    {
        var i = start;
        var parenDepth = 0;
        while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('<' or '>'))
        {
            var ch = text[i];
            if (ch == '(')
            {
                parenDepth++;
                i++;
            }
            else if (ch == ')')
            {
                if (parenDepth == 0)
                {
                    break;
                }

                parenDepth--;
                i++;
            }
            else
            {
                i++;
            }
        }

        // Keep the punctuation that ends the sentence after the URL (e.g. "https://example.com/a." → the period stays).
        while (i > start && text[i - 1] is '.' or ',' or '!' or '?' or ';' or ':')
        {
            i--;
        }

        return i;
    }

    private static string NormalizeWhitespace(string text)
    {
        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        var pendingBlank = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].AsSpan().Trim();

            if (line.Length == 0)
            {
                if (sb.Length > 0)
                {
                    pendingBlank = true;
                }

                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(pendingBlank ? "\n\n" : "\n");
            }

            var start = 0;
            while (line[start..].IndexOfAny(' ', '\t') is >= 0 and var offset)
            {
                var space = start + offset;
                sb.Append(line[start..space]);
                start = space + 1;
                while (line[start] is ' ' or '\t')
                {
                    start++;
                }

                if (line[space - 1] is not ('(' or '[') && line[start] is not ('.' or ',' or '!' or '?' or ';' or ':' or '…' or ')' or ']'))
                {
                    sb.Append(start == space + 1 ? line[space] : ' ');
                }
            }

            sb.Append(line[start..]);
            pendingBlank = false;
        }

        return sb.ToString().Trim();
    }

    [GeneratedRegex(@"^\s*(?:(?:-\s*){3,}|(?:\*\s*){3,}|(?:_\s*){3,})$", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^\s{0,3}(?:>\s*)+", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex BlockquotePrefixRegex();

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HeadingPrefixRegex();

    [GeneratedRegex(@"(?<!\s)\s+#{1,6}\s*$", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex TrailingHeadingHashRegex();

    [GeneratedRegex(@"^\s*[-*+]\s+", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex BulletPrefixRegex();

    [GeneratedRegex(@"\(\s*(?:\[\s*(?:[Ss]\s*)?\d{1,4}(?:\s*[,;\-–]\s*(?:[Ss]\s*)?\d{1,4})*\s*\]\s*)+\)", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex ParenthesizedCitationRegex();

    [GeneratedRegex(@"\[\s*(?:[Ss]\s*)?\d{1,4}(?:\s*[,;\-–]\s*(?:[Ss]\s*)?\d{1,4})*\s*\]", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex CitationRegex();

    [GeneratedRegex(@"\n{2,}", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex ParagraphBreakRegex();
}

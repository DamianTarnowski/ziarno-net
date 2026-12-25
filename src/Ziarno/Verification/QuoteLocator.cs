using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Ziarno.Verification;

/// <summary>Result of re-verifying an anchored UTF-16 span on a document page (<see cref="AnswerVerifier.VerifySpan(string, int, int, string?, string?, bool)"/>).</summary>
public enum SpanVerificationStatus
{
    /// <summary>No result, for example a stored check without this field. Never returned by a check.</summary>
    Unknown = 0,

    /// <summary>The page hash (if given), the UTF-16 bounds and the expected text (if given) all match.</summary>
    Verified = 1,

    /// <summary>The SHA-256 hash of the page does not match the expected one: the page content has changed since the anchor was saved.</summary>
    HashMismatch = 2,

    /// <summary>The offset or length goes beyond the page text, the page does not exist (or is ambiguous), or the span splits a UTF-16 surrogate pair.</summary>
    OutOfBounds = 3,

    /// <summary>The excerpt at the given UTF-16 span does not match the expected text.</summary>
    TextMismatch = 4,
}

/// <summary>Detailed result of verifying an anchored UTF-16 span.</summary>
public sealed record SpanVerificationResult(
    SpanVerificationStatus Status,
    int Start,
    int Length,
    string? ActualText,
    string? ComputedPageHash)
{
    /// <summary>Whether the anchored excerpt passed all fail-closed checks.</summary>
    public bool IsVerified => Status == SpanVerificationStatus.Verified;

    /// <summary>Number of the verified page (for the overload with <see cref="SourcePage"/>; null for a single text).</summary>
    public int? Page { get; init; }
}

/// <summary>Settings of the locator of exact quote positions in a source text (<see cref="AnswerVerifier.LocateQuote(string?, string, QuoteLocateOptions?)"/>).</summary>
public sealed record QuoteLocateOptions
{
    /// <summary>
    /// Preferred page number (for example the one given by the model in structured extraction). When the quote occurs on this page,
    /// that occurrence becomes the primary match in <see cref="QuoteLocation"/> (even when <see cref="MaxMatches"/> truncates the list),
    /// but <see cref="QuoteLocation.MatchCount"/> and <see cref="QuoteLocation.IsUnique"/> still cover the whole document.
    /// </summary>
    public int? StatedPage { get; init; }

    /// <summary>
    /// Largest distance in characters between the start of the first and the end of the last part of a quote with an ellipsis
    /// („…” / „[…]” / „...”); 800 by default (as in <see cref="AnswerVerifier.VerifyEvidence(string?, IEnumerable{EvidenceValue}, IReadOnlyList{SourcePage}, int?)"/>),
    /// raised automatically to <c>4 × the length of the normalized quote</c> for long quotes. <c>null</c> means no limit.
    /// </summary>
    public int? MaxQuoteSpan { get; init; } = 800;

    /// <summary>Minimum number of letters required in a quote (3 by default); a shorter quote gives <see cref="QuoteLocation.NotFound"/>.</summary>
    public int MinQuoteLetters { get; init; } = 3;

    /// <summary>Maximum number of quote occurrences collected in the document (64 by default); above it <see cref="QuoteLocation.MatchesTruncated"/> is set.</summary>
    public int MaxMatches { get; init; } = 64;
}

/// <summary>A single part of a matched quote (for quotes with the ellipsis „[…]”, each part separately).</summary>
public sealed record QuoteSegment(int Start, int Length, string OriginalText, int? Page, int? LastPage)
{
    /// <summary>
    /// UTF-16 offset within the text of the starting page (<see cref="SourcePage.Text"/>); null for sources without pages.
    /// When <see cref="Page"/> == <see cref="LastPage"/>, <c>page.Text.Substring(PageStart.Value, Length) == OriginalText</c>.
    /// </summary>
    public int? PageStart { get; init; }
}

/// <summary>One occurrence of a quote in the original text, with exact UTF-16 indexes and page numbers.</summary>
public sealed record QuoteMatch(
    int Start,
    int Length,
    string OriginalText,
    int? Page,
    int? LastPage,
    IReadOnlyList<QuoteSegment>? Segments = null)
{
    /// <summary>
    /// UTF-16 offset within the text of the starting page (<see cref="SourcePage.Text"/>); null for sources without pages.
    /// When <see cref="Page"/> != <see cref="LastPage"/>, <see cref="Length"/> also includes the separator <c>"\n\n"</c> between pages.
    /// </summary>
    public int? PageStart { get; init; }

    public bool Equals(QuoteMatch? other) =>
        other is not null
        && Start == other.Start
        && Length == other.Length
        && string.Equals(OriginalText, other.OriginalText, StringComparison.Ordinal)
        && Page == other.Page
        && LastPage == other.LastPage
        && PageStart == other.PageStart
        && (ReferenceEquals(Segments, other.Segments)
            || (Segments is not null && other.Segments is not null && Segments.SequenceEqual(other.Segments)));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Start);
        hash.Add(Length);
        hash.Add(OriginalText, StringComparer.Ordinal);
        hash.Add(Page);
        hash.Add(LastPage);
        hash.Add(PageStart);
        if (Segments is not null)
        {
            foreach (var segment in Segments)
            {
                hash.Add(segment);
            }
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Result of locating a quote exactly in a source text.
/// Contains exact UTF-16 indexes and the verbatim excerpt of the original text (robust to OCR line breaks, words
/// hyphenated across lines, collapsed white space, typographic quotation marks and Markdown markers) together with uniqueness
/// (<see cref="IsUnique"/> = <c>MatchCount == 1 &amp;&amp; !MatchesTruncated</c>).
/// </summary>
public sealed record QuoteLocation(
    bool Found,
    int Start,
    int Length,
    string? OriginalText,
    int? Page,
    int? LastPage,
    bool IsUnique,
    int MatchCount,
    IReadOnlyList<QuoteMatch> Matches)
{
    /// <summary>
    /// UTF-16 offset of the primary match within <see cref="SourcePage.Text"/> of page <see cref="Page"/>; null without pages or without a match.
    /// When <see cref="Page"/> != <see cref="LastPage"/>, <see cref="Length"/> also includes the separator <c>"\n\n"</c> between pages.
    /// </summary>
    public int? PageStart { get; init; }

    /// <summary>Segments of the primary match (corresponding to the parts of the quote separated by an ellipsis).</summary>
    public IReadOnlyList<QuoteSegment>? Segments { get; init; }

    /// <summary>Whether the document contains more than <see cref="QuoteLocateOptions.MaxMatches"/> occurrences of the quote (<see cref="IsUnique"/> is then always <c>false</c>).</summary>
    public bool MatchesTruncated { get; init; }

    /// <summary>The quote was not matched in the source (fail closed).</summary>
    public static QuoteLocation NotFound { get; } = new(false, -1, 0, null, null, null, false, 0, []);

    public bool Equals(QuoteLocation? other) =>
        other is not null
        && Found == other.Found
        && Start == other.Start
        && Length == other.Length
        && string.Equals(OriginalText, other.OriginalText, StringComparison.Ordinal)
        && Page == other.Page
        && LastPage == other.LastPage
        && IsUnique == other.IsUnique
        && MatchCount == other.MatchCount
        && PageStart == other.PageStart
        && MatchesTruncated == other.MatchesTruncated
        && Matches.SequenceEqual(other.Matches)
        && (ReferenceEquals(Segments, other.Segments)
            || (Segments is not null && other.Segments is not null && Segments.SequenceEqual(other.Segments)));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Found);
        hash.Add(Start);
        hash.Add(Length);
        hash.Add(OriginalText, StringComparer.Ordinal);
        hash.Add(Page);
        hash.Add(LastPage);
        hash.Add(IsUnique);
        hash.Add(MatchCount);
        hash.Add(PageStart);
        hash.Add(MatchesTruncated);
        foreach (var match in Matches)
        {
            hash.Add(match);
        }

        if (Segments is not null)
        {
            foreach (var segment in Segments)
            {
                hash.Add(segment);
            }
        }

        return hash.ToHashCode();
    }
}

public static partial class AnswerVerifier
{
    /// <summary>
    /// Finds the exact location of a quote in a single source text. Returns the UTF-16 position (<see cref="QuoteLocation.Start"/>,
    /// <see cref="QuoteLocation.Length"/>), the verbatim excerpt of the original (<see cref="QuoteLocation.OriginalText"/>), the number of all
    /// non-overlapping occurrences and <see cref="QuoteLocation.IsUnique"/>.
    /// </summary>
    public static QuoteLocation LocateQuote(string? quote, string source, QuoteLocateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var opts = options ?? new QuoteLocateOptions();
        ValidateLocateOptions(opts);
        if (string.IsNullOrWhiteSpace(quote) || source.Length == 0 || quote.Count(char.IsLetter) < opts.MinQuoteLetters)
        {
            return QuoteLocation.NotFound;
        }

        return LocateQuoteCore(quote, SourceText.CreateForQuotes(source), opts);
    }

    /// <summary>
    /// Finds the exact location of a quote in a document split into pages (<see cref="SourcePage"/>). Returns the position
    /// in the joined text (<see cref="QuoteLocation.Start"/>), the position within the starting page (<see cref="QuoteLocation.PageStart"/>),
    /// the numbers of the first and last page (<see cref="QuoteLocation.Page"/>, <see cref="QuoteLocation.LastPage"/>) and uniqueness
    /// in the whole document.
    /// </summary>
    public static QuoteLocation LocateQuote(string? quote, IReadOnlyList<SourcePage> pages, QuoteLocateOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var opts = options ?? new QuoteLocateOptions();
        ValidateLocateOptions(opts);
        if (pages.Count == 0 || string.IsNullOrWhiteSpace(quote) || quote.Count(char.IsLetter) < opts.MinQuoteLetters)
        {
            return QuoteLocation.NotFound;
        }

        return LocateQuoteCore(quote, SourceText.CreateForQuotes(pages), opts);
    }

    private static void ValidateLocateOptions(QuoteLocateOptions options)
    {
        if (options.MinQuoteLetters < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MinQuoteLetters, "QuoteLocateOptions.MinQuoteLetters must be >= 1.");
        }

        if (options.MaxMatches < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxMatches, "QuoteLocateOptions.MaxMatches must be >= 1.");
        }

        if (options.MaxQuoteSpan is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxQuoteSpan, "QuoteLocateOptions.MaxQuoteSpan must be >= 1 or null.");
        }
    }

    private static QuoteLocation LocateQuoteCore(string quote, SourceText source, QuoteLocateOptions options)
    {
        if (source.Normalized.Length == 0)
        {
            return QuoteLocation.NotFound;
        }

        var effectiveQuote = quote;
        var (matches, truncated) = ScanQuoteMatches(effectiveQuote, source, options);
        if (matches.Count == 0 && WithoutBlockquoteMarkers(quote) is { } unmarked)
        {
            effectiveQuote = unmarked;
            (matches, truncated) = ScanQuoteMatches(effectiveQuote, source, options);
        }

        if (matches.Count == 0
            && TryStripInjectedPageMarkers(effectiveQuote, out var cleaned)
            && cleaned.Count(char.IsLetter) >= options.MinQuoteLetters)
        {
            effectiveQuote = cleaned;
            (matches, truncated) = ScanQuoteMatches(effectiveQuote, source, options);
        }

        if (matches.Count == 0)
        {
            return QuoteLocation.NotFound;
        }

        // With StatedPage, the first match that starts on that page (or physically covers it) is preferred.
        // When MaxMatches truncates the list, a targeted search is run on StatedPage, keeping MatchesTruncated = true and IsUnique = false.
        var primary = matches[0];
        if (options.StatedPage is { } stated)
        {
            var onStated = matches.FirstOrDefault(m => m.Page == stated)
                ?? matches.FirstOrDefault(m => source.RangeCoversPage(m.Start, m.Start + Math.Max(0, m.Length - 1), stated));
            if (onStated is not null)
            {
                primary = onStated;
            }
            else if (truncated && source.PageRange(stated, withNext: true) is { } range)
            {
                var targeted = FindQuote(effectiveQuote, source, range.Start, range.End, skipLetterless: false, options.MaxQuoteSpan);
                if (targeted is { Count: > 0 })
                {
                    var candidate = BuildQuoteMatch(source, targeted);
                    if (candidate.Page == stated || source.RangeCoversPage(candidate.Start, candidate.Start + Math.Max(0, candidate.Length - 1), stated))
                    {
                        primary = candidate;
                    }
                }
            }
        }

        return new QuoteLocation(
            Found: true,
            Start: primary.Start,
            Length: primary.Length,
            OriginalText: primary.OriginalText,
            Page: primary.Page,
            LastPage: primary.LastPage,
            IsUnique: !truncated && matches.Count == 1,
            MatchCount: matches.Count,
            Matches: matches)
        {
            PageStart = primary.PageStart,
            Segments = primary.Segments,
            MatchesTruncated = truncated,
        };
    }

    private static (List<QuoteMatch> Matches, bool Truncated) ScanQuoteMatches(string quote, SourceText source, QuoteLocateOptions options)
    {
        var matches = new List<QuoteMatch>();
        var truncated = false;
        var cursor = 0;
        var length = source.Normalized.Length;

        while (cursor < length)
        {
            var found = FindQuote(quote, source, cursor, length, skipLetterless: false, options.MaxQuoteSpan);
            if (found is not { Count: > 0 })
            {
                break;
            }

            if (matches.Count >= options.MaxMatches)
            {
                truncated = true;
                break;
            }

            matches.Add(BuildQuoteMatch(source, found));
            var nextCursor = found[^1].Start + found[^1].Length;
            if (nextCursor <= cursor)
            {
                break;
            }

            cursor = nextCursor;
        }

        return (matches, truncated);
    }

    private static QuoteMatch BuildQuoteMatch(SourceText source, List<Span> found)
    {
        var first = found[0];
        var last = found[^1];
        var bounding = source.ToOriginal(new Span(first.Start, last.Start + last.Length - first.Start));
        var firstPage = source.PageAt(bounding.Start);
        var lastPage = source.PageAt(bounding.Start + Math.Max(0, bounding.Length - 1));
        var pageStart = source.PageOffsetAt(bounding.Start);

        var segments = new List<QuoteSegment>(found.Count);
        foreach (var part in found)
        {
            var orig = source.ToOriginal(part);
            segments.Add(new QuoteSegment(
                orig.Start,
                orig.Length,
                source.Text.Substring(orig.Start, orig.Length),
                source.PageAt(orig.Start),
                source.PageAt(orig.Start + Math.Max(0, orig.Length - 1)))
            {
                PageStart = source.PageOffsetAt(orig.Start),
            });
        }

        return new QuoteMatch(
            bounding.Start,
            bounding.Length,
            source.Text.Substring(bounding.Start, bounding.Length),
            firstPage,
            lastPage,
            segments)
        {
            PageStart = pageStart,
        };
    }

    private const int HexHashLength = SHA256.HashSizeInBytes * 2;

    /// <summary>
    /// Computes a deterministic SHA-256 hash (64 lowercase hex characters) of the exact UTF-8 bytes of the page text.
    /// Line endings are deliberately not normalized: every changed character or <c>\r\n</c> ↔ <c>\n</c> shifts the UTF-16 indexes,
    /// so it must invalidate the saved anchor hash. Note: unpaired UTF-16 surrogates undergo the standard UTF-8 replacement
    /// with <c>U+FFFD</c> (cross-language compatibility of the SHA-256 hash).
    /// </summary>
    public static string ComputePageHash(string pageText)
    {
        ArgumentNullException.ThrowIfNull(pageText);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        if (pageText.Length == 0)
        {
            SHA256.HashData(ReadOnlySpan<byte>.Empty, digest);
            return Convert.ToHexStringLower(digest);
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(pageText.Length);
        var rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var written = Encoding.UTF8.GetBytes(pageText, rented);
            SHA256.HashData(rented.AsSpan(0, written), digest);
            return Convert.ToHexStringLower(digest);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Verifies, fail closed, an anchored UTF-16 span (<paramref name="start"/>, <paramref name="length"/>) in the text of
    /// a page when a quote is reopened. It checks in order the SHA-256 hash of the page (in constant time), the UTF-16
    /// bounds (without splitting surrogate pairs) and, optionally, that the excerpt matches <paramref name="expectedText"/>.
    /// </summary>
    public static SpanVerificationResult VerifySpan(
        string pageText,
        int start,
        int length,
        string? expectedText = null,
        string? expectedPageHash = null,
        bool normalizedTextComparison = false)
    {
        ArgumentNullException.ThrowIfNull(pageText);
        var computedHash = ComputePageHash(pageText);

        if (expectedPageHash is not null && !HashesMatch(expectedPageHash, computedHash))
        {
            return new SpanVerificationResult(SpanVerificationStatus.HashMismatch, start, length, null, computedHash);
        }

        if (start < 0
            || length <= 0
            || (long)start + length > pageText.Length
            || SplitsSurrogatePair(pageText, start)
            || SplitsSurrogatePair(pageText, start + length))
        {
            return new SpanVerificationResult(SpanVerificationStatus.OutOfBounds, start, length, null, computedHash);
        }

        var actual = pageText.Substring(start, length);
        if (expectedText is not null)
        {
            var matched = normalizedTextComparison
                ? QuoteTextsMatch(actual, expectedText)
                : string.Equals(actual, expectedText, StringComparison.Ordinal);

            if (!matched)
            {
                return new SpanVerificationResult(SpanVerificationStatus.TextMismatch, start, length, actual, computedHash);
            }
        }

        return new SpanVerificationResult(SpanVerificationStatus.Verified, start, length, actual, computedHash);
    }

    /// <summary>
    /// Verifies, fail closed, an anchored UTF-16 span on the page <paramref name="pageNumber"/> in a collection of
    /// <see cref="SourcePage"/>. A missing page or an ambiguous, repeated page number gives
    /// <see cref="SpanVerificationStatus.OutOfBounds"/>. For quotes that cross a page boundary
    /// (<see cref="QuoteLocation.Page"/> != <see cref="QuoteLocation.LastPage"/>) verify the separate segments
    /// from <see cref="QuoteLocation.Segments"/> that lie within one page.
    /// </summary>
    public static SpanVerificationResult VerifySpan(
        IReadOnlyList<SourcePage> pages,
        int pageNumber,
        int pageStart,
        int length,
        string? expectedText = null,
        string? expectedPageHash = null,
        bool normalizedTextComparison = false)
    {
        ArgumentNullException.ThrowIfNull(pages);
        SourcePage? found = null;
        for (var i = 0; i < pages.Count; i++)
        {
            var candidate = pages[i];
            if (candidate is not null && candidate.Number == pageNumber)
            {
                if (found is not null)
                {
                    // Ambiguous, repeated page number: fail closed.
                    return new SpanVerificationResult(SpanVerificationStatus.OutOfBounds, pageStart, length, null, null) { Page = pageNumber };
                }

                found = candidate;
            }
        }

        if (found is null)
        {
            return new SpanVerificationResult(SpanVerificationStatus.OutOfBounds, pageStart, length, null, null) { Page = pageNumber };
        }

        return VerifySpan(found.Text ?? "", pageStart, length, expectedText, expectedPageHash, normalizedTextComparison) with { Page = pageNumber };
    }

    // Follow LocateQuoteCore by trying the literal quote, then stripping quote marks and inserted page labels.
    private static bool QuoteTextsMatch(string actual, string quote)
    {
        if (NormalizedTextsMatch(actual, quote))
        {
            return true;
        }

        var unmarked = WithoutBlockquoteMarkers(quote);
        return (unmarked is not null && NormalizedTextsMatch(actual, unmarked))
            || (TryStripInjectedPageMarkers(unmarked ?? quote, out var cleaned) && NormalizedTextsMatch(actual, cleaned));
    }

    private static bool NormalizedTextsMatch(string actual, string expected)
    {
        // Locating a quote leaves out the punctuation at its ends, so the found place does not contain the full stop of the quote.
        static (string Text, int[] Map) Normalize(string text, bool joinHyphens)
        {
            var (normalized, map) = AnswerVerifier.Normalize(text, joinHyphens);
            return (normalized.Trim(' ', '.', ',', ';', ':'), map);
        }

        // Consistent with FindQuote/LocateQuote: both variants are checked, with hyphenated words joined and with the hyphen kept (such as Kraków-Warszawa ↔ Kraków–Warszawa).
        var normExpectedJoined = Normalize(expected, joinHyphens: true).Text;
        if (normExpectedJoined.Length > 0
            && string.Equals(Normalize(actual, joinHyphens: true).Text, normExpectedJoined, StringComparison.Ordinal))
        {
            return true;
        }

        var normExpectedRaw = Normalize(expected, joinHyphens: false).Text;
        return normExpectedRaw.Length > 0
            && string.Equals(Normalize(actual, joinHyphens: false).Text, normExpectedRaw, StringComparison.Ordinal);
    }

    private static bool SplitsSurrogatePair(string text, int boundary) =>
        boundary > 0
        && boundary < text.Length
        && char.IsHighSurrogate(text[boundary - 1])
        && char.IsLowSurrogate(text[boundary]);

    private static bool HashesMatch(string expected, string actualLowerHex)
    {
        var trimmed = expected.Trim();
        if (trimmed.Length != HexHashLength || actualLowerHex.Length != HexHashLength)
        {
            return false;
        }

        Span<byte> expectedBytes = stackalloc byte[HexHashLength];
        Span<byte> actualBytes = stackalloc byte[HexHashLength];
        for (var i = 0; i < HexHashLength; i++)
        {
            var c = trimmed[i];
            if (c is >= 'A' and <= 'F')
            {
                c = (char)(c + ('a' - 'A'));
            }
            else if (!(c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }

            expectedBytes[i] = (byte)c;
            actualBytes[i] = (byte)actualLowerHex[i];
        }

        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}

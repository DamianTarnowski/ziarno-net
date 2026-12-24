using System.Buffers;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Ziarno.Tools;

namespace Ziarno.Verification;

/// <summary>Status of the deterministic grounding check of a short suggestion, correction or report.</summary>
public enum GroundedTextStatus
{
    /// <summary>The text passed all checks: there are non-empty sources, no unsupported claims, and the required excerpt (if any) is present.</summary>
    Grounded = 1,

    /// <summary>There are no non-empty, visible sources (fail closed: an empty or entirely invisible set of sources never gives a positive result).</summary>
    NoSources = 2,

    /// <summary>The checked text is empty or consists only of white space or invisible characters (fail closed).</summary>
    EmptyText = 3,

    /// <summary>The required excerpt (<see cref="GroundedTextOptions.RequiredExcerpt"/>, for example the "before" text or a verbatim quote) was not found in the target source.</summary>
    MissingRequiredExcerpt = 4,

    /// <summary>The required excerpt occurs more than once while <see cref="GroundedTextOptions.RequireUniqueExcerpt"/> is on (an ambiguous edit).</summary>
    AmbiguousRequiredExcerpt = 5,

    /// <summary>The text contains at least one number, date, time or quote not supported by the sources.</summary>
    UngroundedClaims = 6,
}

/// <summary>
/// Strict settings for the deterministic check of suggestions, document corrections and report items
/// (<see cref="AnswerVerifier.VerifyGroundedText"/>).
/// Unlike the default <see cref="AnswerVerifierOptions"/>, they also check the small integers 0–10
/// (such as "3 projects" or "5 years"), turn rounding off by default, require verbatim quotes (no inflected forms) and do not
/// mask numbers in square brackets <c>[n]</c> as long as <see cref="RespectCitations"/> is off.
/// </summary>
public sealed record GroundedTextOptions
{
    /// <summary>Check numbers, amounts, percentages, dates and times in the text (<see langword="true"/> by default).</summary>
    public bool CheckNumbers { get; init; } = true;

    /// <summary>Check quotes in quotation marks in the text (<see langword="true"/> by default).</summary>
    public bool CheckQuotes { get; init; } = true;

    /// <summary>
    /// Skip the integers 0–10. <see langword="false"/> by default: short suggestions and corrections must not
    /// make up small numbers ("3 years", "5 people", "2 certificates").
    /// </summary>
    public bool IgnoreSmallIntegers { get; init; }

    /// <summary>Allow approximate rounding („ok. 1,2 mln” against „1 234 567”). <see langword="false"/> by default.</summary>
    public bool AllowRounding { get; init; }

    /// <summary>Allow a short quote to match in an inflected form. <see langword="false"/> by default (a verbatim quote is required).</summary>
    public bool AllowInflectedQuotes { get; init; }

    /// <summary>
    /// Check a sentence with the citation <c>[n]</c> only against source <c>n</c> and mask the citation markers <c>[n]</c>.
    /// <see langword="false"/> by default: the union of the sources is checked, and made-up numbers in brackets (such as <c>[45]%</c>)
    /// are verified as usual.
    /// </summary>
    public bool RespectCitations { get; init; }

    /// <summary>Require at least one existing source for <c>[n]</c> citations (needs <see cref="RespectCitations"/> = <see langword="true"/>).</summary>
    public bool RequireValidCitedSource { get; init; }

    /// <summary>Maximum span of a quote with an ellipsis, passed to <see cref="AnswerVerifierOptions.MaxQuoteSpan"/> (800 by default).</summary>
    public int? MaxQuoteSpan { get; init; } = 800;

    /// <summary>
    /// Optional excerpt that must exist verbatim (after normalizing spacing/OCR artifacts and with ellipsis support) in
    /// <see cref="RequiredExcerptTarget"/> or in one of the sources (for example the "before" text of a suggested edit, or a verbatim
    /// user quote in a report). The locator <see cref="AnswerVerifier.LocateQuote(string?, string, QuoteLocateOptions?)"/>
    /// requires at least <see cref="QuoteLocateOptions.MinQuoteLetters"/> letters (3 by default, minimum 1; for short codes
    /// and bare numbers use <see cref="AnswerVerifier.FindExactCodeMatches(string, string, ExactCodeMatchOptions?)"/>).
    /// </summary>
    public string? RequiredExcerpt { get; init; }

    /// <summary>
    /// Optional single target document in which <see cref="RequiredExcerpt"/> must occur (for example the current version of a document,
    /// while the wider <c>sources</c> list also covers an uploaded file and a profile). When <see langword="null"/>, the excerpt
    /// is searched for separately in each source (never by joining two different sources).
    /// </summary>
    public string? RequiredExcerptTarget { get; init; }

    /// <summary>
    /// When <see langword="true"/>, <see cref="RequiredExcerpt"/> must occur exactly once (an unambiguous edit anchor);
    /// multiple or truncated matches end with the status <see cref="GroundedTextStatus.AmbiguousRequiredExcerpt"/>.
    /// </summary>
    public bool RequireUniqueExcerpt { get; init; }

    /// <summary>
    /// Optional locator settings for <see cref="RequiredExcerpt"/>. When given, their <see cref="QuoteLocateOptions.MaxQuoteSpan"/>
    /// takes precedence over <see cref="MaxQuoteSpan"/> for the excerpt itself (<see cref="QuoteLocateOptions.StatedPage"/> does not apply
    /// to a list of strings without pages).
    /// </summary>
    public QuoteLocateOptions? ExcerptLocateOptions { get; init; }

    internal void Validate()
    {
        if (!CheckNumbers && !CheckQuotes && RequiredExcerpt is null)
        {
            throw new ArgumentException("GroundedTextOptions must enable at least one check (CheckNumbers, CheckQuotes or RequiredExcerpt).");
        }

        if (RequireValidCitedSource && !RespectCitations)
        {
            throw new ArgumentException("RequireValidCitedSource requires RespectCitations to be enabled.", nameof(RequireValidCitedSource));
        }

        if (MaxQuoteSpan is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxQuoteSpan), MaxQuoteSpan, "MaxQuoteSpan must be >= 1 or null.");
        }

        if (RequiredExcerpt is not null && !AnswerVerifier.HasVisibleContent(RequiredExcerpt))
        {
            throw new ArgumentException("RequiredExcerpt must not be empty or contain only white space or invisible characters (use null to skip the check).", nameof(RequiredExcerpt));
        }

        if (RequiredExcerptTarget is not null && RequiredExcerpt is null)
        {
            throw new ArgumentException("RequiredExcerptTarget requires RequiredExcerpt.", nameof(RequiredExcerptTarget));
        }

        if (RequireUniqueExcerpt && RequiredExcerpt is null)
        {
            throw new ArgumentException("RequireUniqueExcerpt requires RequiredExcerpt.", nameof(RequireUniqueExcerpt));
        }

        if (ExcerptLocateOptions is not null)
        {
            if (RequiredExcerpt is null)
            {
                throw new ArgumentException("ExcerptLocateOptions requires RequiredExcerpt.", nameof(ExcerptLocateOptions));
            }

            if (ExcerptLocateOptions.MinQuoteLetters < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(ExcerptLocateOptions), ExcerptLocateOptions.MinQuoteLetters, "ExcerptLocateOptions.MinQuoteLetters must be >= 1.");
            }

            if (ExcerptLocateOptions.MaxMatches < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(ExcerptLocateOptions), ExcerptLocateOptions.MaxMatches, "ExcerptLocateOptions.MaxMatches must be >= 1.");
            }

            if (ExcerptLocateOptions.MaxQuoteSpan is < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(ExcerptLocateOptions), ExcerptLocateOptions.MaxQuoteSpan, "ExcerptLocateOptions.MaxQuoteSpan must be >= 1 or null.");
            }
        }
    }
}

/// <summary>Result of the strict grounding check of a suggestion, correction or report.</summary>
public sealed record GroundedTextCheck
{
    internal GroundedTextCheck(
        GroundedTextStatus status,
        int sourceCount,
        IReadOnlyList<Claim> claims,
        IReadOnlyList<Claim> unsupportedClaims,
        QuoteLocation? requiredExcerptLocation,
        int? requiredExcerptSourceIndex,
        IReadOnlyList<int> requiredExcerptMatchingSources)
    {
        Status = status;
        SourceCount = sourceCount;
        Claims = claims;
        UnsupportedClaims = unsupportedClaims;
        RequiredExcerptLocation = requiredExcerptLocation;
        RequiredExcerptSourceIndex = requiredExcerptSourceIndex;
        RequiredExcerptMatchingSources = requiredExcerptMatchingSources;
    }

    public GroundedTextStatus Status { get; }

    /// <summary>Whether the text passed all required fail-closed checks.</summary>
    public bool IsGrounded => Status == GroundedTextStatus.Grounded;

    /// <summary>Number of non-empty, visible sources used in the check.</summary>
    public int SourceCount { get; }

    /// <summary>All claims (numbers, dates, times, quotes) extracted from the checked text.</summary>
    public IReadOnlyList<Claim> Claims { get; }

    /// <summary>Claims not supported by the sources (always determined, even when the required excerpt failed as well).</summary>
    public IReadOnlyList<Claim> UnsupportedClaims { get; }

    /// <summary>Location of <see cref="GroundedTextOptions.RequiredExcerpt"/> in the target document or in the first matching source (<see langword="null"/> when no excerpt was given).</summary>
    public QuoteLocation? RequiredExcerptLocation { get; }

    /// <summary>Index of the first source in the original <c>sources</c> list in which <see cref="GroundedTextOptions.RequiredExcerpt"/> was found (<see langword="null"/> when <see cref="GroundedTextOptions.RequiredExcerptTarget"/> is used or nothing was found).</summary>
    public int? RequiredExcerptSourceIndex { get; }

    /// <summary>All indexes in the original <c>sources</c> list of sources that contain <see cref="GroundedTextOptions.RequiredExcerpt"/> (empty when <see cref="GroundedTextOptions.RequiredExcerptTarget"/> is used).</summary>
    public IReadOnlyList<int> RequiredExcerptMatchingSources { get; }

    /// <summary>Short, readable description of the result for a log or diagnostics.</summary>
    public string Describe()
    {
        var unsupportedSuffix = UnsupportedClaims.Count > 0
            ? $" In addition, {UnsupportedClaims.Count} of {Claims.Count} claims are not supported: "
              + string.Join(", ", UnsupportedClaims.Select(c => c.Kind == ClaimKind.Quote ? $"„{c.Text}”" : c.Text)) + "."
            : "";

        return Status switch
        {
            GroundedTextStatus.Grounded => Claims.Count == 0
                ? $"The text is grounded (no unsupported claims against {SourceCount} sources)."
                : $"The text is grounded (all {Claims.Count} claims are supported by {SourceCount} sources).",
            GroundedTextStatus.NoSources => "There are no non-empty sources to check the text against.",
            GroundedTextStatus.EmptyText => "The checked text is empty.",
            GroundedTextStatus.MissingRequiredExcerpt => $"The required source excerpt was not found in the target text.{unsupportedSuffix}",
            GroundedTextStatus.AmbiguousRequiredExcerpt => $"The required source excerpt is ambiguous (it occurs more than once).{unsupportedSuffix}",
            GroundedTextStatus.UngroundedClaims =>
                $"{UnsupportedClaims.Count} of {Claims.Count} claims are not supported by the sources: "
                + string.Join(", ", UnsupportedClaims.Select(c => c.Kind == ClaimKind.Quote ? $"„{c.Text}”" : c.Text)) + ".",
            _ => Status.ToString(),
        };
    }

    public bool Equals(GroundedTextCheck? other) =>
        other is not null
        && Status == other.Status
        && SourceCount == other.SourceCount
        && RequiredExcerptSourceIndex == other.RequiredExcerptSourceIndex
        && Equals(RequiredExcerptLocation, other.RequiredExcerptLocation)
        && Claims.SequenceEqual(other.Claims)
        && UnsupportedClaims.SequenceEqual(other.UnsupportedClaims)
        && RequiredExcerptMatchingSources.SequenceEqual(other.RequiredExcerptMatchingSources);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Status);
        hash.Add(SourceCount);
        hash.Add(RequiredExcerptSourceIndex);
        hash.Add(RequiredExcerptLocation);
        foreach (var c in Claims)
        {
            hash.Add(c);
        }

        foreach (var u in UnsupportedClaims)
        {
            hash.Add(u);
        }

        foreach (var idx in RequiredExcerptMatchingSources)
        {
            hash.Add(idx);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Settings for strict matching of case numbers, exhibit marks and reference symbols
/// (<see cref="AnswerVerifier.FindExactCodeMatches(string, string, ExactCodeMatchOptions?)"/>).
/// </summary>
public sealed record ExactCodeMatchOptions
{
    public const int DefaultMaxMatches = 256;
    public const int MaxAllowedMatches = 100_000;

    /// <summary>Ignore letter case (OrdinalIgnoreCase). <see langword="false"/> by default: case numbers and printed marks (such as <c>KL-506</c>) are case-sensitive.</summary>
    public bool IgnoreCase { get; init; }

    /// <summary>
    /// Treat the regular hyphen (<c>-</c>) and typographic hyphens/en dash (<c>U+2010</c>, <c>U+2011</c>, <c>U+2012</c>,
    /// <c>U+2013</c>, <c>U+2212</c>) as equivalent inside the code (protects against PDF OCR differences). <see langword="false"/> by default.
    /// </summary>
    public bool NormalizeDashes { get; init; }

    /// <summary>Maximum number of matches collected (256 by default, range 1–100,000).</summary>
    public int MaxMatches { get; init; } = DefaultMaxMatches;

    internal void Validate()
    {
        if (MaxMatches < 1 || MaxMatches > MaxAllowedMatches)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxMatches), MaxMatches, $"MaxMatches must be in [1, {MaxAllowedMatches}].");
        }
    }
}

/// <summary>A single strict occurrence of a mark or case number in a source, with exact UTF-16 indexes.</summary>
public sealed record ExactCodeMatch(
    long Start,
    int Length,
    string MatchedText,
    int? Page,
    int? PageStart);

/// <summary>Result of a strict search for a mark or case number in a text or a collection of <see cref="SourcePage"/> pages.</summary>
public sealed record ExactCodeSearchResult(
    string Code,
    IReadOnlyList<ExactCodeMatch> Matches,
    IReadOnlyList<int> MatchedPages,
    bool MatchesTruncated)
{
    public bool Found => Matches.Count > 0;

    public int MatchCount => Matches.Count;

    public bool IsUnique => !MatchesTruncated && Matches.Count == 1;

    public bool Equals(ExactCodeSearchResult? other) =>
        other is not null
        && string.Equals(Code, other.Code, StringComparison.Ordinal)
        && MatchesTruncated == other.MatchesTruncated
        && Matches.SequenceEqual(other.Matches)
        && MatchedPages.SequenceEqual(other.MatchedPages);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Code, StringComparer.Ordinal);
        hash.Add(MatchesTruncated);
        foreach (var m in Matches)
        {
            hash.Add(m);
        }

        foreach (var p in MatchedPages)
        {
            hash.Add(p);
        }

        return hash.ToHashCode();
    }
}

public static partial class AnswerVerifier
{
    private const int MaxExactCodeChars = 128;
    private static readonly SearchValues<char> CodeDashChars = SearchValues.Create(['-', '\u2010', '\u2011', '\u2012', '\u2013', '\u2212']);

    /// <summary>
    /// Deterministic, fail-closed check that a suggestion, correction or report item is grounded in a list of sources.
    /// Unlike <see cref="Verify"/>: no visible sources returns <see cref="GroundedTextStatus.NoSources"/>,
    /// an empty/invisible text returns <see cref="GroundedTextStatus.EmptyText"/>, the small numbers 0–10 are checked by default,
    /// rounding and inflected quotes are off by default, numbers in <c>[n]</c> brackets are not masked when
    /// <see cref="GroundedTextOptions.RespectCitations"/> = <see langword="false"/>, hidden characters and Unicode digits outside the BMP
    /// (such as the mathematical bold <c>U+1D7CE–U+1D7FF</c>) are normalized before the claims are checked, and the optional
    /// <see cref="GroundedTextOptions.RequiredExcerpt"/> is located separately in the target document or in each source,
    /// without joining sources.
    /// </summary>
    public static GroundedTextCheck VerifyGroundedText(
        string? text,
        IReadOnlyList<string> sources,
        GroundedTextOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var opts = options ?? new GroundedTextOptions();
        opts.Validate();

        var nonEmptySourceCount = 0;
        var sourceVisible = new bool[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            if (HasVisibleContent(sources[i]))
            {
                sourceVisible[i] = true;
                nonEmptySourceCount++;
            }
        }

        if (nonEmptySourceCount == 0)
        {
            return new GroundedTextCheck(
                GroundedTextStatus.NoSources,
                0,
                ReadOnlyCollection<Claim>.Empty,
                ReadOnlyCollection<Claim>.Empty,
                requiredExcerptLocation: null,
                requiredExcerptSourceIndex: null,
                ReadOnlyCollection<int>.Empty);
        }

        if (!HasVisibleContent(text))
        {
            return new GroundedTextCheck(
                GroundedTextStatus.EmptyText,
                nonEmptySourceCount,
                ReadOnlyCollection<Claim>.Empty,
                ReadOnlyCollection<Claim>.Empty,
                requiredExcerptLocation: null,
                requiredExcerptSourceIndex: null,
                ReadOnlyCollection<int>.Empty);
        }

        var checkText = text!;
        var needClaims = opts.CheckNumbers || opts.CheckQuotes;
        SourceText?[]? cachedSourceTexts = needClaims ? new SourceText?[sources.Count] : null;

        // 1. Check the required excerpt (for example the "before" text or a verbatim quote of what the user said).
        QuoteLocation? excerptLocation = null;
        int? excerptSourceIndex = null;
        var matchingSources = new List<int>();
        var excerptMissing = false;
        var excerptAmbiguous = false;

        if (opts.RequiredExcerpt is { } requiredExcerpt)
        {
            var locateOpts = opts.ExcerptLocateOptions ?? new QuoteLocateOptions { MaxQuoteSpan = opts.MaxQuoteSpan };
            if (opts.RequiredExcerptTarget is { } target)
            {
                excerptLocation = LocateQuote(requiredExcerpt, target, locateOpts);
                if (!excerptLocation.Found)
                {
                    excerptMissing = true;
                }
                else if (opts.RequireUniqueExcerpt && !excerptLocation.IsUnique)
                {
                    excerptAmbiguous = true;
                }
            }
            else
            {
                var minLettersMet = requiredExcerpt.Count(char.IsLetter) >= locateOpts.MinQuoteLetters;
                for (var i = 0; i < sources.Count; i++)
                {
                    if (!sourceVisible[i])
                    {
                        continue;
                    }

                    var src = sources[i];
                    QuoteLocation loc;
                    if (!minLettersMet)
                    {
                        loc = QuoteLocation.NotFound;
                    }
                    else
                    {
                        var st = opts.CheckNumbers ? SourceText.Create(src) : SourceText.CreateForQuotes(src);
                        if (cachedSourceTexts is not null)
                        {
                            cachedSourceTexts[i] = st;
                        }

                        loc = LocateQuoteCore(requiredExcerpt, st, locateOpts);
                    }

                    if (!loc.Found)
                    {
                        continue;
                    }

                    matchingSources.Add(i);
                    if (excerptLocation is null)
                    {
                        excerptLocation = loc;
                        excerptSourceIndex = i;
                    }
                }

                if (excerptLocation is null)
                {
                    excerptLocation = QuoteLocation.NotFound;
                    excerptMissing = true;
                }
                else if (opts.RequireUniqueExcerpt && (matchingSources.Count > 1 || !excerptLocation.IsUnique))
                {
                    excerptAmbiguous = true;
                }
            }
        }

        // 2. Check all claims (numbers, dates, times and quotes) in the text against the full list of sources.
        IReadOnlyList<Claim> claims;
        IReadOnlyList<Claim> unsupported;
        if (needClaims)
        {
            var verifyOptions = new AnswerVerifierOptions
            {
                Numbers = opts.CheckNumbers,
                Quotes = opts.CheckQuotes,
                IgnoreSmallIntegers = opts.IgnoreSmallIntegers,
                AllowRounding = opts.AllowRounding,
                RespectCitations = opts.RespectCitations,
                RequireValidCitedSource = opts.RequireValidCitedSource,
                MaxQuoteSpan = opts.MaxQuoteSpan,
            };

            var normalizedText = NormalizeForClaimVerification(checkText, out var textOffsetMap);
            var sourceTexts = new SourceText[sources.Count];
            for (var i = 0; i < sources.Count; i++)
            {
                var rawSource = sources[i] ?? "";
                var normalizedSource = NormalizeForClaimVerification(rawSource, out var sourceChangedMap);
                if (sourceChangedMap is null && cachedSourceTexts?[i] is { } reused)
                {
                    sourceTexts[i] = reused;
                }
                else
                {
                    sourceTexts[i] = opts.CheckNumbers
                        ? SourceText.Create(normalizedSource)
                        : SourceText.CreateForQuotes(normalizedSource);
                }
            }

            var check = VerifyCore(
                normalizedText,
                sourceTexts,
                verifyOptions,
                allowInflectedQuotes: opts.AllowInflectedQuotes,
                maskCitationReferences: opts.RespectCitations);

            if (check.Claims.Count == 0)
            {
                claims = ReadOnlyCollection<Claim>.Empty;
                unsupported = ReadOnlyCollection<Claim>.Empty;
            }
            else
            {
                var mappedClaims = new Claim[check.Claims.Count];
                List<Claim>? unsupportedList = null;
                for (var i = 0; i < check.Claims.Count; i++)
                {
                    var claim = check.Claims[i];
                    if (textOffsetMap is not null && claim.Start >= 0 && claim.Start < textOffsetMap.Length)
                    {
                        claim = claim with { Start = textOffsetMap[claim.Start] };
                    }

                    mappedClaims[i] = claim;
                    if (!claim.Supported)
                    {
                        (unsupportedList ??= []).Add(claim);
                    }
                }

                claims = Array.AsReadOnly(mappedClaims);
                unsupported = unsupportedList is null
                    ? ReadOnlyCollection<Claim>.Empty
                    : Array.AsReadOnly(unsupportedList.ToArray());
            }
        }
        else
        {
            claims = ReadOnlyCollection<Claim>.Empty;
            unsupported = ReadOnlyCollection<Claim>.Empty;
        }

        var status = excerptMissing
            ? GroundedTextStatus.MissingRequiredExcerpt
            : excerptAmbiguous
                ? GroundedTextStatus.AmbiguousRequiredExcerpt
                : unsupported.Count > 0
                    ? GroundedTextStatus.UngroundedClaims
                    : GroundedTextStatus.Grounded;

        return new GroundedTextCheck(
            status,
            nonEmptySourceCount,
            claims,
            unsupported,
            excerptLocation,
            excerptSourceIndex,
            matchingSources.Count == 0 ? ReadOnlyCollection<int>.Empty : Array.AsReadOnly(matchingSources.ToArray()));
    }

    /// <summary>
    /// Finds exact occurrences of an exhibit mark, case number or symbol (such as <c>KL-506</c>, <c>III KK 6/14</c>)
    /// in a single text with strict identifier boundaries.
    /// It rejects longer symbols extended with a letter, a digit (including Roman <c>Nl</c> and ones outside the BMP), a hyphen (including the
    /// soft hyphen <c>U+00AD</c>), a slash (also <c>U+2044</c>/<c>U+2215</c>), an underscore, a combining mark or
    /// the separator <c>.</c>/<c>:</c> before another code character (such as <c>KL-5067</c>, <c>KL-506/2</c>, <c>KL-506-2</c>,
    /// <c>KL-506.2</c>, <c>KL-506./2</c>, <c>A/KL-506</c>, <c>KL-506\u200B7</c>), while allowing regular sentence punctuation
    /// (<c>KL-506.</c>, <c>(KL-506),</c>, <c>„KL-506”;</c>, <c>KL-506:</c>, <c>⚠️KL-506</c>).
    /// White space inside the code (such as the single space in <c>III KK 6/14</c>) is compared literally, without normalization.
    /// </summary>
    public static ExactCodeSearchResult FindExactCodeMatches(
        string code,
        string source,
        ExactCodeMatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var opts = options ?? new ExactCodeMatchOptions();
        opts.Validate();
        var validatedCode = ValidateExactCode(code);

        if (source.Length < validatedCode.Length)
        {
            return new ExactCodeSearchResult(
                validatedCode,
                ReadOnlyCollection<ExactCodeMatch>.Empty,
                ReadOnlyCollection<int>.Empty,
                MatchesTruncated: false);
        }

        var matches = new List<ExactCodeMatch>();
        var truncated = ScanExactCodeInText(
            validatedCode,
            source,
            pageNumber: null,
            pageCumulativeOffset: 0,
            opts,
            matches);

        return new ExactCodeSearchResult(
            validatedCode,
            matches.Count == 0 ? ReadOnlyCollection<ExactCodeMatch>.Empty : Array.AsReadOnly(matches.ToArray()),
            ReadOnlyCollection<int>.Empty,
            truncated);
    }

    /// <summary>
    /// Finds exact occurrences of an exhibit mark or case number in a document split into pages
    /// (<see cref="SourcePage"/>), without joining the pages into one LOH buffer and without false matches across a page boundary.
    /// Returns the UTF-16 indexes on the page (<see cref="ExactCodeMatch.PageStart"/>, ready for
    /// <see cref="VerifySpan(IReadOnlyList{SourcePage}, int, int, int, string?, string?, bool)"/> when page numbers are unique,
    /// or for the single-text <see cref="VerifySpan(string, int, int, string?, string?, bool)"/> when page numbers
    /// repeat), the 64-bit total offset (<see cref="ExactCodeMatch.Start"/>) and the unique list of matched pages
    /// (<see cref="ExactCodeSearchResult.MatchedPages"/>) in the order in which they were encountered.
    /// </summary>
    public static ExactCodeSearchResult FindExactCodeMatches(
        string code,
        IReadOnlyList<SourcePage> pages,
        ExactCodeMatchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var opts = options ?? new ExactCodeMatchOptions();
        opts.Validate();
        var validatedCode = ValidateExactCode(code);

        if (pages.Count == 0)
        {
            return new ExactCodeSearchResult(
                validatedCode,
                ReadOnlyCollection<ExactCodeMatch>.Empty,
                ReadOnlyCollection<int>.Empty,
                MatchesTruncated: false);
        }

        var matches = new List<ExactCodeMatch>();
        var matchedPages = new List<int>();
        var seenPages = new HashSet<int>();
        var truncated = false;
        long cumulativeOffset = 0;

        for (var i = 0; i < pages.Count; i++)
        {
            if (i > 0)
            {
                cumulativeOffset += 2; // "\n\n" as in SourceText.CreatePages / LocateQuote
            }

            var page = pages[i];
            var text = page?.Text ?? "";
            var pageNumber = page?.Number ?? i + 1;

            if (text.Length >= validatedCode.Length)
            {
                var beforeCount = matches.Count;
                var pageTruncated = ScanExactCodeInText(
                    validatedCode,
                    text,
                    pageNumber,
                    cumulativeOffset,
                    opts,
                    matches);

                if (matches.Count > beforeCount && seenPages.Add(pageNumber))
                {
                    matchedPages.Add(pageNumber);
                }

                if (pageTruncated)
                {
                    truncated = true;
                    break;
                }
            }

            cumulativeOffset += text.Length;
        }

        return new ExactCodeSearchResult(
            validatedCode,
            matches.Count == 0 ? ReadOnlyCollection<ExactCodeMatch>.Empty : Array.AsReadOnly(matches.ToArray()),
            matchedPages.Count == 0 ? ReadOnlyCollection<int>.Empty : Array.AsReadOnly(matchedPages.ToArray()),
            truncated);
    }

    internal static bool HasVisibleContent(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var span = value.AsSpan();
        while (!span.IsEmpty)
        {
            var status = Rune.DecodeFromUtf16(span, out var rune, out var consumed);
            if (status != OperationStatus.Done)
            {
                span = span[1..];
                continue;
            }

            if (!Rune.IsWhiteSpace(rune) && !UntrustedData.IsHiddenRune(rune))
            {
                return true;
            }

            span = span[consumed..];
        }

        return false;
    }

    /// <summary>
    /// Normalizes text for the extraction of numbers, dates and times in <see cref="VerifyGroundedText"/>: removes hidden
    /// Unicode characters and unpaired surrogates (such as <c>4\u200B5%</c> → <c>45%</c>) and converts non-ASCII decimal digits
    /// (including the astral <c>U+1D7CE–U+1D7FF</c> and full-width ones) and full-width numeric punctuation to ASCII,
    /// keeping a map of UTF-16 offsets to the original (zero allocations for regular text).
    /// </summary>
    private static string NormalizeForClaimVerification(string input, out int[]? offsetMap)
    {
        offsetMap = null;
        if (input.Length == 0)
        {
            return input;
        }

        var needsNormalization = false;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c < 0x80)
            {
                if ((c < 0x20 && c is not ('\r' or '\n' or '\t')) || c == 0x7F)
                {
                    needsNormalization = true;
                    break;
                }

                continue;
            }

            if (char.IsSurrogate(c)
                || c is '\uFF05' or '\uFF0C' or '\uFF0D' or '\uFF0E' or '\uFF1A'
                || CharUnicodeInfo.GetDecimalDigitValue(c) >= 0)
            {
                needsNormalization = true;
                break;
            }

            if (Rune.TryCreate(c, out var bmpRune) && UntrustedData.IsHiddenRune(bmpRune))
            {
                needsNormalization = true;
                break;
            }
        }

        if (!needsNormalization)
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        var map = new List<int>(input.Length);
        Span<char> encodeBuf = stackalloc char[2];
        var pos = 0;

        while (pos < input.Length)
        {
            var status = Rune.DecodeFromUtf16(input.AsSpan(pos), out var rune, out var consumed);
            if (status != OperationStatus.Done)
            {
                pos++;
                continue;
            }

            if (UntrustedData.IsHiddenRune(rune))
            {
                pos += consumed;
                continue;
            }

            var digit = CharUnicodeInfo.GetDecimalDigitValue(input, pos);
            if (digit is >= 0 and <= 9)
            {
                sb.Append((char)('0' + digit));
                map.Add(pos);
                pos += consumed;
                continue;
            }

            if (rune.Value is '\uFF05' or '\uFF0C' or '\uFF0D' or '\uFF0E' or '\uFF1A')
            {
                var folded = rune.Value switch
                {
                    '\uFF05' => '%',
                    '\uFF0C' => ',',
                    '\uFF0D' => '-',
                    '\uFF0E' => '.',
                    _ => ':',
                };
                sb.Append(folded);
                map.Add(pos);
                pos += consumed;
                continue;
            }

            var written = rune.EncodeToUtf16(encodeBuf);
            for (var k = 0; k < written; k++)
            {
                sb.Append(encodeBuf[k]);
                map.Add(pos + k);
            }

            pos += consumed;
        }

        offsetMap = map.ToArray();
        return sb.ToString();
    }

    private static string ValidateExactCode(string code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code, nameof(code));

        // Regular ASCII spaces at the ends cannot hide disallowed characters; the quick trim protects against a million spaces.
        var span = code.AsSpan().Trim(' ');
        if (span.IsEmpty)
        {
            throw new ArgumentException("The code to search for must not be empty.", nameof(code));
        }

        var scan = span;
        while (!scan.IsEmpty)
        {
            var status = Rune.DecodeFromUtf16(scan, out var rune, out var consumed);
            if (status != OperationStatus.Done
                || UntrustedData.IsHiddenRune(rune)
                || rune.Value is '\r' or '\n' or '\t' or 0x2028 or 0x2029)
            {
                throw new ArgumentException("The code to search for contains disallowed control characters, hidden characters, line breaks or unpaired surrogates.", nameof(code));
            }

            scan = scan[consumed..];
        }

        var trimmedSpan = span.Trim();
        if (trimmedSpan.IsEmpty || trimmedSpan.Length > MaxExactCodeChars)
        {
            throw new ArgumentException($"The code to search for must have from 1 to {MaxExactCodeChars} characters.", nameof(code));
        }

        if (Rune.DecodeFromUtf16(trimmedSpan, out var firstRune, out _) != OperationStatus.Done
            || Rune.GetUnicodeCategory(firstRune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
        {
            throw new ArgumentException("The code to search for must not start with a combining mark.", nameof(code));
        }

        return trimmedSpan.ToString();
    }

    private static bool ScanExactCodeInText(
        string code,
        string text,
        int? pageNumber,
        long pageCumulativeOffset,
        ExactCodeMatchOptions options,
        List<ExactCodeMatch> matches)
    {
        var comparison = options.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizeDashes = options.NormalizeDashes && code.AsSpan().IndexOfAny(CodeDashChars) >= 0;

        string[]? dashSegments = null;
        var anchorSegmentIndex = -1;
        var anchorCharOffset = 0;
        if (normalizeDashes)
        {
            dashSegments = SplitOnDashes(code, out anchorSegmentIndex, out anchorCharOffset);
        }

        var cursor = 0;
        var codeLen = code.Length;
        while (cursor <= text.Length - codeLen)
        {
            int idx;
            if (!normalizeDashes)
            {
                idx = text.IndexOf(code, cursor, comparison);
                if (idx < 0)
                {
                    break;
                }

                if (!HasCleanCodeBoundaries(text, idx, codeLen))
                {
                    cursor = StepOverUtf16Char(text, idx);
                    continue;
                }
            }
            else
            {
                idx = FindNextDashNormalizedMatch(text, cursor, codeLen, dashSegments!, anchorSegmentIndex, anchorCharOffset, comparison);
                if (idx < 0)
                {
                    break;
                }
            }

            if (matches.Count >= options.MaxMatches)
            {
                return true;
            }

            var matched = text.Substring(idx, codeLen);
            matches.Add(new ExactCodeMatch(
                Start: pageNumber is null ? (long)idx : pageCumulativeOffset + idx,
                Length: codeLen,
                MatchedText: matched,
                Page: pageNumber,
                PageStart: pageNumber is null ? null : idx));

            cursor = idx + codeLen;
        }

        return false;
    }

    private static int StepOverUtf16Char(string text, int idx) =>
        idx + (char.IsHighSurrogate(text[idx]) && idx + 1 < text.Length && char.IsLowSurrogate(text[idx + 1]) ? 2 : 1);

    private static string[] SplitOnDashes(string code, out int anchorSegmentIndex, out int anchorCharOffset)
    {
        var parts = new List<string>();
        var segStart = 0;
        for (var i = 0; i < code.Length; i++)
        {
            if (CodeDashChars.Contains(code[i]))
            {
                parts.Add(code[segStart..i]);
                segStart = i + 1;
            }
        }

        parts.Add(code[segStart..]);
        var arr = parts.ToArray();

        // The longest non-empty segment is used as a fast IndexOf anchor.
        anchorSegmentIndex = -1;
        anchorCharOffset = 0;
        var bestLen = 0;
        var offset = 0;
        for (var i = 0; i < arr.Length; i++)
        {
            if (arr[i].Length > bestLen)
            {
                bestLen = arr[i].Length;
                anchorSegmentIndex = i;
                anchorCharOffset = offset;
            }

            offset += arr[i].Length + 1;
        }

        return arr;
    }

    private static int FindNextDashNormalizedMatch(
        string text,
        int cursor,
        int codeLen,
        string[] segments,
        int anchorSegmentIndex,
        int anchorCharOffset,
        StringComparison comparison)
    {
        if (anchorSegmentIndex < 0)
        {
            // The code consists only of hyphens: a linear O(N) scan that jumps past the mismatching character.
            var pos = cursor;
            while (pos <= text.Length - codeLen)
            {
                var rel = text.AsSpan(pos).IndexOfAny(CodeDashChars);
                if (rel < 0)
                {
                    return -1;
                }

                var candidate = pos + rel;
                if (candidate > text.Length - codeLen)
                {
                    return -1;
                }

                var mismatch = -1;
                for (var k = 1; k < codeLen; k++)
                {
                    if (!CodeDashChars.Contains(text[candidate + k]))
                    {
                        mismatch = k;
                        break;
                    }
                }

                if (mismatch >= 0)
                {
                    pos = candidate + mismatch + 1;
                    continue;
                }

                if (HasCleanCodeBoundaries(text, candidate, codeLen))
                {
                    return candidate;
                }

                pos = candidate + 1;
            }

            return -1;
        }

        var anchor = segments[anchorSegmentIndex];
        var searchFrom = cursor + anchorCharOffset;
        var maxAnchorStart = text.Length - (codeLen - anchorCharOffset);
        while (searchFrom <= maxAnchorStart)
        {
            var foundAnchor = text.IndexOf(anchor, searchFrom, comparison);
            if (foundAnchor < 0 || foundAnchor > maxAnchorStart)
            {
                return -1;
            }

            var candidateStart = foundAnchor - anchorCharOffset;
            if (candidateStart < cursor)
            {
                searchFrom = foundAnchor + 1;
                continue;
            }

            // O(1) boundary checks before comparing segments quickly reject repetitive sequences such as "A-A-A-A...".
            if (HasCleanCodeBoundaries(text, candidateStart, codeLen)
                && MatchesDashSegmentsAt(text, candidateStart, segments, anchorSegmentIndex, comparison))
            {
                return candidateStart;
            }

            searchFrom = foundAnchor + 1;
        }

        return -1;
    }

    private static bool MatchesDashSegmentsAt(
        string text,
        int start,
        string[] segments,
        int anchorSegmentIndex,
        StringComparison comparison)
    {
        var pos = start;
        for (var i = 0; i < segments.Length; i++)
        {
            if (i > 0)
            {
                if (!CodeDashChars.Contains(text[pos]))
                {
                    return false;
                }

                pos++;
            }

            var seg = segments[i];
            if (seg.Length > 0)
            {
                if (i != anchorSegmentIndex && !text.AsSpan(pos, seg.Length).Equals(seg.AsSpan(), comparison))
                {
                    return false;
                }

                pos += seg.Length;
            }
        }

        return true;
    }

    private static bool HasCleanCodeBoundaries(string text, int start, int length)
    {
        var end = start + length;
        if (SplitsSurrogatePair(text, start) || SplitsSurrogatePair(text, end))
        {
            return false;
        }

        return HasCleanLeftBoundary(text, start) && HasCleanRightBoundary(text, end);
    }

    private static bool HasCleanLeftBoundary(string text, int index)
    {
        if (!TryReadPreviousVisibleRune(text, index, out var rune, out var runeStart, out var hitCombining))
        {
            return !hitCombining;
        }

        if (IsForbiddenAdjacentCodeRune(rune))
        {
            return false;
        }

        // A dot or colon right before the code is not allowed when a code character, a colon or an NFD diacritic is adjacent on its left (such as 2.KL-506, A::KL-506, a\u0328.KL-506).
        if (rune.Value is '.' or ':' or '\uFF0E' or '\uFF1A')
        {
            var hasBefore = TryReadPreviousVisibleRune(text, runeStart, out var beforeSep, out _, out var beforeCombining);
            if (beforeCombining
                || (hasBefore && (IsForbiddenAdjacentCodeRune(beforeSep) || beforeSep.Value is ':' or '\uFF1A')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasCleanRightBoundary(string text, int index)
    {
        if (!TryReadNextVisibleRune(text, index, out var rune, out var runeEnd, out var hitCombining))
        {
            return !hitCombining;
        }

        if (IsForbiddenAdjacentCodeRune(rune))
        {
            return false;
        }

        // A dot or colon after the code is regular sentence punctuation ("KL-506.", "KL-506...", "KL-506: description"),
        // unless a code character, a colon or a combining mark follows it ("KL-506.2", "KL-506./2", "KL-506::2", "KL-506.\u03012").
        if (rune.Value is '.' or ':' or '\uFF0E' or '\uFF1A')
        {
            var hasAfter = TryReadNextVisibleRune(text, runeEnd, out var afterSep, out _, out var afterCombining);
            if (afterCombining
                || (hasAfter && (IsForbiddenAdjacentCodeRune(afterSep) || afterSep.Value is ':' or '\uFF1A')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsForbiddenAdjacentCodeRune(Rune rune)
    {
        if (Rune.IsLetterOrDigit(rune))
        {
            return true;
        }

        var cp = rune.Value;
        if (cp is '-' or '\u00AD' or '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2212'
            or '\uFE63' or '\uFF0D' or '/' or '\u2044' or '\u2215' or '\uFF0F'
            or '\\' or '\uFF3C' or '_')
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark
            or UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.LetterNumber;
    }

    private static bool TryReadPreviousVisibleRune(string text, int endExclusive, out Rune rune, out int runeStart, out bool hitCombining)
    {
        rune = default;
        runeStart = endExclusive;
        hitCombining = false;
        var pos = endExclusive;

        while (pos > 0)
        {
            var start = pos - 1;
            if (char.IsLowSurrogate(text[start]) && start > 0 && char.IsHighSurrogate(text[start - 1]))
            {
                start--;
            }

            var status = Rune.DecodeFromUtf16(text.AsSpan(start, pos - start), out var decoded, out _);
            if (status != OperationStatus.Done)
            {
                pos = start;
                continue;
            }

            // The soft hyphen (SHY) is treated as a visible hyphen that splits a word/code, not as a hidden character.
            if (decoded.Value == 0x00AD)
            {
                rune = decoded;
                runeStart = start;
                return true;
            }

            // Hidden characters (including VS16 variation selectors on a preceding emoji, such as ⚠️KL-506) are skipped before testing for combining marks.
            if (UntrustedData.IsHiddenRune(decoded))
            {
                pos = start;
                continue;
            }

            var cat = Rune.GetUnicodeCategory(decoded);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                hitCombining = true;
                return false;
            }

            rune = decoded;
            runeStart = start;
            return true;
        }

        return false;
    }

    private static bool TryReadNextVisibleRune(string text, int startIndex, out Rune rune, out int runeEnd, out bool hitCombining)
    {
        rune = default;
        runeEnd = startIndex;
        hitCombining = false;
        var pos = startIndex;

        while (pos < text.Length)
        {
            var status = Rune.DecodeFromUtf16(text.AsSpan(pos), out var decoded, out var consumed);
            if (status != OperationStatus.Done)
            {
                pos++;
                continue;
            }

            if (decoded.Value == 0x00AD)
            {
                rune = decoded;
                runeEnd = pos + consumed;
                return true;
            }

            if (UntrustedData.IsHiddenRune(decoded))
            {
                pos += consumed;
                continue;
            }

            var cat = Rune.GetUnicodeCategory(decoded);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                hitCombining = true;
                return false;
            }

            rune = decoded;
            runeEnd = pos + consumed;
            return true;
        }

        return false;
    }
}

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Ziarno.Polish;
using Ziarno.Tools;

namespace Ziarno.Verification;

/// <summary>Kind of claim checked in an answer.</summary>
public enum ClaimKind
{
    /// <summary>Quote in quotation marks („…”, "…"); it must appear verbatim in the source.</summary>
    Quote,

    /// <summary>
    /// A number (amount, percentage, identifier), a date or a time; it must appear in the source with the same value. A date („4.11.2026”,
    /// „4 listopada 2026 r.”) is one claim with <see cref="Claim.Date"/>, compared with the dates in the source.
    /// </summary>
    Number,
}

/// <summary>One claim from the answer and the result of checking it.</summary>
/// <param name="Kind">Quote or number.</param>
/// <param name="Text">Text from the answer (a quote without quotation marks, a number with its multiplier such as „1,2 mln”, also with its minus
/// sign when it is unsupported, a date as written in the answer).</param>
/// <param name="Supported">Whether it is in the sources (when the sentence has [n] citations, in the sources cited by that sentence).</param>
/// <param name="Approximate">
/// The number matches after rounding to the significant digits used in the answer („ok. 1,2 mln” against „1 234 567”), or a short quoted
/// term matches in another grammatical form („informację handlową” against „informacja handlowa”).
/// </param>
/// <param name="Source">Index of the source (from 0) in which the claim was found.</param>
/// <param name="Start">Position in the answer.</param>
public sealed record Claim(ClaimKind Kind, string Text, bool Supported, bool Approximate, int? Source, int Start)
{
    /// <summary>Source page on which the claim was found (<see cref="AnswerVerifier.VerifyPages"/>); null when the source has no pages.</summary>
    public int? Page { get; init; }

    /// <summary>Date of a date claim; null for an ordinary number or a date without a year (the day and month are in <see cref="Text"/>).</summary>
    public DateOnly? Date { get; init; }

    /// <summary>
    /// The calculation that gives an unsupported number ("9,400.00 + 1,250.00" for "10,650.00 in total"); null when none was found or the number
    /// is in the source. The operands are in the source and in the answer, or in one row of the source. Such a number is still not
    /// <see cref="Supported"/>: an application may show it as calculated, but the code does not know whether the model added the right items.
    /// </summary>
    public string? Calculation { get; init; }
}

/// <summary>Result of checking an answer.</summary>
public sealed record AnswerCheck(IReadOnlyList<Claim> Claims)
{
    /// <summary>
    /// All checked quotes and numbers are in the sources. Also <c>true</c> when the answer has nothing to check, so look at
    /// <see cref="NothingChecked"/> before showing "verified".
    /// </summary>
    public bool AllSupported => Claims.All(c => c.Supported);

    /// <summary>The answer had no quote or number to check, so <see cref="AllSupported"/> confirms nothing.</summary>
    public bool NothingChecked => Claims.Count == 0;

    /// <summary>Claims not supported by the sources.</summary>
    public IEnumerable<Claim> Unsupported => Claims.Where(c => !c.Supported);

    /// <summary>Short description for a log or a user interface (how many claims lack support, and which ones).</summary>
    public string Describe() => NothingChecked
        ? (ZiarnoTexts.Polish
            ? "W odpowiedzi nie ma cytatów ani liczb do sprawdzenia."
            : "The answer has no quotes or numbers to check.")
        : AllSupported
        ? (ZiarnoTexts.Polish
            ? $"Wszystkie twierdzenia ({Claims.Count}) mają pokrycie w źródłach."
            : $"All claims ({Claims.Count}) are supported by the sources.")
        : (ZiarnoTexts.Polish
            ? $"{Unsupported.Count()} z {Claims.Count} twierdzeń bez pokrycia w źródłach: "
            : $"{Unsupported.Count()} of {Claims.Count} claims are not supported by the sources: ")
          + string.Join(", ", Unsupported.Select(c => c.Kind != ClaimKind.Quote ? (c.Calculation is null ? c.Text : $"{c.Text} (= {c.Calculation})") : ZiarnoTexts.Polish ? $"„{c.Text}”" : $"\"{c.Text}\"")) + ".";
}

/// <summary>Settings of <see cref="AnswerVerifier"/>.</summary>
public sealed record AnswerVerifierOptions
{
    /// <summary>Check quotes in quotation marks.</summary>
    public bool Quotes { get; init; } = true;

    /// <summary>Check numbers.</summary>
    public bool Numbers { get; init; } = true;

    /// <summary>
    /// A number in the answer that matches after rounding to its significant digits („ok. 1,2 mln” against „1 234 567”) counts as
    /// supported and is marked with <see cref="Claim.Approximate"/>. This applies only to approximate notation: with a multiplier, with
    /// a decimal part, or after a word such as „ok.”, „około”, „prawie”. A bare „1000 zł” must match exactly.
    /// </summary>
    public bool AllowRounding { get; init; } = true;

    /// <summary>
    /// Skip the integers 0–10, because enumerations and point numbers would cause false alarms. A signed negative number, a decimal amount
    /// and a period ("7 days", "seven days") are always checked. The source has to give a period of the same length.
    /// </summary>
    public bool IgnoreSmallIntegers { get; init; } = true;

    /// <summary>Check a sentence with [n] citations only against sources n (numbered from 1, as in RAG answers).</summary>
    public bool RespectCitations { get; init; } = true;

    /// <summary>
    /// When a sentence contains citations, require at least one source that exists. By default, a sentence whose citation numbers are all
    /// out of range is checked against all sources. Works together with <see cref="RespectCitations"/>.
    /// </summary>
    public bool RequireValidCitedSource { get; init; }

    /// <summary>
    /// Scope of checking numbers in a sentence with a quote. <c>true</c>: a number (or date) in a sentence that contains a quote in quotation
    /// marks is supported only when it stands in the source fragment matched to a quote of that sentence (for example the price in the quoted
    /// offer line, not in a catalog provided alongside). When the quote is not found, or matches only in an inflected form, the number is
    /// unsupported. Sentences without a quote are checked as usual. <c>false</c> by default: the number may be anywhere in the sources of the sentence.
    /// </summary>
    public bool NumbersInQuotedFragment { get; init; }

    /// <summary>
    /// Largest distance (in characters of the source text) from the start of the first to the end of the last part of a quote with an ellipsis.
    /// Beyond it the quote is a splice of different places in the document („nie wymaga […] 500 000 zł”), not a quote. For long quotes the
    /// limit grows to 4 × the quote length. Null by default (no limit); <see cref="AnswerVerifier.VerifyEvidence(string?, IEnumerable{EvidenceValue}, IReadOnlyList{SourcePage}, int?, EvidenceOptions?)"/> uses 800.
    /// </summary>
    public int? MaxQuoteSpan { get; init; }
}

/// <summary>
/// Checks in code that the quotes and numbers in a model's answer really are in the sources (RAG fragments, tool results,
/// messages from a database): deterministic, free of charge, without an LLM judge. The number parsing targets Polish text. Numbers are
/// compared by value, not as strings: „1 230,00 zł” = „1230 zł”, „1,2 mln” = „1 200 000”, „3,2%” = „3.2 %”, „12,500.00” = 12500, while „12”
/// does NOT match „12 345” (a partial token). A minus sign added to a number that the source never states as negative is unsupported, and so
/// is a number without a minus sign that the source gives only as negative („-120,00”, „−120,00”, „120,00-”, „(120,00)”), unless a word in the
/// answer says it („strata 1 200 zł” against „-1 200 zł”). Dates („4.11.2026”, „2026-11-04”, „4 listopada 2026 r.”) are separate
/// claims compared with the dates in the source, and parts of dates and times in the source do not support ordinary numbers. A quote may contain an ellipsis
/// („[…]”, „...”): its parts must appear in the same source, in order. Hyphenated line breaks („zabezpie- czenia”) and Markdown markers do
/// not get in the way. Typical uses: verifiable numbers in report citations, verbatim quotes from conversations,
/// the rule that the model calculates nothing and takes numbers only from tools, and quotes and values from paged documents.
/// </summary>
public static partial class AnswerVerifier
{
    private const int MinQuoteLetters = 3;

    // A short quote (up to 4 words) is usually a term inflected to fit the sentence, while the source has it in the nominative. In an answer
    // benchmark this was the only cause of false alarms on quotes for one of the tested models.
    private const int MaxInflectedQuoteWords = 4;

    // Parts of a quote with an ellipsis that are further apart than this many characters (and more than 4 × the quote length) are a splice of
    // different places in the document, not a quote. Used only in VerifyEvidence (example: „nie wymaga […] 500 000 zł”).
    private const int MaxEvidenceSpan = 800;

    /// <summary>Checks an answer against the sources (indexes from 0; the citation [n] in a sentence points to source n−1).</summary>
    public static AnswerCheck Verify(string answer, IReadOnlyList<string> sources, AnswerVerifierOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(sources);
        return VerifyCore(answer, [.. sources.Select(s => SourceText.CreateWithDecodedStrings(s ?? ""))], options ?? new AnswerVerifierOptions());
    }

    /// <summary>
    /// Checks an answer against one document split into pages or parts. A quote may cross a page boundary, and every claim that is
    /// found has <see cref="Claim.Page"/>, the number of the page it stands on (for a quote, the page where it starts).
    /// Citations [n] in the answer do not select pages (there is a single source with index 0).
    /// </summary>
    public static AnswerCheck VerifyPages(string answer, IReadOnlyList<SourcePage> pages, AnswerVerifierOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(pages);
        return VerifyCore(answer, [SourceText.Create(pages)], options ?? new AnswerVerifierOptions());
    }

    /// <summary>
    /// Checks a row of structured extraction: whether the quote given by the model is in the document (first on the page
    /// <paramref name="statedPage"/>, then anywhere) and where the extracted values stand: in the quoted fragment of the document, on the page of
    /// the quote, elsewhere or nowhere. The document is the source of truth: a number present only in the quote text from the model (for example
    /// in the part after „…” that is not next to the quoted sentence in the document) is not "in the quote". Parts of the quote without letters
    /// (a bare number after „…”) do not locate the quote, and parts more than 800 characters apart are a splice, not a quote.
    /// </summary>
    /// <param name="quote">Quote from the extraction (a verbatim fragment of the document; may have „…” between parts).</param>
    /// <param name="values">Extracted numbers and dates to find in the document.</param>
    /// <param name="pages">The document as pages or parts (number → text).</param>
    /// <param name="statedPage">Page given by the model (null when it gave none).</param>
    public static EvidenceCheck VerifyEvidence(string? quote, IEnumerable<EvidenceValue> values, IReadOnlyList<SourcePage> pages, int? statedPage = null) =>
        VerifyEvidence(quote, values, pages, statedPage, null);

    /// <summary>
    /// <see cref="VerifyEvidence(string?, IEnumerable{EvidenceValue}, IReadOnlyList{SourcePage}, int?)"/> with settings:
    /// <see cref="EvidenceOptions.QuoteParts"/> separately checks the parts of a quote spliced with ellipses from different places in the document
    /// (<see cref="QuoteCheck.Coverage"/>, <see cref="QuoteCheck.Parts"/>, <see cref="QuoteCheck.Describe"/>).
    /// </summary>
    public static EvidenceCheck VerifyEvidence(
        string? quote, IEnumerable<EvidenceValue> values, IReadOnlyList<SourcePage> pages, int? statedPage, EvidenceOptions? options)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(pages);
        if (options is { MinPartWords: < 2 })
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MinPartWords, "EvidenceOptions.MinPartWords: at least 2 words are required.");
        }

        var source = SourceText.Create(pages);
        List<Span>? match = null;
        if (quote is not null && quote.Count(char.IsLetter) >= MinQuoteLetters)
        {
            match = FindQuoteWithStatedPage(quote, source, statedPage, skipLetterless: true, MaxEvidenceSpan);
            if (match is null && WithoutBlockquoteMarkers(quote) is { } unmarked)
            {
                quote = unmarked;
                match = FindQuoteWithStatedPage(quote, source, statedPage, skipLetterless: true, MaxEvidenceSpan);
            }

            if (match is null && TryStripInjectedPageMarkers(quote, out var cleaned) && cleaned.Count(char.IsLetter) >= MinQuoteLetters)
            {
                match = FindQuoteWithStatedPage(cleaned, source, statedPage, skipLetterless: true, MaxEvidenceSpan);
            }
        }

        // Positions in the original text (joined pages), from the start of the first to the end of the last part of the quote.
        var parts = match?.Select(source.ToOriginal).ToList() ?? [];
        int? firstPage = parts.Count > 0 ? source.PageAt(parts[0].Start) : null;
        int? lastPage = parts.Count > 0 ? source.PageAt(parts[^1].Start + Math.Max(0, parts[^1].Length - 1)) : null;

        // Pages of the quote by their place in the document: the numbers on them may have gaps, repeat or go down.
        HashSet<int> quotePages = parts.Count > 0
            ? [.. source.PageIndexes(parts[0].Start, parts[^1].Start + Math.Max(0, parts[^1].Length - 1))]
            : [];
        var quoteCheck = new QuoteCheck(parts.Count > 0, firstPage, lastPage, statedPage)
        {
            Coverage = parts.Count > 0 ? QuoteCoverage.Whole : QuoteCoverage.None,
            OnStatedPage = statedPage is { } stated && quotePages.Any(i => source.PageNumbers![i] == stated),
        };

        // Parts mode: the quote is not in one place, so each part is searched separately in the whole document.
        if (parts.Count == 0 && options is { QuoteParts: true } && quote is not null)
        {
            var checkedParts = QuoteParts(quote, source, statedPage, options.MinPartWords);
            if (checkedParts.Count >= 2)
            {
                var coverage = checkedParts.All(p => p.Check.Found) ? QuoteCoverage.AllParts
                    : checkedParts.Any(p => p.Check.Found) ? QuoteCoverage.SomeParts
                    : QuoteCoverage.None;
                quoteCheck = quoteCheck with { Coverage = coverage, Parts = [.. checkedParts.Select(p => p.Check)] };
                if (coverage == QuoteCoverage.AllParts)
                {
                    // Extracted values are searched for in the found parts and on their pages.
                    parts = [.. checkedParts.Select(p => p.Span!.Value)];
                    quotePages = [.. parts.SelectMany(p => source.PageIndexes(p.Start, p.Start + Math.Max(0, p.Length - 1)))];
                }
            }
        }

        var checks = new List<EvidenceValueCheck>();
        foreach (var value in values)
        {
            var positions = source.Positions(value).ToList();
            if (positions.Count == 0)
            {
                checks.Add(new EvidenceValueCheck(value, EvidenceLocation.Missing, null) { OnlyNegative = source.Positions(value, anySign: true).Any() });
                continue;
            }

            var inQuote = positions.Where(p => parts.Any(part => p.Start >= part.Start && p.Start + p.Length <= part.Start + part.Length)).ToList();
            var onPage = positions.Where(p => source.PageIndexes(p.Start, p.Start).Any(quotePages.Contains)).ToList();
            checks.Add(inQuote.Count > 0 ? new EvidenceValueCheck(value, EvidenceLocation.InQuote, source.PageAt(inQuote[0].Start))
                : onPage.Count > 0 ? new EvidenceValueCheck(value, EvidenceLocation.OnQuotePage, source.PageAt(onPage[0].Start))
                : new EvidenceValueCheck(value, EvidenceLocation.InSource,
                    source.PageAt(parts.Count > 0 ? positions.MinBy(p => Math.Abs(p.Start - parts[0].Start)).Start : positions[0].Start)));
        }

        return new EvidenceCheck(quoteCheck, checks);
    }

    /// <summary>
    /// Parts of the quote separated by ellipses, each searched separately: first from the page given by the model (with the next one), then in
    /// the whole document. A part with fewer than <paramref name="minWords"/> words containing letters is not searched for (<see cref="QuotePartCheck.TooShort"/>).
    /// </summary>
    private static List<(QuotePartCheck Check, Span? Span)> QuoteParts(string quote, SourceText source, int? statedPage, int minWords)
    {
        var result = new List<(QuotePartCheck, Span?)>();
        foreach (var (raw, cut) in SplitAtEllipsis(quote))
        {
            var text = raw.Trim();
            if (Trim(Normalize(text).Text).Length == 0)
            {
                continue;
            }

            var wordCount = Words().Matches(text).Count(m => m.Value.Count(char.IsLetter) >= 2);
            if (wordCount < minWords)
            {
                // A page label alone between ellipses (for example „A […] [strona 14] […] B”) does not break AllParts, while
                // „A […] [strona 14]” leaves 1 part (< 2) and still fails closed (Coverage = None).
                if (TryStripInjectedPageMarkers(text, out _, out var markerOnly, null) || !markerOnly)
                {
                    result.Add((new QuotePartCheck(text, false, null, null, TooShort: true), null));
                }

                continue;
            }

            var found = FindQuoteWithStatedPage(cut ? text + "…" : text, source, statedPage, skipLetterless: true, maxSpan: null);
            var strippedTooShort = false;
            if (found is not { Count: > 0 })
            {
                if (TryStripInjectedPageMarkers(text, out var cleaned, out var strippedAll, null))
                {
                    if (Words().Matches(cleaned).Count(m => m.Value.Count(char.IsLetter) >= 2) >= minWords)
                    {
                        found = FindQuoteWithStatedPage(cleaned, source, statedPage, skipLetterless: true, maxSpan: null);
                    }
                    else
                    {
                        strippedTooShort = true;
                    }
                }
                else if (strippedAll)
                {
                    continue;
                }
            }

            if (found is not { Count: > 0 })
            {
                result.Add((new QuotePartCheck(text, false, null, null, TooShort: strippedTooShort), null));
                continue;
            }

            var span = source.ToOriginal(new Span(found[0].Start, found[^1].Start + found[^1].Length - found[0].Start));

            // A part matched to a place already covered by another part (the same fragment repeated around „…”) is not a second
            // place in the document, so it does not support the quote.
            if (result.Any(r => r.Item2 is { } other && span.Start < other.Start + other.Length && other.Start < span.Start + span.Length))
            {
                result.Add((new QuotePartCheck(text, false, null, null), null));
                continue;
            }

            result.Add((new QuotePartCheck(text, true, source.PageAt(span.Start), source.PageAt(span.Start + Math.Max(0, span.Length - 1))), span));
        }

        return result;
    }

    /// <summary>Returns, in ascending order, the numbers of existing sources cited in the answer. Numbering starts at 1.</summary>
    public static IReadOnlyList<int> CitedSources(string answer, int sourceCount)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentOutOfRangeException.ThrowIfNegative(sourceCount);
        return [.. CitationReferences.Read(answer).Where(n => n > 0 && n <= sourceCount).Distinct().Order()];
    }

    private static AnswerCheck VerifyCore(
        string answer,
        IReadOnlyList<SourceText> sources,
        AnswerVerifierOptions options,
        bool allowInflectedQuotes = true,
        bool maskCitationReferences = true)
    {
        var sentences = Sentences(answer);
        var claims = new List<Claim>();

        // Sources against which a claim is checked: the [n] citations in the sentences from the start to the end of the claim (a quote may cross
        // a sentence boundary); without citations, all sources.
        int[] all = [.. Enumerable.Range(0, sources.Count)];
        var scopes = new Dictionary<(int From, int To), int[]>();   // a sentence with a thousand numbers is read once, not for each of them
        int[] Scope(int start, int end)
        {
            if (!options.RespectCitations)
            {
                return all;
            }

            var (from, to) = SentenceRange(sentences, start, end);
            var key = (from.Start, to.Start + to.Length);
            if (!scopes.TryGetValue(key, out var scope))
            {
                var cited = CitationReferences.Read(answer[key.Item1..key.Item2]).ToArray();
                var existing = cited.Where(n => n > 0 && n <= sources.Count).Select(n => n - 1).Distinct().ToArray();
                scopes[key] = scope = existing.Length > 0 || (options.RequireValidCitedSource && cited.Length > 0) ? existing : all;
            }

            return scope;
        }

        (int? Source, List<Span>? Fragment) FindIn(string text, int[] scope)
        {
            foreach (var i in scope)
            {
                if (FindQuote(text, sources[i], 0, sources[i].Normalized.Length, skipLetterless: false, options.MaxQuoteSpan) is { } found)
                {
                    return (i, [.. found.Select(sources[i].ToOriginal)]);
                }
            }

            return (null, null);
        }

        // Quotes with their matched source fragments, for the NumbersInQuotedFragment option (a number in a sentence with a quote),
        // and the ranges of injected page markers removed by the quote fallback, so that the page number of a marker
        // (such as „14” in „[strona 14]”) does not raise a false alarm about an unsupported number in the answer.
        var quotes = new List<(int Start, int End, int? Source, List<Span>? Fragment)>();
        var strippedMarkerSpansInAnswer = new List<Span>();
        foreach (var quote in options.Quotes || options.NumbersInQuotedFragment ? QuotesIn(answer) : [])
        {
            var quoted = answer.Substring(quote.Start + 1, quote.Length - 2);
            var text = quoted.Trim();
            if (text.Count(char.IsLetter) < MinQuoteLetters)
            {
                continue;
            }

            var scope = Scope(quote.Start, quote.Start + quote.Length);
            var (exact, fragment) = FindIn(text, scope);
            if (exact is null && WithoutBlockquoteMarkers(answer, quote) is { } unmarked)
            {
                quoted = unmarked;   // the same length, so the positions of the page markers below still match
                (exact, fragment) = FindIn(quoted.Trim(), scope);
            }

            if (exact is null)
            {
                var markerSpans = new List<Span>();
                if (TryStripInjectedPageMarkers(quoted, out var cleanedText, out _, markerSpans)
                    && cleanedText.Count(char.IsLetter) >= MinQuoteLetters)
                {
                    (exact, fragment) = FindIn(cleanedText, scope);
                    if (exact is not null)
                    {
                        foreach (var marker in markerSpans)
                        {
                            strippedMarkerSpansInAnswer.Add(new Span(quote.Start + 1 + marker.Start, marker.Length));
                        }
                    }
                }
            }

            int? inflected = exact is null && allowInflectedQuotes ? scope.Cast<int?>().FirstOrDefault(i => InflectedIn(text, sources[i!.Value])) : null;
            quotes.Add((quote.Start, quote.Start + quote.Length, exact, fragment));
            if (options.Quotes)
            {
                claims.Add(new Claim(ClaimKind.Quote, text, exact is not null || inflected is not null, exact is null && inflected is not null,
                    exact ?? inflected, quote.Start)
                {
                    Page = exact is { } s && fragment is { Count: > 0 } ? sources[s].PageAt(fragment[0].Start) : null,
                });
            }
        }

        if (options.Numbers)
        {
            var masked = maskCitationReferences
                ? CitationReferences.Pattern().Replace(answer, m => new string(' ', m.Length))
                : answer;
            if (strippedMarkerSpansInAnswer.Count > 0)
            {
                var chars = masked.ToCharArray();
                foreach (var marker in strippedMarkerSpansInAnswer)
                {
                    var end = Math.Min(chars.Length, marker.Start + marker.Length);
                    for (var pos = Math.Max(0, marker.Start); pos < end; pos++)
                    {
                        chars[pos] = ' ';
                    }
                }

                masked = new string(chars);
            }

            masked = SeparateDimensions(masked);

            // Sentence with a quote (NumbersInQuotedFragment option): the number must stand in the matched source fragment.
            List<(int Source, Span Span)>? Fragments(int start, int end)
            {
                if (!options.NumbersInQuotedFragment)
                {
                    return null;
                }

                var (from, to) = SentenceRange(sentences, start, end);
                var inSentence = quotes.Where(q => q.Start < to.Start + to.Length && q.End > from.Start).ToList();
                return inSentence.Count == 0
                    ? null
                    : [.. inSentence.Where(q => q.Source is not null && q.Fragment is not null).SelectMany(q => q.Fragment!.Select(f => (q.Source!.Value, f)))];
            }

            var dates = new List<DateToken>();
            var days = new HashSet<int>();
            foreach (var date in DatesIn(masked))
            {
                var scope = Scope(date.Start, date.Start + date.Length);
                var fragments = Fragments(date.Start, date.Start + date.Length);
                int? found = null;
                Span? at = null;
                foreach (var i in scope)
                {
                    if (sources[i].DateLike(date, d => Allowed(i, d, fragments)) is { } hit)
                    {
                        found = i;
                        at = hit;
                        break;
                    }
                }

                if (found is null && date.Uncertain)
                {
                    // „Etap 1 – 31.12.2026”, "In March 12 invoices": not a date of the source, so it is checked below as an ordinary number. Even a
                    // small one when nothing is counted after it: "The deadline is March 5." may be a wrong date. The first number of "Phase 1 – 5 March"
                    // may be a count or a label, like any other small number.
                    var end = date.Start + date.Length;
                    if (date is { English: true, YearOfRange: false } && !CountedAfter().IsMatch(masked.AsSpan(end)))
                    {
                        days.Add(char.IsDigit(masked[end - 2]) ? end - 2 : end - 1);
                    }

                    continue;
                }

                dates.Add(date);
                claims.Add(new Claim(ClaimKind.Number, masked.Substring(date.Start, date.Length).Trim(), found is not null, false, found, date.Start)
                {
                    Date = date.Full,
                    Page = found is { } s && at is { } a ? sources[s].PageAt(a.Start) : null,
                });
            }

            foreach (var time in TimesIn(masked))
            {
                var scope = Scope(time.Start, time.Start + time.Length);
                var fragments = Fragments(time.Start, time.Start + time.Length);
                int? found = null;
                Span? at = null;
                foreach (var i in scope)
                {
                    if (sources[i].Times.FirstOrDefault(t => t.Matches(time) && Allowed(i, t.Span, fragments)) is { Span.Length: > 0 } hit)
                    {
                        found = i;
                        at = hit.Span;
                        break;
                    }
                }

                claims.Add(new Claim(ClaimKind.Number, masked.Substring(time.Start, time.Length), found is not null, false, found, time.Start)
                {
                    Page = found is { } s && at is { } a ? sources[s].PageAt(a.Start) : null,
                });
            }

            var listDashes = ListDashes(masked);
            List<Span>? negativeLines = null;
            HashSet<decimal>? differences = null;
            HashSet<int>? listNumbers = null;
            var checkedNumbers = new List<CheckedNumber>();
            var numbers = Numbers(masked, dates: dates).ToList();
            var durations = DurationsIn(masked, numbers, source: false);
            var durationAt = new Dictionary<int, Duration>();
            foreach (var duration in durations)
            {
                if (duration.Number >= 0)
                {
                    durationAt.TryAdd(duration.Number, duration);
                }
                else if (duration.Written != 1)
                {
                    AddDuration(duration);   // "one day" and "within a year" are more often a phrase than a term; "seven days" needs support just like "7 days"
                }
            }

            void AddDuration(Duration duration, int minus = -1)
            {
                var (from, length) = (duration.Span.Start, duration.Span.Length);
                var text = masked.Substring(from, length);
                bool? positive = null;
                bool Positive() => positive ??= !MayBeNegativeInAnswer(new NumberToken(duration.Written ?? 1m, 1, false, text, from)) && !SaysShorter(from, from + length);
                var scope = Scope(from, from + length);
                var fragments = Fragments(from, from + length);
                var exact = FindIn(rounded: false);
                var found = exact ?? (options.AllowRounding && ApproximationBefore(answer, from) ? FindIn(rounded: true) : null);
                // A negative one without support: the claim includes the sign, as with any other number.
                var start = minus >= 0 && found is null ? minus : from;
                claims.Add(new Claim(ClaimKind.Number, masked[start..from] + text, found is not null, exact is null && found is not null, found?.Source, start)
                {
                    Page = found is { } hit ? sources[hit.Source].PageAt(hit.At.Start) : null,
                });

                (int Source, Span At)? FindIn(bool rounded)
                {
                    foreach (var i in scope)
                    {
                        if (sources[i].Find(duration, rounded, minus >= 0, Positive, fragments is null ? null : s => Allowed(i, s, fragments)) is { } at)
                        {
                            return (i, at);
                        }
                    }

                    return null;
                }
            }

            // "The contract was shortened by 14 days" and "14 days earlier" stand for "-14 days" in the source.
            bool SaysShorter(int start, int end)
            {
                var (first, last) = SentenceRange(sentences, start, end);
                var from = Math.Max(first.Start, start - 100);
                return ShorterWord().IsMatch(masked.AsSpan(from, Math.Min(last.Start + last.Length, end + 40) - from));
            }

            foreach (var number in numbers)
            {
                var year = IsYearLike(masked, number);
                var minus = number.Value == 0 ? -1 : MinusBefore(masked, number, year, listDashes);
                var negative = minus >= 0;
                if (number.Value > 0 && durationAt.TryGetValue(number.Start, out var period))
                {
                    AddDuration(period, minus);
                    continue;
                }

                // Check x = -5 and 10,00 zł as amounts even with small integers disabled.
                if (options.IgnoreSmallIntegers && number.Value is >= 0 and <= 10 && decimal.Truncate(number.Value) == number.Value && !number.Percent
                    && number.Alternative is not > 10 && !days.Contains(number.Start)
                    && (number.Value == 0 || number.DecimalPlaces == 0)
                    && !(negative && !IsDashAfterWord(masked, minus, amount: HasUnit(masked, number))))
                {
                    continue;
                }

                if (options.IgnoreSmallIntegers && (listNumbers ??= ListNumbers(masked)).Contains(number.Start))
                {
                    continue;
                }

                var scope = Scope(number.Start, number.Start + number.Text.Length);
                var fragments = Fragments(number.Start, number.Start + number.Text.Length);

                // Read only when the source has this number with a minus sign: whether the answer gives it as positive.
                bool? positive = null;
                bool Positive() => positive ??= !negative && !MayBeNegativeInAnswer(number);
                var (currency, withCurrency) = CurrencyOf(masked, number);
                // A currency following the value rules out matching just the year of a source date.
                var money = currency != Currencies.None;
                var priceLabel = money && PriceLabel().IsMatch(Before(masked, withCurrency.Start));
                var matchYear = year && (!money || (withCurrency.Start < number.Start && !priceLabel));
                var found = FindNumber(another: false) ?? ShortDate();
                var (start, text) = (number.Start, number.Text);
                var otherCurrency = found is null && currency != Currencies.None && FindNumber(another: true) is not null;
                if (otherCurrency)
                {
                    // The amount is in the source, but in another currency: the claim includes the currency, because the number alone does not show what is wrong.
                    (start, text) = (withCurrency.Start, masked.Substring(withCurrency.Start, withCurrency.Length));
                }

                if (negative && found is null && minus < start)
                {
                    // The same with a minus sign: without it the number may be in the source.
                    (start, text) = (minus, masked[minus..start] + text);
                }

                claims.Add(new Claim(ClaimKind.Number, text, found is not null, found is { Rounded: true }, found?.Source, start)
                {
                    Page = found is { At.Length: > 0 } hit ? sources[hit.Source].PageAt(hit.At.Start) : null,
                });
                checkedNumbers.Add(new(number, negative, currency, claims.Count - 1, found is { } place ? (place.Source, place.At.Start) : null, otherCurrency, scope));

                (int Source, Span At, bool Rounded)? FindNumber(bool another)
                {
                    foreach (var i in scope)
                    {
                        if (sources[i].Find(v => v == number.Value || (number.Alternative is { } alternative && v == alternative),
                            [(number.Value, number.Value), .. number.Alternative is { } second ? [(second, second)] : Array.Empty<(decimal, decimal)>()], matchYear, negative, Positive, fragments is null ? null : s => Allowed(i, s, fragments), number.Percent, currency, another) is { } at)
                        {
                            return (i, at, false);
                        }
                    }

                    // Rounding only for approximate notation: a multiplier („1,2 mln”), a decimal part, or a word such as „ok.”, „około”, "about".
                    // A bare „1000 zł” is an exact amount, not an approximation of 1230.
                    var approximately = options.AllowRounding && ApproximationBefore(answer, number.Start);
                    if (!approximately && !(options.AllowRounding && number.Approximate))
                    {
                        return null;
                    }

                    // "about 45,000": the thousands comma is only the second reading of this notation.
                    var thousands = approximately && number is { Multiplier: 1m, Alternative: >= 1000m } ? number.Alternative : null;
                    var digits = thousands is { } whole ? Significant(whole.ToString("0", CultureInfo.InvariantCulture)) : 0;
                    foreach (var i in scope)
                    {
                        if (sources[i].Find(v => v != 0 && (Round(v, number.Significant) == number.Value || (thousands is not null && Round(v, digits) == thousands)),
                            [RoundedFrom(number.Value, number.Significant), .. thousands is { } large ? [RoundedFrom(large, digits)] : Array.Empty<(decimal, decimal)>()], year: false, negative, Positive, fragments is null ? null : s => Allowed(i, s, fragments), number.Percent, currency, another) is { } at)
                        {
                            return (i, at, true);
                        }
                    }

                    return null;
                }

                // „Składki ZUS (30.11)” gives the date "2026-11-30" of the source.
                (int Source, Span At, bool Rounded)? ShortDate()
                {
                    // A heading such as 'EUR: 30.11' can introduce a date. An amount like '€30.11' cannot.
                    if (negative || priceLabel || (money && !masked.AsSpan(withCurrency.Start,
                            number.Start - withCurrency.Start).Contains(':')) || ShortDateOf(masked, number) is not { } date)
                    {
                        return null;
                    }

                    foreach (var i in scope)
                    {
                        if (sources[i].Dates.FirstOrDefault(d => d.Matches(date) && Allowed(i, d.Span, fragments)) is { Length: > 0 } hit)
                        {
                            return (i, hit.Span, false);
                        }
                    }

                    return null;
                }
            }

            AddCalculations(answer, masked, claims, checkedNumbers, sources);

            // A minus sign in any notation at the number, or a word for it in the same sentence, in the table header or in the heading of the list.
            bool MayBeNegativeInAnswer(NumberToken number)
            {
                var span = number.Span;
                var end = span.Start + span.Length;
                if (HasNegativeNotation(masked, span) && !IsListMarker(masked, span.Start, listDashes))
                {
                    return true;
                }

                var (first, last) = SentenceRange(sentences, span.Start, end);
                var from = Math.Max(first.Start, span.Start - 200);
                var to = Math.Min(last.Start + last.Length, end + 200);
                if (HasPlus(masked, span))
                {
                    (from, to) = OwnClause(masked, span, from, to);   // "Rabat wyniósł 50,00 zł, a wynik: +1200,00 zł": the discount belongs to another amount
                }

                if (SaysNegative(masked.AsSpan(from, span.Start - from)) || (to > end && SaysNegative(masked.AsSpan(end, to - end)))
                    || Contains(negativeLines ??= LinesUnderNegativeHeading(masked), span.Start))
                {
                    return true;
                }

                if (HasPlus(masked, span))
                {
                    return false;
                }

                // "58,904 − 41,236 = 17,668": the answer shows where the difference comes from, so its sign does not mislead.
                if ((differences ??= DifferencesShown(masked)).Contains(number.Value))
                {
                    return true;
                }

                // „Różnica to -1 200,00 zł netto, czyli łącznie -1 476,00 zł (1 200,00 + 276,00)” and „pozostało -8 520 zł, czyli wydano o 8 520 zł
                // więcej”: a calculation in parentheses or a difference after the same amount with a minus sign.
                var bracket = span.Start > from ? masked.LastIndexOf('(', span.Start - 1, span.Start - from) : -1;
                var inBracket = bracket >= 0 && !masked.AsSpan(bracket, span.Start - bracket).Contains(')');
                if ((inBracket || DifferenceBefore().IsMatch(masked.AsSpan(from, span.Start - from)))
                    && Numbers(masked[from..span.Start]).Any(n => n.Value == number.Value && n.Percent == number.Percent
                        && HasNegativeNotation(masked, new Span(from + n.Start, n.Span.Length))
                        && !PositiveWord().IsMatch(masked.AsSpan(from + n.Start, Math.Min(to, end + 30) - from - n.Start))))
                {
                    return true;
                }

                // „Nabywca otrzyma zwrot 1 476,00 zł. Kwota obejmuje 1 200,00 zł netto”: the sentence breaks down the amount of the previous sentence.
                var sum = inBracket && SumInBracket().IsMatch(masked.AsSpan(bracket, Math.Min(200, masked.Length - bracket)));
                if (first.Start == 0 || !(sum || BreakdownWord().IsMatch(masked.AsSpan(from, end - from))))
                {
                    return false;
                }

                var earlier = SentenceRange(sentences, first.Start - 1, first.Start - 1).From;
                var previous = masked.AsSpan(Math.Max(earlier.Start, first.Start - 200)..first.Start);
                var own = masked.AsSpan(first.Start, first.Length);
                var sameParagraph = !previous[previous.TrimEnd().Length..].Contains('\n') && !own[..^own.TrimStart().Length].Contains('\n');
                return sameParagraph && SaysNegative(previous) && Numbers(previous.ToString()).Any(n => !n.Percent && n.Value >= number.Value);
            }
        }

        return new AnswerCheck([.. claims.OrderBy(c => c.Start)]);

        static bool Allowed(int source, Span span, List<(int Source, Span Span)>? fragments) =>
            fragments is null || fragments.Any(f => f.Source == source && span.Start >= f.Span.Start && span.Start + span.Length <= f.Span.Start + f.Span.Length);
    }

    private static (Span From, Span To) SentenceRange(List<Span> sentences, int start, int end)
    {
        return (At(start), At(Math.Max(start, end - 1)));

        // The last sentence that starts no later than this position (the sentences are in order, the first one starts at zero).
        Span At(int position)
        {
            var (low, high) = (0, sentences.Count - 1);
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                (low, high) = sentences[middle].Start <= position ? (middle, high) : (low, middle - 1);
            }

            return sentences[low];
        }
    }

    /// <summary>
    /// The decoded texts of the escaped strings of a JSON source: the model quotes „line one line two” or „O'Brien”, while the document has
    /// <c>\n</c> and <c>\u0027</c> inside.
    /// </summary>
    private static List<string> DecodedStrings(string source)
    {
        if (!source.Contains('\\') || JsonPart(source) is not { } json)
        {
            return [];
        }

        // Half of a surrogate pair (a tool cut the text inside an emoji) is valid JSON, but reading such a string throws.
        var decoded = new List<string>();
        var reader = new System.Text.Json.Utf8JsonReader(Encoding.UTF8.GetBytes(Providers.ZiarnoJson.ReplaceUnpairedSurrogates(source[json])));
        while (reader.Read())
        {
            if (reader.TokenType is System.Text.Json.JsonTokenType.String && reader.ValueIsEscaped)
            {
                decoded.Add(reader.GetString()!);
            }
        }

        return decoded;
    }

    /// <summary>The JSON object or array that a text consists of, also inside a frame such as <c>&lt;tool_data&gt;</c>; null when there is none.</summary>
    private static Range? JsonPart(string text)
    {
        var start = text.AsSpan().IndexOfAny('{', '[');
        var end = text.AsSpan().LastIndexOfAny('}', ']');
        if (start < 0 || end <= start || (start > 0 && text.AsSpan(0, start).TrimStart() is not ['<', ..]))
        {
            return null;
        }

        try
        {
            using var _ = System.Text.Json.JsonDocument.Parse(Providers.ZiarnoJson.ReplaceUnpairedSurrogates(text[start..(end + 1)]));
            return start..(end + 1);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>"4x40" as "4×40", with the same positions: because of the letter between the digits neither side was read as a number. "0x1F" stays.</summary>
    private static string SeparateDimensions(string text) => Dimension().Replace(text, "×");

    // "24x7" is an expression, not a dimension.
    [GeneratedRegex(@"(?<=\d)(?<!(?<!\d)0)[xX](?=\d)(?!(?<=(?<!\d)24[xX])7(?!\d))")]
    private static partial Regex Dimension();

    /// <summary>
    /// The text for reading numbers, with the same positions: a comma that separates values of compact JSON or CSV is replaced, because
    /// „[200,345,412]” would be one number with thousands commas, and a number right after a comma would not count at all.
    /// Treat escaped line breaks and tabs in JSON as spaces so the next number retains its minus sign.
    /// </summary>
    private static string SeparateValues(string text)
    {
        if (!text.Contains(',') && !text.Contains('\\'))
        {
            return text;
        }

        if (JsonPart(text) is { } json)
        {
            var copy = text.ToCharArray();
            var quoted = false;
            for (var i = json.Start.Value; i < json.End.Value; i++)
            {
                if (quoted && copy[i] == '\\')
                {
                    i++;
                    if (copy[i] is 'n' or 'r' or 't')
                    {
                        (copy[i - 1], copy[i]) = (' ', copy[i] == 't' ? '\t' : '\n');
                    }
                }
                else if (copy[i] == '"')
                {
                    quoted = !quoted;
                }
                else if (!quoted && copy[i] is ',' or '\r' or '\n')
                {
                    copy[i] = copy[i] == ',' ? '|' : ' ';   // consecutive negative array elements must not look like a list
                }
            }

            return new string(copy);
        }

        // At least two rows with the same number of commas, none followed by a space, and a text field directly before a comma.
        // The commas inside quoted fields („"1,200.50"”) do not count and stay.
        char[]? rows = null;
        var (previous, previousStart) = (0, 0);
        ReadOnlySpan<char> previousRow = default;
        for (var line = 0; line < text.Length;)
        {
            var newLine = text.IndexOf('\n', line);
            var end = newLine < 0 ? text.Length : newLine;
            var row = HideQuotedFields(text.AsSpan(line, end - line));
            var commas = CsvRow().IsMatch(row) ? row.Count(',') : 0;
            if (commas > 0 && commas == previous)
            {
                rows ??= text.ToCharArray();
                Separate(rows.AsSpan(previousStart), previousRow);
                Separate(rows.AsSpan(line), row);
            }

            (previous, previousStart) = (commas, line);
            previousRow = row;
            line = end + 1;
        }

        return rows is null ? text : new string(rows);

        static void Separate(Span<char> target, ReadOnlySpan<char> row)
        {
            for (var i = 0; i < row.Length; i++)
            {
                if (row[i] == ',')
                {
                    target[i] = ';';
                }
            }
        }
    }

    /// <summary>
    /// A CSV row with every character of its quoted fields replaced by a quotation mark, with the same positions. A quotation mark that does not
    /// start a field or has no pair in the row („Rura 5"”) is an ordinary character.
    /// </summary>
    private static ReadOnlySpan<char> HideQuotedFields(ReadOnlySpan<char> row)
    {
        if (!row.Contains('"'))
        {
            return row;
        }

        var copy = row.ToArray();
        for (var start = 0; start < copy.Length; start++)
        {
            if (copy[start] != '"' || (start > 0 && copy[start - 1] != ','))
            {
                continue;
            }

            var end = start + 1;
            while (end < copy.Length && (copy[end] != '"' || (end + 1 < copy.Length && copy[end + 1] == '"')))
            {
                end += copy[end] == '"' ? 2 : 1;   // "" inside a field is one quotation mark
            }

            if (end >= copy.Length)
            {
                break;
            }

            copy.AsSpan(start, end - start).Fill('"');
            start = end;
        }

        return copy;
    }

    [GeneratedRegex(@"\A(?=[^\n]*[\p{L}"",],)(?:[^,\n]*,(?![ \t\u00A0])){2,}[^,\n]*\z")]
    private static partial Regex CsvRow();

    /// <summary>Texts of the tool results in a conversation: the sources for checking numbers in an agent's answer (numbers only from tools).</summary>
    public static IReadOnlyList<string> ToolResults(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return [.. messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
            .Select(r => Providers.ZiarnoJson.ToolResultToString(r.Result))];   // the same text as the model gets
    }

    // Approximate: notation that is approximate by nature, with a multiplier (tys., mln, mld) or a decimal part.
    // Alternative: the second possible value of an ambiguous notation: „1.250” is 1250 in Polish and 1.25 in JSON or English;
    // „12,500” is 12.5 in Polish and 12500 in English notation.
    private readonly record struct NumberToken(
        decimal Value, int Significant, bool Percent, string Text, int Start, bool Approximate = false, decimal? Alternative = null,
        int DecimalPlaces = 0, int AlternativeDecimalPlaces = 0, int CurrencyStart = -1, int CurrencySign = -1, decimal Multiplier = 1m)
    {
        /// <summary>Position of the number in the text without the trailing dot of an abbreviation („50 tys.” → „50 tys”), because a quote may be trimmed of its dot.</summary>
        public Span Span => new(Start, Text.TrimEnd('.').Length);
    }

    private readonly record struct Span(int Start, int Length);

    private static bool HasUnit(string text, NumberToken number)
    {
        var after = text.AsSpan(number.Start + number.Span.Length);
        return number.CurrencyStart >= 0 || CurrencyAtStart().IsMatch(after) || Temperature(after);
    }

    private static bool Temperature(ReadOnlySpan<char> after) => after.TrimStart() is ['°', 'C' or 'F', ..];

    /// <summary>Date from text: full (day, month, year) or in words without a year („13 listopada”).</summary>
    /// <param name="Day">Day of the month.</param>
    /// <param name="Month">Month 1–12.</param>
    /// <param name="Year">Year, or null when the text gives none.</param>
    /// <param name="Span">Position in the text.</param>
    /// <param name="Valid">The month has this day.</param>
    /// <param name="English">English notation; without a year its number also counts as an ordinary number of a source.</param>
    /// <param name="Uncertain">The day may be an ordinary number: „Etap 1 – 31.12.2026”, "In March 12 invoices were issued".</param>
    /// <param name="YearOfRange">The year is written only at the end of the range („od 5 do 10 marca 2026”).</param>
    private readonly record struct DateToken(
        int Day, int Month, int? Year, Span Span, bool Valid = true, bool English = false, bool Uncertain = false, bool YearOfRange = false)
    {
        public int Length => Span.Length;

        public int Start => Span.Start;

        public DateOnly? Full => Valid && Year is { } year ? new DateOnly(year, Month, Day) : null;

        /// <summary>
        /// A source date matches a date from the answer when the day and month are the same and, if the answer gives a year, the year too.
        /// An impossible date („29 lutego 2026”, „31.04.2026”) matches nothing, but its parts are not ordinary numbers either.
        /// </summary>
        public bool Matches(DateToken answer) =>
            Valid && answer.Valid && Day == answer.Day && Month == answer.Month && (answer.Year is null || Year == answer.Year || (Year is null && answer.YearOfRange));
    }

    /// <summary>„30.11” or „3.11” without a unit: the day and the month, if there is such a date.</summary>
    private static DateToken? ShortDateOf(string text, NumberToken number) =>
        !number.Percent && number.Multiplier == 1m && number.Text is [.., '.', >= '0' and <= '1', >= '0' and <= '9'] and { Length: 4 or 5 }
            && int.Parse(number.Text.AsSpan(number.Text.Length - 2), CultureInfo.InvariantCulture) is >= 1 and <= 12 and var month
            && int.Parse(number.Text.AsSpan(0, number.Text.Length - 3), CultureInfo.InvariantCulture) is >= 1 and var day && day <= DateTime.DaysInMonth(2024, month)
            && !HasUnit(text, number) && !UnitAfter().IsMatch(text.AsSpan(number.Start + number.Text.Length))
                ? new DateToken(day, month, null, number.Span)
                : null;

    private readonly record struct TimeToken(int Minutes, int? Seconds, Span Span)
    {
        /// <summary>A time from the answer without seconds matches the whole minute; one with seconds needs the same seconds („10:30:00” is also „10:30”).</summary>
        public bool Matches(TimeToken answer) =>
            Minutes == answer.Minutes && (answer.Seconds is not { } seconds || seconds == (Seconds ?? 0));

        public int Start => Span.Start;

        public int Length => Span.Length;
    }

    /// <summary>
    /// A source prepared once for all claims: normalized text with a map of positions to the original (for quotes), numbers with positions
    /// (without parts of dates and times), years from dates, dates, times and, for a paged document, the page starts.
    /// </summary>
    private sealed partial class SourceText
    {
        private const int MostCachedTokens = 200_000;

        private readonly string _values = "";   // Text with the separators of compact JSON and CSV replaced; the same positions
        private readonly Dictionary<int, bool> _mayBeNegative = [];
        private HashSet<int>? _negatives;
        private List<Span>? _negativeTables;
        private List<(string Stem, Span Span)>? _stems;
        private (decimal Value, int Token)[]? _tokensByValue;
        private List<DateToken>? _shortDates;
        private readonly Dictionary<((decimal, decimal), (decimal, decimal), Currencies, bool), NumberToken[]> _within = [];
        private int _withinSize;

        private SourceText(string text, int[]? pageStarts, int[]? pageNumbers, bool parseValues = true, string? values = null)
        {
            Text = text;
            (Normalized, Map) = Normalize(text);
            PageStarts = pageStarts;
            PageNumbers = pageNumbers;
            if (!parseValues)
            {
                Dates = [];
                Times = [];
                Tokens = [];
                Years = [];
                Scales = [];
                return;
            }

            _values = SeparateDimensions(values ?? SeparateValues(text));
            Dates = DatesIn(_values);
            Times = TimesIn(_values);
            Tokens = Numbers(_values, source: true);
            Years = [.. Dates.Where(d => d.Valid && d.Year is not null).Select(d => (decimal)d.Year!.Value)];

            // A table or summary given in a scale („w tys. zł”, „(tys. PLN)”, „dane w mln”) also yields scaled values:
            // „1,52 mln zł” in the answer matches „1 520” in a table in thousands, so numbers compare regardless of scale.
            // In a paged document a scale applies to its own page, not to the whole document.
            Scales = ScalesOf(text);
            if (pageStarts is not null)
            {
                PageScales = new List<decimal>[pageStarts.Length];
                for (var i = 0; i < pageStarts.Length; i++)
                {
                    var end = i + 1 < pageStarts.Length ? pageStarts[i + 1] : text.Length;
                    PageScales[i] = ScalesOf(text[pageStarts[i]..end]);
                }
            }
        }

        private static List<decimal> ScalesOf(string text)
        {
            var scales = new List<decimal>();
            if (ThousandsScale().IsMatch(text))
            {
                scales.Add(1_000m);
            }

            if (MillionsScale().IsMatch(text))
            {
                scales.Add(1_000_000m);
            }

            return scales;
        }

        private List<decimal>[]? PageScales { get; }

        public string Text { get; }

        public string Normalized { get; }

        public int[] Map { get; }

        public int[]? PageStarts { get; }

        public int[]? PageNumbers { get; }

        public List<NumberToken> Tokens { get; }

        public List<DateToken> Dates { get; }

        public List<TimeToken> Times { get; }

        public HashSet<decimal> Years { get; }

        public List<decimal> Scales { get; }

        public List<(string Stem, Span Span)> Stems => _stems ??= [.. Words().Matches(Text).Select(m => (PolishNames.Stem(m.Value), new Span(m.Index, m.Length)))];

        /// <summary>
        /// The first occurrence in the normalized text that neither starts nor ends inside a word or a number: „odpłatne” is not in
        /// „nieodpłatne”, and „kara 10” is not in „kara 10 000”. <paramref name="cutWord"/>: the last word may be cut off („karę umo…”).
        /// </summary>
        public int IndexOfWhole(string needle, int from, int to, bool cutWord)
        {
            while (from < to && Normalized.IndexOf(needle, from, to - from, StringComparison.Ordinal) is var index and >= 0)
            {
                var end = index + needle.Length;
                if (!InsideWord(index)
                    && (!InsideWord(end) || FootnoteMark(end) || (cutWord && char.IsLetter(Normalized[end - 1]) && char.IsLetter(Normalized[end])))
                    && !CutsNumber(Text, new Span(Map[index], Map[end - 1] + 1 - Map[index])))
                {
                    return index;
                }

                from = index + 1;
            }

            return -1;
        }

        /// <summary>
        /// A footnote mark glued to a word („karę umowną1) w wysokości”): the word is whole and the digit does not belong to it. A label
        /// („lit. a1)”) and a bracket that closes a parenthesis („(deklaracja VAT7)”) are not footnote marks.
        /// </summary>
        private bool FootnoteMark(int end)
        {
            if (end < 3 || !char.IsLetter(Normalized[end - 1]) || !char.IsLetter(Normalized[end - 2]) || !char.IsLetter(Normalized[end - 3]))
            {
                return false;
            }

            var close = end;
            while (close < Normalized.Length && close - end < 3 && char.IsAsciiDigit(Normalized[close]))
            {
                close++;
            }

            return close > end && close < Normalized.Length && Normalized[close] == ')'
                && Normalized.LastIndexOf('(', end - 1) <= Normalized.LastIndexOf(')', end - 1);
        }

        private bool InsideWord(int boundary)
        {
            if (boundary <= 0 || boundary >= Normalized.Length
                || !char.IsLetterOrDigit(Normalized[boundary - 1]) || !char.IsLetterOrDigit(Normalized[boundary]))
            {
                return false;
            }

            // Normalization removed the hyphen: in a compound („biało-czerwony”) it separates words, in a line-break hyphenation it does not.
            var gap = Text.AsSpan(Map[boundary - 1] + 1, Map[boundary] - Map[boundary - 1] - 1);
            return gap.IndexOfAny('-', '\u2010', '\u2011') < 0 || gap.IndexOfAny(" \r\n\t\u00A0") >= 0;
        }

        public static SourceText Create(string text) => new(text, null, null, parseValues: true);

        /// <summary>
        /// A source with the decoded texts of its escaped JSON strings at the end. The values are separated in each text on its own, because
        /// the joined text is no longer JSON; a decoded string may be JSON too.
        /// Separate texts with a bar to keep negative amounts from looking like a single list.
        /// </summary>
        public static SourceText CreateWithDecodedStrings(string text)
        {
            string[] parts = [text, .. DecodedStrings(text)];
            return new(string.Join("\n\n\n", parts), null, null, values: string.Join("\n|\n", parts.Select(SeparateValues)));
        }

        public static SourceText CreateForQuotes(string text) => new(text, null, null, parseValues: false);

        public static SourceText Create(IReadOnlyList<SourcePage> pages) => CreatePages(pages, parseValues: true);

        public static SourceText CreateForQuotes(IReadOnlyList<SourcePage> pages) => CreatePages(pages, parseValues: false);

        private static SourceText CreatePages(IReadOnlyList<SourcePage> pages, bool parseValues)
        {
            var builder = new StringBuilder();
            var starts = new int[pages.Count];
            var numbers = new int[pages.Count];
            for (var i = 0; i < pages.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append("\n\n");
                }

                starts[i] = builder.Length;
                numbers[i] = pages[i]?.Number ?? i + 1;
                builder.Append(pages[i]?.Text ?? "");
            }

            return new SourceText(builder.ToString(), starts, numbers, parseValues);
        }

        private int PageIndexAt(int position)
        {
            var index = Array.BinarySearch(PageStarts!, position);
            return index >= 0 ? index : Math.Max(0, ~index - 1);
        }

        /// <summary>Page number for a position in the original text; null when the source has no pages.</summary>
        public int? PageAt(int position)
        {
            if (PageStarts is null || PageNumbers is null || PageStarts.Length == 0)
            {
                return null;
            }

            return PageNumbers[PageIndexAt(position)];
        }

        /// <summary>UTF-16 offset within the page text (<see cref="SourcePage.Text"/>); null when the source has no pages.</summary>
        public int? PageOffsetAt(int position)
        {
            if (PageStarts is null || PageStarts.Length == 0)
            {
                return null;
            }

            return Math.Max(0, position - PageStarts[PageIndexAt(position)]);
        }

        /// <summary>Indexes (in document order) of the pages covered by a range of positions in the original text; empty when the source has no pages.</summary>
        public IEnumerable<int> PageIndexes(int startPos, int endPos)
        {
            if (PageStarts is null || PageStarts.Length == 0)
            {
                return [];
            }

            var first = PageIndexAt(startPos);
            return Enumerable.Range(first, PageIndexAt(endPos) - first + 1);
        }

        /// <summary>Whether a range of positions in the original text covers the given page (robust to gaps and non-monotonic page numbers).</summary>
        public bool RangeCoversPage(int startPos, int endPos, int pageNumber) =>
            PageIndexes(startPos, endPos).Any(i => PageNumbers![i] == pageNumber);

        /// <summary>
        /// Range of a page in the normalized text (to search for a quote first on the page given by the model); <paramref name="withNext"/>
        /// includes the next page (a quote that starts on the given page may continue on the next one).
        /// </summary>
        public (int Start, int End)? PageRange(int number, bool withNext)
        {
            if (PageStarts is null || PageNumbers is null)
            {
                return null;
            }

            var index = Array.IndexOf(PageNumbers, number);
            if (index < 0)
            {
                return null;
            }

            var from = PageStarts[index];
            var last = withNext ? index + 2 : index + 1;
            var to = last < PageStarts.Length ? PageStarts[last] : Text.Length;
            return (ToNormalized(from), ToNormalized(to));
        }

        private int ToNormalized(int original)
        {
            var index = Array.BinarySearch(Map, original);
            return index >= 0 ? index : ~index;
        }

        /// <summary>Normalized fragment → position and length in the original (without splitting UTF-16 surrogate pairs).</summary>
        public Span ToOriginal(Span normalized)
        {
            var from = Map[normalized.Start];
            if (from > 0 && char.IsLowSurrogate(Text[from]) && char.IsHighSurrogate(Text[from - 1]))
            {
                from--;
            }

            var to = Map[normalized.Start + normalized.Length - 1] + 1;
            if (to < Text.Length && char.IsHighSurrogate(Text[to - 1]) && char.IsLowSurrogate(Text[to]))
            {
                to++;
            }

            while (to < Text.Length && ComposedLetters.IsAccent(Text[to]))
            {
                to++;   // the accent of the last letter
            }

            return new Span(from, to - from);
        }

        /// <summary>
        /// The first number of the source that satisfies the condition, with its position (a scaled table value and a year from a date have the
        /// position of their notation). <paramref name="ranges"/>: ranges that contain all matching values. <paramref name="year"/>: the number from the answer looks like a year, so the year of a source date matches
        /// too. <paramref name="negative"/>: the number from the answer has a minus sign, so only an occurrence that may be negative matches.
        /// <paramref name="positive"/>: whether the answer gives the number as positive, so that an occurrence with a minus sign does not match.
        /// <paramref name="percent"/>: the number from the answer is a percentage, so a fraction matches too ("18.4%" against
        /// <c>"change": 0.184</c> from a tool). <paramref name="currency"/>: the currency in the answer, so an amount that the source gives in another
        /// one does not match. <paramref name="another"/>: the reverse, only amounts in another currency match.
        /// </summary>
        public Span? Find(Func<decimal, bool> match, (decimal Low, decimal High)[] ranges, bool year, bool negative, Func<bool> positive, Func<Span, bool>? allowed, bool percent, Currencies currency, bool another)
        {
            foreach (var token in TokensWithin(ranges, currency, another))
            {
                var span = token.Span;
                if (allowed is not null && !allowed(span))
                {
                    continue;
                }

                if ((match(token.Value) || (token.Alternative is { } alternative && match(alternative))) && SignMatches(span))
                {
                    return span;
                }

                if (percent && token is { Percent: false, Multiplier: 1m, DecimalPlaces: > 0, Value: > 0 and < 1 } && match(token.Value * 100)
                    && FractionField().Match(Text, Math.Max(0, span.Start - 80), Math.Min(80, span.Start)) is { Success: true } field
                    && !NotFractionField().IsMatch(field.Groups["name"].ValueSpan) && SignMatches(span))
                {
                    return span;
                }

                foreach (var scale in ScalesOf(token))
                {
                    if (((Scaled(token.Value, scale) is { } scaled && match(scaled))
                        || (token.Alternative is { } a && Scaled(a, scale) is { } scaledAlternative && match(scaledAlternative)))
                        && SignMatches(span))
                    {
                        return span;
                    }
                }
            }

            if (year && !negative)
            {
                foreach (var date in Dates)
                {
                    if (date.Valid && date.Year is { } y && match(y) && (allowed is null || allowed(date.Span)))
                    {
                        return date.Span;
                    }
                }
            }

            return null;

            bool SignMatches(Span span) => negative ? MayBeNegative(span) : !IsNegative(span) || !positive();
        }

        /// <summary>
        /// Numbers of the source with any value (the second reading, a fraction as a percentage, a table scale) in one of the ranges, in the order of
        /// the text and without amounts in another currency (<paramref name="another"/>: only those). Saves reading the whole source for every number
        /// of the answer. Results are kept in case the answer repeats the same amount.
        /// </summary>
        private NumberToken[] TokensWithin((decimal Low, decimal High)[] ranges, Currencies currency, bool another)
        {
            var key = (ranges[0], ranges.Length > 1 ? ranges[1] : default, currency, another);
            if (_within.TryGetValue(key, out var known))
            {
                return known;
            }

            var values = TokensByValue();
            var found = new List<int>();
            foreach (var (low, high) in ranges)
            {
                for (var i = FirstFrom(values, low); i < values.Length && values[i].Value <= high; i++)
                {
                    found.Add(values[i].Token);
                }
            }

            found.Sort();
            NumberToken[] tokens = [.. found.Distinct().Select(i => Tokens[i]).Where(t => CurrencyFits(t, currency) != another)];
            if (_withinSize + tokens.Length > MostCachedTokens)
            {
                _within.Clear();
                _withinSize = 0;
            }

            _within[key] = tokens;
            _withinSize += tokens.Length + 1;
            return tokens;
        }

        /// <summary>Indexes of the numbers of the source ordered by value, with the second reading, the table scale and a fraction as a percentage.</summary>
        private (decimal Value, int Token)[] TokensByValue()
        {
            if (_tokensByValue is null)
            {
                var values = new List<(decimal Value, int Token)>();
                for (var i = 0; i < Tokens.Count; i++)
                {
                    var token = Tokens[i];
                    Add(token.Value, i);
                    if (token.Alternative is { } alternative)
                    {
                        Add(alternative, i);
                    }

                    if (token is { Value: > 0 and < 1 })
                    {
                        values.Add((token.Value * 100, i));
                    }

                    void Add(decimal value, int index)
                    {
                        values.Add((value, index));
                        foreach (var scale in ScalesOf(token))
                        {
                            if (Scaled(value, scale) is { } scaled)
                            {
                                values.Add((scaled, index));
                            }
                        }
                    }
                }

                _tokensByValue = [.. values.OrderBy(v => v.Value)];
            }

            return _tokensByValue;
        }

        /// <summary>The first place with a value not smaller than this one.</summary>
        private static int FirstFrom((decimal Value, int Token)[] values, decimal low)
        {
            var (from, to) = (0, values.Length);
            while (from < to)
            {
                var middle = (from + to) / 2;
                (from, to) = values[middle].Value < low ? (middle + 1, to) : (from, middle);
            }

            return from;
        }

        /// <summary>
        /// The source date equal to the date from the answer, also written without a year („30.11” in a statement for November 2026) if the year from
        /// the answer is somewhere in the source.
        /// </summary>
        public Span? DateLike(DateToken answer, Func<Span, bool> allowed)
        {
            foreach (var date in Dates)
            {
                if (date.Matches(answer) && allowed(date.Span))
                {
                    return date.Span;
                }
            }

            if (!answer.Valid || (answer.Year is { } year && !Years.Contains(year) && !Mentions(year)))
            {
                return null;
            }

            foreach (var date in _shortDates ??= [.. Tokens.Where(MayBeDate).Select(t => ShortDateOf(_values, t)).OfType<DateToken>()])
            {
                if (date.Day == answer.Day && date.Month == answer.Month && allowed(date.Span))
                {
                    return date.Span;
                }
            }

            return null;

            // "price": 15.05, "-15.05" and "15.05 EUR" are not dates.
            bool MayBeDate(NumberToken token) => ShortDateOf(_values, token) is not null && NearCurrencies(token) == Currencies.None && !IsNegative(token.Span)
                && !JsonNumberBefore().IsMatch(Before(Text, token.Start));
        }

        /// <summary>Whether the source certainly gives the number at this place with a minus sign.</summary>
        public bool IsNegative(Span span) => (_negatives ??= NegativeNumbers(_values, Tokens, position => ScalesAt(position).Count > 0)).Contains(span.Start);

        /// <summary>
        /// Whether an occurrence of a number in the source may mean a negative value: a dash or an accounting bracket at the number, or a word
        /// such as „strata”, „rabat” or „koszt” nearby, also in a table header. The rule is broad on purpose: without certainty there is no
        /// warning. The result is remembered, because the same amount in thousands of rows of the answer and the source must not read the
        /// surrounding text every time.
        /// </summary>
        private bool MayBeNegative(Span span)
        {
            if (!_mayBeNegative.TryGetValue(span.Start, out var result))
            {
                var end = span.Start + span.Length;
                var from = Math.Max(0, span.Start - 200);
                var before = Text.AsSpan(from, span.Start - from);
                var after = Text.AsSpan(end, Math.Min(60, Text.Length - end));
                // A drop to 8°C gives the resulting temperature. A drop by 8°C describes a change.
                var temperatureReading = Temperature(after) && before.TrimEnd().EndsWith(" do", StringComparison.OrdinalIgnoreCase);
                _mayBeNegative[span.Start] = result = HasNegativeNotation(_values, span)
                    || (!temperatureReading && (NegativeWord().IsMatch(before) || NegativeWord().IsMatch(after) || InNegativeTable(span.Start)));
            }

            return result;
        }

        /// <summary>Whether the position is in a Markdown table whose header has such a word („Wydatek (zł)”); in a distant row the header is out of sight.</summary>
        private bool InNegativeTable(int position) => Contains(_negativeTables ??= NegativeTables(Text), position);

        private static List<Span> NegativeTables(string text)
        {
            var found = new List<Span>();
            var table = -1;   // start of the current table
            var negative = false;
            for (var line = 0; line < text.Length;)
            {
                var newLine = text.IndexOf('\n', line);
                var end = newLine < 0 ? text.Length : newLine;
                var row = text.AsSpan(line, end - line);
                if (row.TrimStart() is not ['|', ..])
                {
                    Close(line);
                }
                else if (table < 0)
                {
                    table = line;
                    negative = NegativeWord().IsMatch(row);
                }

                line = end + 1;
            }

            Close(text.Length);
            return found;

            void Close(int end)
            {
                if (table >= 0 && negative)
                {
                    found.Add(new Span(table, end - table));
                }

                table = -1;
            }
        }

        /// <summary>
        /// Positions of an extracted value: numbers by value (also scaled by a table in tys./mln on its page), dates by date
        /// in any notation, and an integer in 1900–2100 also as the year of a date. A positive value is not at a number with a minus sign, unless
        /// its field is named after a loss, a discount and the like, or <paramref name="anySign"/> is set.
        /// </summary>
        public IEnumerable<Span> Positions(EvidenceValue value, bool anySign = false)
        {
            if (value.Date is { } date)
            {
                foreach (var d in Dates.Where(d => d.Full == date))
                {
                    yield return d.Span;
                }
            }

            if (value.Number is { } signed)
            {
                // The sign is compared in one direction only: a negative value may stand in the document without a minus sign („strata 1 230,00”).
                var number = Math.Abs(signed);
                var positive = signed > 0 && !SaysNegative(FieldWords(value.Field));
                foreach (var token in Tokens)
                {
                    if (positive && !anySign && IsNegative(token.Span))
                    {
                        continue;
                    }

                    if (token.Value == number || token.Alternative == number
                        || ScalesOf(token).Any(scale => Scaled(token.Value, scale) == number || (token.Alternative is { } a && Scaled(a, scale) == number)))
                    {
                        yield return token.Span;
                    }
                }

                if (signed is >= 1900 and <= 2100 && decimal.Truncate(signed) == signed)
                {
                    foreach (var d in Dates.Where(d => d.Valid && d.Year == (int)number))
                    {
                        yield return d.Span;
                    }
                }
            }
        }

        /// <summary>Percentages and amounts with an explicit multiplier already include their scale.</summary>
        private IReadOnlyList<decimal> ScalesOf(NumberToken token) => token.Percent || token.Multiplier != 1m ? [] : ScalesAt(token.Start);

        private static decimal? Scaled(decimal value, decimal scale) => Math.Abs(value) < 1_000_000_000_000m / scale ? value * scale : null;

        /// <summary>Table scales („w tys. zł”) in force at a place in the text: the whole source when it has no pages, otherwise the page.</summary>
        public IReadOnlyList<decimal> ScalesAt(int position)
        {
            if (PageScales is null)
            {
                return Scales;
            }

            var index = Array.BinarySearch(PageStarts!, position);
            return PageScales[index >= 0 ? index : Math.Max(0, ~index - 1)];
        }
    }

    /// <summary>A word of approximation right before a number („ok. 1200”, „około 30”, „prawie 5 tys.”, „~200”).</summary>
    private static bool ApproximationBefore(string text, int start)
    {
        var from = Math.Max(0, start - 40);
        return ApproximationWord().IsMatch(text.AsSpan(from, start - from));
    }

    /// <summary>
    /// Positions of the numbers of list items and numbered headings: „11. Podpisz”, „### 12) Summary”. A number followed by nothing in its line
    /// („Limit:\n250.”) or without a neighbor in the list („kara wynosi\n500. Termin…”) is a value.
    /// </summary>
    private static HashSet<int> ListNumbers(string text)
    {
        var markers = ListNumber().Matches(text).Select(m => m.Groups["n"]).Select(n => (n.Index, Value: CitationReferences.ReadDecimalDigits(n.ValueSpan))).ToList();
        var values = markers.Select(m => m.Value).ToHashSet();
        return [.. markers.Where(m => values.Contains(m.Value - 1) || values.Contains(m.Value + 1)).Select(m => m.Index)];
    }

    /// <summary>A word that can name what is counted: "March 5 invoices", but not "March 5 is", "March 5 has passed", "March 5 at noon".</summary>
    [GeneratedRegex(@"^[ \u00A0]+(?!(?:is|are|was|were|be|been|has|have|had|do|does|did|will|would|shall|should|can|could|may|might|must|cannot"
        + @"|not|and|or|but|so|than|then|that|this|these|those|which|who|where|when|while|because|if|as|at|in|on|of|to|from|for|by|with|within|without"
        + @"|before|after|until|till|since|through|during|between|per|via|only|also|already|still|the|a|an|he|she|(?-i:[Ii]t)|we|you|they|i)\b)\p{L}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CountedAfter();

    [GeneratedRegex(@"^[ \t>#*]*(?<n>\d{1,3})[.)](?=(?:[^\S\n]|\*)+[^\s*])", RegexOptions.Multiline)]
    private static partial Regex ListNumber();

    /// <summary>
    /// A number from the answer that looks like a year (four digits in 1900–2100 without a decimal part, percent sign, unit or currency). The year of
    /// a source date also supports it („w 2026 r.” against „do dnia 24.11.2026”), while the day and month of a date do not.
    /// </summary>
    private static bool IsYearLike(string text, NumberToken number) =>
        number.Value is >= 1900 and <= 2100 && !number.Percent && number.Text.Length == 4 && number.Text.All(char.IsDigit)
        // In 'in 2026 USD rose', USD is the subject of the sentence. See CurrencyOf.
        && (!UnitAfter().IsMatch(text.AsSpan(number.Start + number.Text.Length))
            || (YearWordBefore().IsMatch(Before(text, number.Start))
                && CurrencyNameAfter().IsMatch(text.AsSpan(number.Start + number.Text.Length))))
        && (YearWordAfter().IsMatch(text.AsSpan(number.Start + number.Text.Length))
            || !CurrencyBefore().IsMatch(text.AsSpan(Math.Max(0, number.Start - 40), Math.Min(40, number.Start))));

    /// <summary>Dates: „24.11.2026”, „24-11-2026”, „24/11/2026”, „2026-11-24”, „24 listopada 2026 r.” and „24 listopada” (without a year).</summary>
    private static List<DateToken> DatesIn(string text)
    {
        var found = new List<DateToken>();
        foreach (Match m in NumericDate().Matches(text))
        {
            Add(m.Groups["d"].Value, m.Groups["m"].Value, m.Groups["y"].Value, new Span(m.Index, m.Length));
        }

        foreach (Match m in IsoDate().Matches(text))
        {
            Add(m.Groups["d"].Value, m.Groups["m"].Value, m.Groups["y"].Value, new Span(m.Index, m.Length));
        }

        foreach (Match m in WordDate().Matches(text))
        {
            var month = Array.IndexOf(MonthGenitive, m.Groups["m"].Value.ToLowerInvariant()) + 1;
            Add(m.Groups["d"].Value, month.ToString(CultureInfo.InvariantCulture), m.Groups["y"].Success ? m.Groups["y"].Value : null, new Span(m.Index, m.Length));
        }

        foreach (Match m in EnglishDate().Matches(text))
        {
            var month = (Array.IndexOf(EnglishMonths, m.Groups["m"].Value[..3].ToLowerInvariant()) + 1).ToString(CultureInfo.InvariantCulture);
            var year = m.Groups["y"].Success ? m.Groups["y"].Value : null;
            var day = m.Groups["d"];

            // "In March 12 invoices", "January 25, February 30": the number may be a count. "24 November", "on March 12" and "March 12th" are dates.
            var uncertain = year is null && day.Index > m.Index && !m.Groups["sure"].Success;
            Add(day.Value, month, year, new Span(m.Index, uncertain ? day.Index + day.Length - m.Index : m.Length), english: true, uncertain: uncertain);
            if (m.Groups["d2"] is { Success: true } last)
            {
                Add(last.Value, month, year, new Span(last.Index, last.Length), english: true, partOfRange: true, uncertain: uncertain);
            }
        }

        // „12–21.08.2026”, „od 12 do 21 sierpnia 2026”, „28.02–10.03.2026”: the first day takes the year, and the month when it has none, from the end
        // of the range. Without a word such as „od” it is uncertain, because „Etap 1 – 31.12.2026” looks the same. „Phase 2 - 2026-12-31” is
        // never a range: a date that starts with the year has no day that the first number could belong to.
        for (var i = found.Count - 1; i >= 0; i--)
        {
            var date = found[i];
            var from = Math.Max(0, date.Start - 24);
            var yearFirst = date.Length > 2 && char.IsDigit(text[date.Start + 1]) && char.IsDigit(text[date.Start + 2]);
            if (yearFirst || !char.IsDigit(text[date.Start]) || FirstDayOfRange().Match(text[from..date.Start]) is not { Success: true } first)
            {
                continue;
            }

            var (d, m) = (first.Groups["d"], first.Groups["m"]);
            var day = int.Parse(d.ValueSpan, CultureInfo.InvariantCulture);
            var month = m.Success ? int.Parse(m.ValueSpan, CultureInfo.InvariantCulture) : date.Month;
            var span = new Span(from + d.Index, (m.Success ? m.Index + m.Length : d.Index + d.Length) - d.Index);
            if (day is >= 1 and <= 31 && month >= 1 && (month < date.Month || (month == date.Month && day < date.Day)) && !Taken(span))
            {
                found.Add(date with
                {
                    Day = day, Month = month, Span = span, Valid = day <= DateTime.DaysInMonth(date.Year ?? 2024, month),
                    Uncertain = !first.Groups["sure"].Success, YearOfRange = true,
                });
            }
        }

        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        return found;

        bool Taken(Span span) => found.Any(f => f.Start < span.Start + span.Length && span.Start < f.Start + f.Length);

        void Add(string d, string m, string? y, Span span, bool english = false, bool partOfRange = false, bool uncertain = false)
        {
            // Month 1–12 and day 1–31 make it a date notation. A day that the month does not have („29 lutego 2026”) is an impossible date: it matches
            // nothing, but it does not fall apart into the ordinary numbers 29 and 2026 either.
            if (!int.TryParse(CitationReferences.NormalizeDecimalDigits(d), NumberStyles.None, CultureInfo.InvariantCulture, out var day)
                || !int.TryParse(CitationReferences.NormalizeDecimalDigits(m), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
                || month is < 1 or > 12 || day is < 1 or > 31)
            {
                return;
            }

            int? year = null;
            if (y is not null)
            {
                if (!int.TryParse(CitationReferences.NormalizeDecimalDigits(y), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                    || parsed is < 1900 or > 2100)
                {
                    return;
                }

                year = parsed;
            }

            if (!partOfRange && Taken(span))
            {
                return;
            }

            var valid = day <= DateTime.DaysInMonth(year ?? 2024, month);
            found.Add(new DateToken(day, month, year, span, valid, english, uncertain));
        }
    }

    private static readonly string[] EnglishMonths = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    private static readonly string[] MonthGenitive =
        ["stycznia", "lutego", "marca", "kwietnia", "maja", "czerwca", "lipca", "sierpnia", "września", "października", "listopada", "grudnia"];

    /// <summary>Times „10:00”, „9:30”, „11:30:00” (minutes since midnight and the seconds, when given).</summary>
    private static List<TimeToken> TimesIn(string text)
    {
        var times = new List<TimeToken>();
        foreach (Match match in TimePattern().Matches(text))
        {
            var hour = CitationReferences.ReadDecimalDigits(match.Groups["h"].ValueSpan);
            var minute = CitationReferences.ReadDecimalDigits(match.Groups["m"].ValueSpan);
            var second = CitationReferences.ReadDecimalDigits(match.Groups["s"].ValueSpan);
            if (match.Groups["half"] is { Success: true } half)
            {
                if (hour is < 1 or > 12)
                {
                    continue;
                }

                hour = (hour % 12) + (half.ValueSpan is "p" or "P" ? 12 : 0);
            }

            if (hour < 24 && minute < 60 && second < 60)
            {
                times.Add(new TimeToken(hour * 60 + minute, match.Groups["s"].Success ? second : null, new Span(match.Index, match.Length)));
            }
        }
        return times;
    }

    internal static IEnumerable<(decimal Value, decimal? Alternative, int Start, string Text,
        int DecimalPlaces, int AlternativeDecimalPlaces, int CurrencyStart, int CurrencySign)> AmountCandidates(string text) =>
        Numbers(text, AmountPattern()).Where(number => !number.Percent).Select(number => (number.Value, number.Alternative, number.Start, number.Text,
            number.DecimalPlaces, number.AlternativeDecimalPlaces, number.CurrencyStart, number.CurrencySign));

    /// <summary>
    /// Numbers in Polish and English text: thousands groups with a space or a comma, decimal comma or dot, multipliers (tys., mln, mld,
    /// thousand, million, billion) and percentages. Parts of dates and times are not numbers; dates and times are checked separately.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="pattern">Another pattern of a number.</param>
    /// <param name="source">The text is a source.</param>
    /// <param name="dates">What was read as a date; by default all dates except the uncertain ones, whose number stays available.</param>
    private static List<NumberToken> Numbers(string text, Regex? pattern = null, bool source = false, List<DateToken>? dates = null)
    {
        // „12 | March” may also be the end of one column and the start of the next, so in a source the number stays available.
        dates ??= [.. DatesIn(text).Where(d => !d.Uncertain && !(source && d.English && d.Year is null))];
        var excluded = dates.Select(d => d.Span).Concat(TimesIn(text).Select(t => t.Span)).ToList();
        var found = new List<NumberToken>();
        foreach (Match match in (pattern ?? NumberPattern()).Matches(text))
        {
            if (excluded.Any(e => e.Start < match.Index + match.Length && match.Index < e.Start + e.Length))
            {
                continue;
            }

            var currency = match.Groups["currency"];
            var currencyStart = currency.Success ? currency.Index : -1;
            var prefixSign = match.Groups["currencySign"];
            var currencySign = prefixSign.Success ? prefixSign.Index : -1;
            var percent = match.Groups["percent"].Success;

            // A number such as „5.1.2” or „1.2.3.4”: each part separately; „1.234.567” (only groups of three digits after the dots) is thousands.
            if (match.Groups["dotted"] is { Success: true } dotted)
            {
                var parts = match.Groups["part"].Captures;
                if (parts[0].Length <= 3 && parts.Skip(1).All(p => p.Length == 3))
                {
                    var digits = CitationReferences.NormalizeDecimalDigits(string.Concat(parts.Select(p => p.Value)));
                    if (decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var thousands))
                    {
                        found.Add(new NumberToken(thousands, Significant(digits), percent, dotted.Value, dotted.Index,
                            CurrencyStart: currencyStart, CurrencySign: currencySign));
                    }

                    continue;
                }

                foreach (Capture part in parts)
                {
                    var digits = CitationReferences.NormalizeDecimalDigits(part.Value);
                    if (decimal.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                    {
                        found.Add(new NumberToken(value, Significant(digits), percent, part.Value, part.Index));
                    }
                }

                continue;
            }

            // Thousands groups with a space or a dot („1 234 567,89”, „1.234,56”), decimal comma or dot („3,2”, „3.25”).
            // A single group after a dot without a comma („1.250”) is ambiguous: thousands in Polish, a fraction in JSON and in English,
            // so both values are kept (the Polish one first). „0.125” is always a fraction. English notation with a thousands comma and a decimal
            // dot („12,500.00”) or with several groups („1,234,567”) is thousands; a single group after a comma („12,500”) is 12.5 in Polish
            // and 12500 in English (both values, the Polish one first; „0,125” is always a fraction).
            var numeric = match.Groups["number"];
            var compact = CitationReferences.NormalizeDecimalDigits(Spaces().Replace(numeric.Value, ""));
            decimal? alternative = null;
            var alternativeDecimalPlaces = 0;
            if (EnglishThousands().IsMatch(compact))
            {
                compact = compact.Replace(",", "", StringComparison.Ordinal);
            }
            else if (SingleDotGroup().IsMatch(compact))
            {
                if (!compact.StartsWith("0.", StringComparison.Ordinal))
                {
                    if (decimal.TryParse(compact, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedAlt))
                    {
                        alternative = parsedAlt;
                        alternativeDecimalPlaces = FractionLength(compact);
                    }

                    compact = compact.Replace(".", "", StringComparison.Ordinal);
                }
            }
            else
            {
                if (SingleCommaGroup().IsMatch(compact) && !compact.StartsWith("0,", StringComparison.Ordinal)
                    && decimal.TryParse(compact.Replace(",", "", StringComparison.Ordinal), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedAlt))
                {
                    alternative = parsedAlt;
                }

                compact = (DotThousands().IsMatch(compact) ? compact.Replace(".", "", StringComparison.Ordinal) : compact).Replace(',', '.');
            }

            if (!decimal.TryParse(compact, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
            {
                continue;
            }

            var multiplier = match.Groups["unit"].Value.ToLowerInvariant() switch
            {
                "" => 1m,
                ['t', 'r', ..] => 1_000_000_000_000m,   // trillion
                ['t', ..] or ['k', ..] => 1_000m,
                "mln" or "m" or "mn" or ['m', 'i', 'l', 'i', 'o', ..] or ['m', 'i', 'l', 'l', ..] => 1_000_000m,
                _ => 1_000_000_000m,   // mld, miliard..., billion, bn
            };
            if (multiplier != 1m && Math.Abs(number) > decimal.MaxValue / multiplier)
            {
                continue;
            }

            decimal? scaledAlternative = alternative is { } alt
                && (multiplier == 1m || Math.Abs(alt) <= decimal.MaxValue / multiplier)
                    ? alt * multiplier
                    : null;
            var literal = text[numeric.Index..(match.Index + match.Length)].TrimEnd();
            found.Add(new NumberToken(number * multiplier, Significant(compact), percent, literal, numeric.Index,
                multiplier != 1m || compact.Contains('.', StringComparison.Ordinal), scaledAlternative,
                FractionLength(compact), alternativeDecimalPlaces, currencyStart, currencySign, multiplier));
        }

        // „15–20 tys. zł”, „od 1,5 do 2 mln”, „$15 to $20 million”: the unit is written once, at the end of the range.
        // In „od 500 do 2 tys. zł” the first number is larger than the 2, so it has no unit.
        for (var i = found.Count - 2; i >= 0; i--)
        {
            var (first, last) = (found[i], found[i + 1]);
            if (first.Multiplier == 1m && last.Multiplier > 1m && first.Alternative is null && !first.Percent && first.Value <= last.Value / last.Multiplier
                && Math.Abs(first.Value) <= decimal.MaxValue / last.Multiplier
                && RangeLink().IsMatch(text.AsSpan(first.Start + first.Span.Length, last.Start - first.Start - first.Span.Length)))
            {
                found[i] = first with { Value = first.Value * last.Multiplier, Alternative = first.Value, Approximate = true, Multiplier = last.Multiplier };
            }
        }

        return found;
    }

    [GeneratedRegex(@"\A[ \u00A0\u202F]*(?:[-\u2010-\u2014]|do|to)[ \u00A0\u202F]*(?:" + CurrencyExpression + @"[ \u00A0\u202F]*)?\z")]
    private static partial Regex RangeLink();

    private static int FractionLength(string number)
    {
        var separator = number.IndexOf('.');
        return separator < 0 ? 0 : Math.Min(28, number.Length - separator - 1);
    }

    /// <summary>Significant digits of a notation („1,2” → 2, „1 234 567” → 7, „0,05” → 1).</summary>
    private static int Significant(string digits)
    {
        var plain = digits.Replace(".", "", StringComparison.Ordinal).Replace(",", "", StringComparison.Ordinal);
        var trimmed = plain.TrimStart('0');
        return Math.Max(1, (digits.Contains('.') || digits.Contains(',') ? trimmed : trimmed.TrimEnd('0')).Length);
    }

    /// <summary>The range of values that may round to this one; slightly wider than necessary.</summary>
    private static (decimal Low, decimal High) RoundedFrom(decimal value, int significant)
    {
        var margin = Math.Abs(value) / Math.Max(1, (decimal)Math.Pow(10, Math.Clamp(significant - 1, 0, 20)));
        return (value - Math.Min(margin, decimal.MaxValue / 4), value > decimal.MaxValue / 4 ? decimal.MaxValue : value + margin);
    }

    /// <summary>Rounding to the given number of significant digits.</summary>
    private static decimal Round(decimal value, int significant)
    {
        if (value == 0)
        {
            return 0;
        }

        // The power of ten is computed in decimal, not with (decimal)Math.Pow: since .NET 11 the double → decimal conversion keeps
        // all digits (0.1 → 0.1000000000000000055…), so the result 12.300000000000000682… was not equal to 12.3 from the answer.
        var magnitude = (int)Math.Floor(Math.Log10((double)Math.Abs(value)));
        var exponent = magnitude - significant + 1;
        if (exponent <= 0)
        {
            return -exponent > 28 ? value : Math.Round(value, -exponent, MidpointRounding.AwayFromZero);
        }

        var scale = 1m;
        for (var i = 0; i < exponent; i++)
        {
            scale *= 10m;
        }

        // Near the upper bound of decimal (about 7.9 × 10^28) rounding up does not fit in the type, so the value stays unchanged.
        var rounded = Math.Round(value / scale, MidpointRounding.AwayFromZero);
        return Math.Abs(rounded) > decimal.MaxValue / scale ? value : rounded * scale;
    }

    /// <summary>A short quote in an inflected form: consecutive source words with the same stems (<see cref="PolishNames.Stem"/>).</summary>
    private static bool InflectedIn(string quote, SourceText source)
    {
        var sourceStems = source.Stems;
        var words = Words().Matches(quote).Select(m => PolishNames.Stem(m.Value)).ToList();
        if (words.Count == 0 || words.Count > MaxInflectedQuoteWords)
        {
            return false;
        }

        for (var i = 0; i + words.Count <= sourceStems.Count; i++)
        {
            var all = true;
            for (var j = 0; j < words.Count && all; j++)
            {
                all = SameStem(words[j], sourceStems[i + j].Stem);
            }

            var last = sourceStems[i + words.Count - 1].Span;
            if (all && !CutsNumber(source.Text, new Span(sourceStems[i].Span.Start, last.Start + last.Length - sourceStems[i].Span.Start)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a text fragment starts or ends inside a number: its decimal part („10” of „10,5”) or a thousands group („10” of „10 000”)
    /// stands before or after the fragment. A neighboring table cell and a new line are already another number.
    /// </summary>
    private static bool CutsNumber(string text, Span fragment)
    {
        var start = fragment.Start;
        var end = start + fragment.Length;
        return (char.IsDigit(text[end - 1]) && Continues(end)) || (char.IsDigit(text[start]) && start > 0 && Continues(start - 1));

        // The separator at position at joins the digits on both sides into one number.
        bool Continues(int at)
        {
            if (at <= 0 || at + 1 >= text.Length || !char.IsDigit(text[at - 1]) || !char.IsDigit(text[at + 1]))
            {
                return false;
            }

            return text[at] is ',' or '.' || (text[at] is ' ' or '\u00A0' or '\u202F' && Digits(at + 1, 1) == 3 && Digits(at - 1, -1) <= 3);
        }

        int Digits(int from, int step)
        {
            var count = 0;
            for (var i = from; i >= 0 && i < text.Length && char.IsDigit(text[i]); i += step)
            {
                count++;
            }

            return count;
        }
    }

    /// <summary>
    /// Whether the quote states the value with a minus sign: „-1 230,00”, „−1 230,00”, „1 230,00-” or in an accounting bracket „(1 230,00 zł)”.
    /// The verifier accepts a word instead of a minus sign („strata”); establishing a fact requires the minus sign to be in the document.
    /// </summary>
    internal static bool StatesNegative(string quote, decimal value)
    {
        var number = Math.Abs(value);
        var tokens = Numbers(quote);
        var stated = tokens.Where(token => token.Value == number || token.Alternative == number).ToList();
        if (stated.Count == 0)
        {
            // A table in tys. or mln. When the full amount is in the quote, only that amount counts: „pkt (2): kwota 2 000 zł” is not −2000.
            stated = [.. tokens.Where(token => token is { Percent: false, Multiplier: 1m }
                && (Scaled(token.Value) || (token.Alternative is { } alternative && Scaled(alternative))))];
        }

        return stated.Any(HasMinus);

        bool Scaled(decimal v) => v == number / 1_000m || v == number / 1_000_000m;

        // A sign attached to the amount counts here also after another number („5% -3%”): the caller already says that the value is negative.
        bool HasMinus(NumberToken token)
        {
            var span = token.Span;
            var after = span.Start + span.Length;
            return (DashOf(quote, span.Start) is { Attached: true, Start: var dash } && (dash == 0 || !char.IsLetterOrDigit(quote[dash - 1])))
                || MinusBefore(quote, token, IsYearLike(quote, token), []) >= 0
                || (after < quote.Length && quote[after] is '-' or '\u2212' && (after + 1 == quote.Length || !char.IsLetterOrDigit(quote[after + 1])))
                || InAccountingBracket(quote, span);
        }
    }

    /// <summary>Whether the bracket holds only the amount, also with a currency and spaces: „(1 230,00 zł)”, „($1,200.00)”, „( 1 200 tys. zł )”.</summary>
    private static bool InAccountingBracket(string text, Span span)
    {
        var from = Math.Max(0, span.Start - 16);
        var before = text.AsSpan(from, span.Start - from);
        if (!AccountingBracketStart().IsMatch(before)) return false;
        // An amount following a quoted name describes the offer. An opening quote in a JSON field is different.
        var label = before[..before.LastIndexOf('(')].TrimEnd();
        if (label is [.., var last, '"' or '”' or '»'] && char.IsLetterOrDigit(last)) return false;
        return AccountingBracketEnd().IsMatch(text.AsSpan(span.Start + span.Length));
    }

    [GeneratedRegex(@"\([ \u00A0\u202F]*(?:" + CurrencyExpression + @"[ \u00A0\u202F]*)?\z")]
    private static partial Regex AccountingBracketStart();

    // Period at the start: the span of a number does not include the period of an abbreviation („1 200 tys.”).
    [GeneratedRegex(@"^\.?[ \u00A0\u202F]*(?:" + CurrencyExpression + @")?[ \u00A0\u202F]*\)")]
    private static partial Regex AccountingBracketEnd();

    /// <summary>
    /// The dash before a number, also with spaces and a currency in between („-$125”, „-PLN 125”, „- 125”). Attached: no space after the dash.
    /// Currency: one stands between the dash and the number.
    /// </summary>
    private static (int Start, bool Attached, bool Currency)? DashOf(string text, int number)
    {
        var from = Math.Max(0, number - 40);
        return text.AsSpan(from, number - from).IndexOfAny("-\u2010\u2011\u2013\u2212") >= 0
            && SignBefore().Match(text.Substring(from, number - from)) is { Success: true } match
            ? (from + match.Index, match.Groups["gap"].Length == 0, match.Groups["currency"].Success)
            : null;
    }

    /// <summary>
    /// Position of the minus sign of a number, or -1 when it has none. The sign is a dash attached to the number or to its currency, on either
    /// side of the currency („-$125”, „$-125”, „PLN -125”), preceded by a space, the start of a line, an opening character or the currency.
    /// U+2212 may also be followed by a space (<see cref="IsSpacedMinus"/>). A dash of a range („100-200”, „100 zł –200 zł”), of a document
    /// number („FV-12”), of a year in a name („Strategia -2030”), of a parenthetical („–1 200 zł–”) and of a list item without a space is not
    /// a minus sign.
    /// </summary>
    /// <param name="text">The text with the number.</param>
    /// <param name="number">The number.</param>
    /// <param name="year">The number looks like a year.</param>
    /// <param name="listDashes">Dashes of list items (<see cref="ListDashes"/>).</param>
    /// <param name="column">The number before the dash is another column, not the start of a range.</param>
    private static int MinusBefore(string text, NumberToken number, bool year, HashSet<int> listDashes, bool column = false)
    {
        if (DashOf(text, number.Start) is not var (at, attached, currency) || listDashes.Contains(at))
        {
            return -1;
        }

        var from = Math.Max(0, at - 40);
        var before = text.AsSpan(from, at - from);
        var afterCurrency = CurrencyAtEnd().IsMatch(before);
        var glued = at > 0 && !char.IsWhiteSpace(text[at - 1])
            && text[at - 1] is not ('(' or '[' or ':' or '=' or '|' or '*' or '_' or '>' or '<' or '~' or '"' or '\u201E' or '\u201C' or '\u00AB');

        // „$-125”, but not „FV-125” and not the pair „EUR-PLN 4,25”.
        if (glued && (!afterCurrency || currency))
        {
            return -1;
        }

        // Only a dash after a space can start a column; „200 PLN-100 PLN” and „(100,00 + 20,00) − 50,00” join two numbers.
        if ((!(column && attached && !glued) && NumberBeforeDash().IsMatch(attached ? before : before.TrimEnd(" \t\u00A0\u202F)")))
            || (year && YearBeforeDash().IsMatch(before)))
        {
            return -1;
        }

        // A year after a word („Strategia -2030”) belongs to a name; only the minus sign U+2212 or a currency („PLN -2000”, „-$2000”) makes such a number negative.
        if (year && !currency && text[at] != '\u2212' && !(afterCurrency && !glued)
            && before.TrimEnd(" \t\u00A0\u202F*_") is [.., var last] && char.IsLetter(last))
        {
            return -1;
        }

        var end = number.Start + number.Text.Length;
        var after = text.AsSpan(end, Math.Min(80, text.Length - end));
        if (!attached)
        {
            return IsSpacedMinus(text[at], before, after, amount: currency || afterCurrency || number.DecimalPlaces == 2) ? at : -1;
        }

        return text[at] != '\u2013' || !(after.IndexOf('\n') is var lineEnd and >= 0 ? after[..lineEnd] : after).Contains('\u2013') ? at : -1;
    }

    /// <summary>
    /// Whether a dash followed by a space is a minus sign. A hyphen only after a currency symbol („$ - 125.00”). U+2212 in a cell or after a
    /// colon, before an amount of money („Balance − 125.00 PLN”), and at the start of a line only when the amount is alone there. Otherwise it
    /// is a dash between words („Termin − 14 dni”) or a list marker.
    /// </summary>
    private static bool IsSpacedMinus(char dash, ReadOnlySpan<char> before, ReadOnlySpan<char> after, bool amount)
    {
        var line = before[(before.LastIndexOf('\n') + 1)..].TrimEnd(" \t\u00A0\u202F");
        if (dash != '\u2212')
        {
            return dash == '-' && line is [.., '$' or '€' or '£'];
        }

        return line.Trim("> \t") is [.., var last]
            ? last is ':' or '=' or '|' or '(' || ((amount || CurrencyAtStart().IsMatch(after)) && !DashBeforeWord().IsMatch(after))
            : AmountEndsLine().IsMatch(after);
    }

    /// <summary>
    /// Starts of the numbers that a source certainly gives with a minus sign: „-120,00”, „−120,00”, „-$120.00”, „120,00-” and „(120,00)”. Doubtful
    /// notation is left out, because it would give a false warning: a list dash, a range, a dash after a word („Montaż –1 200 zł”) and an
    /// amount in a parenthesis after a word („kara (120,00 zł)”, „czternaście (14) dni”). In a statement in thousands or millions
    /// (<paramref name="scaled"/>) a whole number in parentheses that ends a cell or follows the name of a result is negative too („Przepływy razem (253)”).
    /// </summary>
    private static HashSet<int> NegativeNumbers(string text, List<NumberToken> numbers, Func<int, bool> scaled)
    {
        var found = new HashSet<int>();
        var listDashes = ListDashes(text);
        NumberToken? previous = null;
        foreach (var number in numbers)
        {
            var amount = number.DecimalPlaces == 2;
            var end = number.Start + number.Span.Length;
            var after = text.AsSpan(end, Math.Min(60, text.Length - end));
            var from = Math.Max(0, number.Start - 60);
            var before = text.AsSpan(from, number.Start - from);
            if (before is [.., '$' or '€' or '£'])
            {
                before = before[..^1];
            }

            // An amount with two decimal places after another number of its row („1 szt. -120,00 23% -27,60”) is a column. Only two amounts
            // that go up may be a range written with a space: „100,00 -200,00 zł”.
            var column = amount && previous is { } left
                && (left.DecimalPlaces != 2 || left.Percent || left.Value >= number.Value || found.Contains(left.Start));
            if (number.Value != 0
                && ((MinusBefore(text, number, IsYearLike(text, number), amount && AmountEndsLine().IsMatch(after) ? [] : listDashes, column) is var minus and >= 0
                        && !IsDashAfterWord(text, minus, amount))
                    || TrailingMinus().IsMatch(after)
                    || (amount && NegativeBracketEnd().IsMatch(after)
                        && (NegativeBracketStart().IsMatch(before) || (after.TrimStart() is [')', ..] && NegativeBracketAfterLabel().IsMatch(before))))
                    || (number.Value > 10 && !number.Percent && BracketEndsCell().IsMatch(after) && !IsYearLike(text, number)
                        && (NegativeBracketStart().IsMatch(before)
                            || (NegativeBracketAfterLabel().IsMatch(before) && FlowLabel().IsMatch(before[(before.LastIndexOf('\n') + 1)..]) && !ReferenceBeforeBracket().IsMatch(before)))
                        && scaled(number.Start))))
            {
                found.Add(number.Start);
            }

            previous = number;
        }

        return found;
    }

    /// <summary>
    /// An en dash after a word may be only a dash, and before a number without cents so may a hyphen („Montaż -1 200 zł”, „Termin -14 dni”). After
    /// a currency („PLN –120,00”) it is a sign, and a hyphen is one also after the name of a result („Saldo końcowe -500 zł”) and in a column of
    /// its own.
    /// </summary>
    private static bool IsDashAfterWord(string text, int dash, bool amount)
    {
        var from = Math.Max(0, dash - 40);
        var before = text.AsSpan(from, dash - from);
        return text[dash] != '\u2212' && WordAtEnd().IsMatch(before) && !CurrencyAtEnd().IsMatch(before)
            && (text[dash] == '\u2013' || !(amount || ColumnGapAtEnd().IsMatch(before) || ResultLabelAtEnd().IsMatch(before)
                || (dash + 1 < text.Length && char.IsAsciiDigit(text[dash + 1]) && ChangeLabelAtEnd().IsMatch(before))));
    }

    /// <summary>Whether the number has a dash or an accounting bracket that may be a minus sign. Broad on purpose: without certainty there is no warning.</summary>
    private static bool HasNegativeNotation(string text, Span span)
    {
        var end = span.Start + span.Length;
        var from = Math.Max(0, span.Start - 200);
        return DashBefore().IsMatch(text.AsSpan(from, span.Start - from))
            || (end < text.Length && text[end] is '-' or '\u2212' && (end + 1 == text.Length || !char.IsLetterOrDigit(text[end + 1])))
            || InAccountingBracket(text, span);
    }

    /// <summary>Results of the subtractions written in the text ("2,310 − 1,842 = 468 kWh"), confirmed by calculation.</summary>
    private static HashSet<decimal> DifferencesShown(string text)
    {
        var found = new HashSet<decimal>();
        if (!text.Contains('='))
        {
            return found;
        }

        var numbers = Numbers(text, dates: []);
        for (var i = 2; i < numbers.Count; i++)
        {
            var (from, less, result) = (numbers[i - 2], numbers[i - 1], numbers[i]);
            if (from.Value - less.Value == result.Value && MinusBetween().IsMatch(Between(from, less)) && EqualsBetween().IsMatch(Between(less, result)))
            {
                found.Add(result.Value);
            }
        }

        return found;

        ReadOnlySpan<char> Between(NumberToken left, NumberToken right)
        {
            var end = left.Start + left.Span.Length;
            return right.Start > end ? text.AsSpan(end, right.Start - end) : default;
        }
    }

    /// <summary>Whether the number has an explicit plus ("+1200", "+ 1 200 zł", "+$120") and is not a part of a sum ("100 + 20").</summary>
    private static bool HasPlus(string text, Span span)
    {
        var from = Math.Max(0, span.Start - 40);
        var before = text.AsSpan(from, span.Start - from);
        foreach (var sign in PlusAtEnd().EnumerateMatches(before))
        {
            return !NumberBeforeDash().IsMatch(before[..sign.Index]);
        }

        return false;
    }

    /// <summary>
    /// The part of the sentence about this number. It ends at a comma or a semicolon followed by a space when another amount stands beyond it, seen
    /// from the number. Without another amount the word may be about this one ("Zwrot, zgodnie z umową: +120,00 zł").
    /// </summary>
    private static (int From, int To) OwnClause(string text, Span span, int from, int to)
    {
        var end = span.Start + span.Length;
        var left = from;
        var right = to;
        foreach (var number in Numbers(text[from..to], AmountPattern()))
        {
            var start = from + number.Start;
            var after = start + number.Span.Length;
            if (!number.Percent && number.DecimalPlaces != 2 && number.CurrencyStart < 0 && !CurrencyAtStart().IsMatch(text.AsSpan(after)))
            {
                continue;
            }

            if (after <= span.Start && Boundary(after, span.Start, number.Percent) is { } before)
            {
                left = before + 1;
            }
            else if (start >= end && Boundary(end, start, number.Percent) is { } next)
            {
                right = next;
                break;
            }
        }

        return (left, right);

        int? Boundary(int first, int last, bool percent)
        {
            if (percent && EquivalentAmount().IsMatch(text.AsSpan(first, last - first))) return null;
            for (var i = first; i + 1 < last; i++)
            {
                if ((!percent && text[i] is ',' or ';' && char.IsWhiteSpace(text[i + 1]))
                    || (char.IsWhiteSpace(text[i]) && NextAmountLabel().IsMatch(text.AsSpan(i + 1, last - i - 1))))
                {
                    return i;
                }
            }

            return null;
        }
    }

    /// <summary>Whether the dash before the number only marks a list item: „- 120,00 zł” at the start of a line, or one of <paramref name="listDashes"/>.</summary>
    private static bool IsListMarker(string text, int start, HashSet<int> listDashes)
    {
        const string Between = " \t\u00A0\u202F*_";
        var from = Math.Max(0, start - 200);
        var before = text.AsSpan(from, start - from).TrimEnd(Between);
        foreach (var currency in CurrencyAtEnd().EnumerateMatches(before))
        {
            before = before[..currency.Index].TrimEnd(Between);
            break;
        }

        var dash = from + before.Length - 1;
        if (dash < 0 || text[dash] is not ('-' or '\u2010' or '\u2011' or '\u2013'))
        {
            return false;
        }

        if (listDashes.Contains(dash))
        {
            return true;
        }

        var line = dash - 1;
        while (line >= 0 && text[line] is ' ' or '\t' or '>')
        {
            line--;
        }

        return dash < start - 1 && char.IsWhiteSpace(text[dash + 1]) && (line < 0 || text[line] == '\n');
    }

    /// <summary>
    /// Whether the text has a word for a negative amount („strata”, „rabat”, „zwrot”). „Korekta” does not count: it names the document and leaves
    /// open whether the amount goes up or down.
    /// </summary>
    private static bool SaysNegative(ReadOnlySpan<char> text)
    {
        foreach (var word in NegativeWord().EnumerateMatches(text))
        {
            if (!text[word.Index..].StartsWith("korekt", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A field name as separate words: „totalDiscount” → „total Discount”, „kwota_zwrotu” → „kwota zwrotu”.</summary>
    private static string FieldWords(string field) => FieldWordStart().Replace(field, " ");

    /// <summary>
    /// Lines of an answer under a word for a negative amount: rows of a table with such a header, and lines under a heading („## Koszty”) or
    /// list items under a line that ends with a colon („Potrącenia:”).
    /// </summary>
    private static List<Span> LinesUnderNegativeHeading(string text)
    {
        var found = new List<Span>();
        var (heading, list, table, tableHeader) = (false, false, false, false);
        for (var line = 0; line < text.Length;)
        {
            var newLine = text.IndexOf('\n', line);
            var end = newLine < 0 ? text.Length : newLine;
            var row = text.AsSpan(line, end - line).Trim("> \t\r*_");
            if (row is ['#', ..])
            {
                (heading, list, table) = (SaysNegative(row), false, false);
            }
            else if (row is ['|', ..])
            {
                tableHeader = table ? tableHeader : SaysNegative(row);
                table = true;
            }
            else if (row.Length == 0)
            {
                table = false;
            }
            else
            {
                table = false;
                if (row is [.., ':'])
                {
                    list = SaysNegative(row);
                }
                else if (!ListItem().IsMatch(text.AsSpan(line, end - line)))
                {
                    list = false;
                }
            }

            if (heading || list || (table && tableHeader))
            {
                found.Add(new Span(line, end - line));
            }

            line = end + 1;
        }

        return found;
    }

    /// <summary>Whether one of the spans, in ascending order, contains the position.</summary>
    private static bool Contains(List<Span> spans, int position)
    {
        var (low, high) = (0, spans.Count - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (position < spans[middle].Start)
            {
                high = middle - 1;
            }
            else if (position >= spans[middle].Start + spans[middle].Length)
            {
                low = middle + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Dashes of list items without a space („-1 200 zł za montaż”, below it „-300 zł za dojazd”): at least two items with a dash in one list.
    /// An item starts a line (also in a „&gt;” blockquote) or follows „&lt;br&gt;”; it may have more lines and an empty line before the next item.
    /// A new paragraph, a horizontal rule and a table cell boundary end the list. The minus sign U+2212 does not mark list items.
    /// Computed once for the whole text, because one line may hold thousands of numbers.
    /// </summary>
    private static HashSet<int> ListDashes(string text)
    {
        var found = new HashSet<int>();
        var last = -1;         // dash of the previous item of the same list
        var blank = false;     // the previous line was empty
        var table = false;     // table row
        var leading = true;    // only spaces and „>” markers since the start of the line
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                Item(from, i);
                from = i + 1;
                last = table ? -1 : last;
                (table, leading) = (false, true);
            }
            else if (text[i] == '|' && (table || leading))
            {
                Item(from, i);
                from = i + 1;
                last = -1;
                table = true;
            }
            else if (text[i] == '<' && LineBreakEnd(i) is var end and > 0)
            {
                Item(from, i);
                from = end;
                i = end - 1;
                leading = false;
            }
            else
            {
                leading &= char.IsWhiteSpace(text[i]) || text[i] == '>';
            }
        }

        Item(from, text.Length);
        return found;

        void Item(int start, int end)
        {
            while (start < end && (char.IsWhiteSpace(text[start]) || text[start] == '>'))
            {
                start++;
            }

            if (start == end)
            {
                blank = true;
                return;
            }

            if (text[start] is '-' or '\u2010' or '\u2011' or '\u2013' && start + 1 < end
                && (char.IsLetterOrDigit(text[start + 1]) || text[start + 1] is '€' or '$' or '£' or '*' or '_' or '(' or '"' or '\u201E'))
            {
                if (last >= 0)
                {
                    found.Add(last);
                    found.Add(start);
                }

                last = start;
            }
            else if (blank || text.AsSpan(start, end - start).StartsWith("--"))
            {
                last = -1;
            }

            blank = false;
        }

        // End of a „<br>”, „<br/>” or „<br />” tag; 0 when it is something else.
        int LineBreakEnd(int start)
        {
            if (!text.AsSpan(start).StartsWith("<br", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            var end = start + 3;
            while (end < text.Length && text[end] is ' ' or '/')
            {
                end++;
            }

            return end < text.Length && text[end] == '>' ? end + 1 : 0;
        }
    }

    // A number (with a unit) just before the dash, in the same line: „100 -200”, „100 zł netto –200 zł netto” is a carelessly written range.
    // Units from a list, not any word: „w 2025 wyniósł -1 200 zł” has a minus sign.
    [GeneratedRegex(@"\d[ \t\u00A0\u202F]*" + ScaleWord + @"?[ \t\u00A0\u202F]*(?:(?:" + SignedCurrency
        + @"|%|°C|szt\.?|sztuk\p{Ll}?|os\.|osób|osoby|dni|dzień|tyg\.|tygodni\p{Ll}?|mies\.?|miesi\p{Ll}{2,4}|lata?|godz\.?|godzin\p{Ll}?|min\.?|minut\p{Ll}?"
        + @"|k[Ww][hp]?|M[Ww][hp]?|G[Ww][hp]?|TWh|W[hp]?|kVAr|kVA|MVAr|MVA|kV|mV|V|mAh|Ah|kA|mA|A|[kMG]?Hz|h|kg|mg|ml|l|t|[ckm]?m[²³23]?)"
        + @"(?:/\p{L}{1,5}[²³23]?)?(?:[ \t\u00A0\u202F]*(?:netto|brutto))?)?[ \t\u00A0\u202F*_]*\z")]
    private static partial Regex NumberBeforeDash();

    // A year before a year: „2025 r. –2026 r.”.
    [GeneratedRegex(@"(?<!\d)(?:19|20|21)\d{2}[ \t\u00A0\u202F]*(?:r\.|rok\p{Ll}{0,2})[ \t\u00A0\u202F]*\z")]
    private static partial Regex YearBeforeDash();

    // A dash before a number in the source, also with a space, a currency and bold („- 1 200”, „-$1,200”, „-**5**”), but not a range „100-200”.
    // „±15” states a negative value too, also in „100±15”.
    [GeneratedRegex(@"(?:\u00B1|(?<!\d)[-\u2010\u2011\u2013\u2212])[ \u00A0\u202F]*(?:" + SignedCurrency + @"[ \u00A0\u202F]*)?[*_]*\z")]
    private static partial Regex DashBefore();

    // The amount closes its line, possibly with a currency: a cell of a table read from a PDF, not a list item with a description.
    [GeneratedRegex(@"\A[ \t\u00A0\u202F]*(?:" + CurrencyExpression + @")?[ \t\r]*(?:\n|\z)")]
    private static partial Regex AmountEndsLine();

    [GeneratedRegex(@"\p{L}\.?[ \t\u00A0\u202F*_]*\z")]
    private static partial Regex WordAtEnd();

    // A tab or at least two spaces: this is how text read from DOCX and PDF separates columns.
    [GeneratedRegex(@"(?:\t|[ \u00A0\u202F]{2})[ \t\u00A0\u202F*_]*\z")]
    private static partial Regex ColumnGapAtEnd();

    [GeneratedRegex(@"(?<!\p{L})(?:sald[oa]|razem|suma|łącznie|ogółem|wynik|bilans|różnica|korekta|zmiana|zysk|dochód|marża|netto|brutto|stan|temperatura"
        + @"|total|sum|balance|result|net|gross|difference|change|profit|income|temperature)"
        + @"(?:[ \u00A0]+(?:(?:końcow|początkow|finansow|operacyjn|księgow|bilansow|roczn|miesięczn|kwartaln|bieżąc)\p{L}{1,3}|netto|brutto|konta|rachunku|kasy|roku|obrotów"
        + @"|net|gross|profit|income|loss)){0,2}[ \t\u00A0\u202F*_]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ResultLabelAtEnd();

    // "variance -3.2%", „pozostało -8 520 zł”: only with the minus sign attached to the number, because „pozostało - 14 dni” has a dash.
    [GeneratedRegex(@"(?<!\p{L})(?:odchylenie|pozostało|pozostaje|variance|deviation|remaining)[ \t\u00A0\u202F*_]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChangeLabelAtEnd();

    // A currency next to a sign, also with a country („US$”).
    private const string SignedCurrency = @"(?:(?<!\p{L})\p{Lu}{1,3}\$|" + CurrencyExpression + ")";

    [GeneratedRegex(@"[-\u2010\u2011\u2013\u2212](?<gap>[ \t\u00A0\u202F]*)(?<currency>" + SignedCurrency + @"[ \t\u00A0\u202F]*)?\z")]
    private static partial Regex SignBefore();

    [GeneratedRegex(@"\+[ \u00A0\u202F]?(?:" + SignedCurrency + @"[ \u00A0\u202F]*)?[*_]*\z")]
    private static partial Regex PlusAtEnd();

    [GeneratedRegex(@"(?<!\p{L})" + SignedCurrency + @"[ \t\u00A0\u202F]*\z")]
    private static partial Regex CurrencyAtEnd();

    [GeneratedRegex(@"\A[ \t\u00A0\u202F]*" + CurrencyExpression + @"(?!\p{L})")]
    private static partial Regex CurrencyAtStart();

    // When there are two amounts, a new label can separate them even without a comma. A conjunction alone may still join two refunds.
    [GeneratedRegex(@"\A[\s,;:–—-]*(?:czyli|tj\.|tzn\.|to jest|or|that is|i\.e\.)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EquivalentAmount();

    [GeneratedRegex(@"\A[*_(\[]*(?:wynik(?:i|u|ów|iem)?|sald[oa]|bilans(?:e|u|ów)?|suma|razem|zysk(?:i|u|ów)?|dochód|dochody|marża|cena|kwota|wartość|rabat|upust|zwrot|strata"
        + @"|results?|balances?|totals?|profits?|prices?|amounts?|discounts?|refunds?|loss)(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NextAmountLabel();

    // The second dash of a parenthetical: „− 1 200 zł − płatny z góry”.
    [GeneratedRegex(@"\A[ \t\u00A0\u202F]*(?:" + CurrencyExpression + @"[ \t\u00A0\u202F]*)?[-\u2013\u2212][ \t\u00A0\u202F]+\p{L}")]
    private static partial Regex DashBeforeWord();

    // „120,00-”, also with a currency or before the next such column („120,00- 27,60-”), but not „100- 200 zł” or „1 200- płatne z góry”.
    [GeneratedRegex(@"\A[-\u2212](?![\p{L}\d])(?=[ \t\u00A0\u202F]*(?:" + CurrencyExpression + @"(?!\p{L})|[^\p{L}\d \t\u00A0\u202F]|\z"
        + @"|\d(?:[\d.,\u00A0\u202F]|[ ](?=\d{3}(?!\d)))*[-\u2212](?![\p{L}\d])))")]
    private static partial Regex TrailingMinus();

    // „(120,00)” that is an amount of its own: in a cell, a column, after a colon or after a label („Razem brutto (120,00)”). After the amount in
    // words („sto złotych (100,00)”) and with a currency inside after a word („kara (120,00 zł)”) it is only a parenthesis.
    [GeneratedRegex(@"(?:^|[|:\t\[]|\)[ ]|[ ]{2})[ \u00A0*_]*(?:""[ \u00A0*_]*)?\([ \u00A0]*[€$£]?\z", RegexOptions.Multiline)]
    private static partial Regex NegativeBracketStart();

    [GeneratedRegex(@"\A[ \u00A0]*\)[ \u00A0*_]*(?:[|\t\r\n]|[ ]{2}|\z)")]
    private static partial Regex BracketEndsCell();

    // „Przepływy razem (253)” is an amount, and „Liczba pracowników (340)” has ordinary parentheses.
    [GeneratedRegex(@"(?<!\p{L})(?:przepływ|wynik|zysk|strat|sald|bilans|razem|sum|różnic|zmian|nakład|wydat|koszt|cash|flow|result|net(?!\p{L})|loss|profit|income|total|change)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FlowLabel();

    // „Koszty finansowe, nota (12)” and "section (253)" are references.
    [GeneratedRegex(@"(?<!\p{L})(?:not[aęyo]\p{L}?|pkt|punk\p{L}+|str|stron\p{L}+|ust|art|sekcj\p{L}+|poz|pozycj\p{L}+|nr|numer\p{L}*|zał|załącznik\p{L}*|tabel\p{L}+|rozdz\p{L}*|notes?|pages?|sections?|tables?|items?)\.?[ \u00A0*_]*\([ \u00A0]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceBeforeBracket();

    [GeneratedRegex(@"(?<!(?i:zł|złoty|złotych|złote|groszy|grosze|pln|eur|euro|usd))(?<=\p{L})[ \u00A0*_]+\([ \u00A0]*\z")]
    private static partial Regex NegativeBracketAfterLabel();

    [GeneratedRegex(@"\A[ \u00A0]*(?:\)[ \u00A0*_]*(?:" + CurrencyExpression + @")?|" + CurrencyExpression + @"[ \u00A0]*\)[*_]*)[.;]?(?:[ \u00A0]*(?:[|\t\r\n(""]|\z)|[ ]{2})")]
    private static partial Regex NegativeBracketEnd();

    [GeneratedRegex(@"_|(?<=\p{Ll})(?=\p{Lu})")]
    private static partial Regex FieldWordStart();

    [GeneratedRegex(@"\A[> \t]*(?:[-*+\u2010\u2011\u2013\u2022]|\d{1,3}[.)])")]
    private static partial Regex ListItem();

    [GeneratedRegex(@"(?<!\p{L})(?:skr[óa]c|wcześniej|przyspiesz|ujemn|minus|shorten|reduc|earlier)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShorterWord();

    // Words that express a minus sign: loss, negative balance, decrease, deduction, expense and cost („strata 1 200 zł” and „-1 200 zł” are the
    // same amount, and reports give costs and payments sometimes with the sign and sometimes without). „Do zapłaty” is not an outflow, only
    // the amount on an invoice. Money that goes out or is overpaid („wydał 120,50 zł”, „nadpłata”) is negative in a statement of an account.
    [GeneratedRegex(@"minus|(?<!\p{L})(?:strat(?!eg)|strac(?:i[łlć]|on)|ujemn|niedob|debet|deficyt|spad|zmniejsz|obniż|pomniejsz|potrąc|odlicz|odj[ąę]|rabat|upust|bonifik"
        + @"|zniż|korekt|zwrot|zwróc|wydat|wypływ|odpływ|wydał|wydan[eoy](?!\p{L})|kupi|pobra[nł]|przela[nł]|nadpłat|oszczęd|wypła(?:t|c(?!aln))|rozch|obciąż|zadłuż|niedopłat|uby[tłl]|odpis|niższ|mal(?:ał|ej|eją)|zmal|reduk|poniżej|mróz|mroz|(?<!nie\s)mniej"
        + @"|koszt|opłat|opłac|płatnoś|zapłac|(?<!do\s)zapłat|wychodz|utrat|utrac|tani|tańsz|dług(?!o|ie(?!m)|a|ą)|dłużn|zaleg(?!aliz)|zaniech|kar[aęyą](?!\p{L})"
        + @"|(?:za)?brak(?:uj|ł|ował|(?:i|ów)?:?[ \u00A0]+[*_]*(?=\d|\z))|najwięks\p{L}+\s+brak"
        // „Winien firmie 500 zł” is a debt, and „winien wnieść 500 zł” a duty. „Przekroczono o 500 zł” is a difference, and „przekroczył 500 zł” a value.
        + @"|win(?:ien|na|ne|ni)(?!\p{L})(?!(?:[^\n.!?;]|\.(?=\d)){0,60}?(?<!\p{L})\p{L}*(?:(?<!oś|zęś|ę)ć|móc)(?!\p{L}))"
        + @"|odzysk(?!\p{L}*\s+(?:ciep|energ|wtórn|rentown|płynn|równowag))|z\s+powrotem(?!\s+do(?!\p{L}))|zabra(?:ł|l[iy]|no)(?!\p{L}*\s+głos)|komorni|przekrocz(?:enie(?!\p{L})|(?=(?:[^\n.!?;]|\.(?=\d|\s+(?-i:\p{Ll}))){0,60}?(?<!\p{L})o(?!\p{L})))"
        + @"|loss|lost|missing|penalt|owe[ds]?(?!\p{L})|negativ|decreas|declin|deficit|discount|refund|debit|below|fell|fall|drop|down(?!l)|lower|reduc|expens|cost|payment|paid|withdr|spent|spend|bought|charged|overpa|saving"
        + @"|fees?(?!\p{L})|commission|tax(?:es)?(?!\p{L})|rent(?!\p{L})|purchas|sent(?!\p{L})|transferred|deduct|outflow|shortfall|overdra|shr[aiu]nk|slip(?:s|ped)?(?!\p{L})|less(?!\p{L})"
        + @"|prowizj|podat(?:ek|k)|składk|czynsz|rat[aęyą](?!\p{L})|zakup|wysłał|wysłano|gorsz|skurcz)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NegativeWord();

    // A breakdown of the amount from the previous sentence. „W tym” alone is not enough: „w tym okresie wynik wyniósł…”.
    [GeneratedRegex(@"(?<!\p{L})(?:obejmuj|składa(?:ją)?\s+się|w\s+tym:?\s+[*_]*\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BreakdownWord();

    // „Różnica wynosi 1 476,00 zł (1 200,00 zł netto + 276,00 zł VAT)”.
    [GeneratedRegex(@"\A\([^()\n+]*\d[^()\n+]*[ \u00A0]\+[ \u00A0][^()\n\d]*\d[^()\n]*\)")]
    private static partial Regex SumInBracket();

    [GeneratedRegex(@"wzr(?:os|ast)|zwięk|przyro|zysk|nadwyż|popraw|dodatn|increas|gain|grow|grew|rose|rise|surplus|profit|improv", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PositiveWord();

    [GeneratedRegex(@"(?<!\p{L})[Oo][ \u00A0]+[*_]*\z")]
    private static partial Regex DifferenceBefore();

    [GeneratedRegex(@"\A[ \u00A0\u202F]*(?:\p{L}{1,5}\.?[ \u00A0\u202F]*)?[-\u2013\u2212][ \u00A0\u202F]*\z")]
    private static partial Regex MinusBetween();

    [GeneratedRegex(@"\A[ \u00A0\u202F]*(?:\p{L}{1,5}\.?[ \u00A0\u202F]*)?=[ \u00A0\u202F*_]*\z")]
    private static partial Regex EqualsBetween();

    [GeneratedRegex(@"""(?<name>[^""\n]{1,60})""\s*:\s*-?\z")]
    private static partial Regex FractionField();

    // "fee": 0.99 is not 99%, and "changePct": 0.5 is half a percent.
    [GeneratedRegex(@"%|proc|percent|pct|pkt|cen[aęy]|kwot|opłat|oplat|kurs|koszt|stawkaZa|wag[aęi]|ilo[sś]|temp|price|amount|fee|cost|weight|qty|quantity|hours|godzin", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotFractionField();

    /// <summary>
    /// The same stems; longer ones may differ at the end by 1–2 letters (alternations that stemming does not remove). A word with a digit is
    /// a number („FV12345”), not an inflected form, so it must match as a whole.
    /// </summary>
    private static bool SameStem(string a, string b) =>
        a == b || (Math.Min(a.Length, b.Length) >= 5 && Math.Abs(a.Length - b.Length) <= 2
            && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal))
            && !(a.Length > b.Length ? a : b).Any(char.IsDigit));

    /// <summary>
    /// Finds a quote in the source (within a range of the normalized text). An ellipsis splits the quote into parts that must appear in order.
    /// Returns the positions of the parts in the normalized text, or null when the quote is not there. <paramref name="skipLetterless"/>
    /// (structured extraction): parts without letters do not locate the quote. <paramref name="maxSpan"/>: parts spread over more characters
    /// (and over more than 4 × the quote length) are a splice, not a quote.
    /// </summary>
    private static List<Span>? FindQuote(string quote, SourceText source, int from, int to, bool skipLetterless, int? maxSpan)
    {
        // Each part in variants: with the same line-break hyphenation rule as the source, without it (hyphen in the quote, en dash in the source:
        // „Kraków-Warszawa” against „Kraków–Warszawa”) and without hyphens between letters (en dash in the quote, hyphen in the source). First match wins.
        var needles = SplitAtEllipsis(quote)
            .Select(part => (Joined: Trim(Normalize(part.Text).Text), Plain: Trim(Normalize(part.Text, joinHyphens: false).Text), part.CutWord))
            .Where(n => n.Joined.Length > 0 && (!skipLetterless || n.Joined.Any(char.IsLetter)))
            .Select(n => (Variants: (string[])[.. new[] { n.Joined, n.Plain, IntraWordHyphen().Replace(n.Plain, "$1$2") }.Distinct()], n.CutWord))
            .ToList();
        if (needles.Count == 0)
        {
            return null;
        }

        var length = needles.Sum(n => (long)n.Variants[0].Length);   // for the span limit (the variants differ at most by hyphens)
        long? effectiveLimit = maxSpan is { } limit ? Math.Max((long)limit, length * 4) : null;
        var start = from;
        while (start < to)
        {
            // Successive occurrences of the first part: with a span limit the next parts are searched only in the window [position, spans[0].Start + effectiveLimit].
            var spans = new List<Span>(needles.Count);
            var position = start;
            var boundedMiss = false;
            for (var n = 0; n < needles.Count; n++)
            {
                var (variants, cutWord) = needles[n];
                var searchEnd = n > 0 && effectiveLimit is { } cap
                    ? (int)Math.Min((long)to, (long)spans[0].Start + cap)
                    : to;
                var bestIndex = -1;
                var bestVariant = variants[0];
                if (searchEnd > position)
                {
                    foreach (var variant in variants)
                    {
                        var candidateIndex = source.IndexOfWhole(variant, position, searchEnd, cutWord);
                        if (candidateIndex >= 0 && (bestIndex < 0 || candidateIndex < bestIndex))
                        {
                            bestIndex = candidateIndex;
                            bestVariant = variant;
                        }
                    }
                }

                if (bestIndex < 0)
                {
                    if (n > 0 && searchEnd < to)
                    {
                        boundedMiss = true;
                        break;
                    }

                    return null;
                }

                spans.Add(new Span(bestIndex, bestVariant.Length));
                position = bestIndex + bestVariant.Length;
            }

            if (!boundedMiss && (effectiveLimit is not { } capCheck || spans.Count == 1
                || (long)spans[^1].Start + spans[^1].Length - spans[0].Start <= capCheck))
            {
                return spans;
            }

            start = spans[0].Start + 1;
        }

        return null;
    }

    /// <summary>
    /// Lower case, unified typography (dashes, quotation marks, apostrophes, soft hyphen), Markdown markers (|, *, #, •) as
    /// a space, collapsed white space, and hyphenated words joined („zabezpie- czenia”, „zabezpie-czenia” → „zabezpieczenia”; the
    /// same rule applies on both sides, so „biało-czerwony” matches too). Map: position in the result → position in the original.
    /// </summary>
    private static (string Text, int[] Map) Normalize(string text, bool joinHyphens = true)
    {
        var builder = new StringBuilder(text.Length);
        var map = new List<int>(text.Length);
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            var first = i;
            var letter = text[i];
            while (i + 1 < text.Length && ComposedLetters.TryJoin(letter, text[i + 1], out var joined))
            {
                letter = joined;   // a letter and its accent as two characters; the position is that of the letter
                i++;
            }

            var c = char.ToLowerInvariant(letter);
            if (c is '\u2010' or '\u2011')
            {
                c = '-';   // typographic hyphen = hyphen; the en dash and em dash below also give "-", but they do not join words
            }

            if (c == '\u00AD')
            {
                continue;
            }

            if (char.IsWhiteSpace(c) || c is '|' or '*' or '#' or '\u2022')
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                map.Add(first - 1);
                pendingSpace = false;
            }

            builder.Append(c switch
            {
                '\u2012' or '\u2013' or '\u2014' or '\u2212' => '-',
                '\u201E' or '\u201D' or '\u201C' or '\u00AB' or '\u00BB' => '"',
                '\u2018' or '\u2019' or '\u201A' => '\'',
                _ => c,
            });
            map.Add(first);
        }

        // Hyphenated word: a letter, a hyphen (a regular one, not an en or em dash: „umowa— zlecenie”, „Kraków–Warszawa” are two
        // words), an optional space, a letter. The hyphen (and space) is dropped on both sides of the comparison („zabezpie- czenia”,
        // „zabezpie-czenia” → „zabezpieczenia”; „biało-czerwony” matches too). FindQuote also tries the quote without this rule.
        for (var i = joinHyphens ? builder.Length - 2 : 0; i >= 1; i--)
        {
            if (builder[i] != '-' || text[map[i]] is not ('-' or '\u2010' or '\u2011') || !char.IsLower(builder[i - 1]))
            {
                continue;
            }

            if (char.IsLower(builder[i + 1]))
            {
                builder.Remove(i, 1);
                map.RemoveAt(i);
            }
            else if (builder[i + 1] == ' ' && i + 2 < builder.Length && char.IsLower(builder[i + 2]))
            {
                builder.Remove(i, 2);
                map.RemoveRange(i, 2);
            }
        }

        return (builder.ToString(), [.. map]);
    }

    /// <summary>
    /// Sentences of the answer (position, length); citations „[1]” after the period, and a line with nothing but citations, belong to the
    /// sentence before them (after a list: to its last item). A period after
    /// an abbreviation („art.”, „ust.”, „pkt”, „r.”, „np.”, an initial) does not end a sentence.
    /// </summary>
    private static List<Span> Sentences(string text)
    {
        var spans = new List<Span>();
        var start = 0;
        foreach (Match boundary in SentenceEnd().Matches(text))
        {
            // A certain boundary: a new line (list rows) or a citation after the period („w 2024 r. [1] Kara…”).
            var certain = boundary.Value.Contains('\n', StringComparison.Ordinal) || boundary.Groups["source"].Success;
            var window = text.Substring(Math.Max(0, boundary.Index - 12), Math.Min(12, boundary.Index));
            if (!certain && AbbreviationBefore().Match(window) is { Success: true } abbreviation
                && Abbreviations.Contains(abbreviation.Groups[1].Value.ToLowerInvariant())
                && !(abbreviation.Groups[1].Value is "r" or "szt" or "proc" or "opak" or "kpl" or "min" or "maks" && boundary.Index + boundary.Length < text.Length
                    && char.IsUpper(text[boundary.Index + boundary.Length])))
            {
                continue;
            }

            Add(boundary.Index + boundary.Length);
        }

        Add(text.Length);
        return spans;

        void Add(int end)
        {
            if (spans.Count > 0 && OnlyCitations().IsMatch(text.AsSpan(start, end - start)))
            {
                spans[^1] = new Span(spans[^1].Start, end - spans[^1].Start);
            }
            else
            {
                spans.Add(new Span(start, end - start));
            }

            start = end;
        }
    }

    private static readonly HashSet<string> Abbreviations = new(StringComparer.Ordinal)
    {
        "art", "ust", "pkt", "lit", "r", "nr", "tj", "np", "tzw", "godz", "ok", "dr", "mgr", "inż", "ul", "al", "m.in", "in", "św",
        "par", "poz", "str", "s", "zob", "por", "tys", "wg", "ww", "dot", "jw", "pt", "pn",
        "sp", "o.o", "z.o.o", "k", "j", "a", "b", "c", "d", "e", "f", "szt", "proc", "opak", "kpl", "min", "maks",
    };

    [GeneratedRegex(@"(?<![\p{L}.])([\p{L}.]{1,8})\.$")]
    private static partial Regex AbbreviationBefore();

    // Bold and a currency may stand between the word and the number: „około **45 000 zł**”, "about $45,000".
    [GeneratedRegex(@"(?:\b(?:ok|około|okolo|blisko|prawie|niemal|niespełna|ponad|powyżej|przeszło|rzędu|w\s+przybliżeniu|(?:mniej\s+)?więcej(?:\s+niż)?"
        + @"|about|around|approx|approximately|roughly|nearly|almost|over|more\s+than|circa)\.?|[~≈])[\s*_]*(?:" + CurrencyExpression + @")?[\s*_]*$", RegexOptions.IgnoreCase)]
    private static partial Regex ApproximationWord();

    // Scale of a whole table or summary, not of a single amount: „w tys. zł”, „dane w tysiącach”, „(tys. PLN)”, „[w tys.]”.
    [GeneratedRegex(@"(?:\b(?:dane\s+)?w\s+(?:tys\.|tysiącach)|[(\[]\s*(?:w\s+)?tys\.(?:\s*(?:zł|PLN|EUR|USD))?\s*[)\]])", RegexOptions.IgnoreCase)]
    private static partial Regex ThousandsScale();

    [GeneratedRegex(@"(?:\b(?:dane\s+)?w\s+(?:mln\b|milionach)|[(\[]\s*(?:w\s+)?mln(?:\s*(?:zł|PLN|EUR|USD))?\s*[)\]])", RegexOptions.IgnoreCase)]
    private static partial Regex MillionsScale();

    [GeneratedRegex(@"[\p{L}\d]+")]
    private static partial Regex Words();

    [GeneratedRegex(@"""[^""\n]{0,80}""\s*:\s*[-+]?\z")]
    private static partial Regex JsonNumberBefore();

    [GeneratedRegex(@"(\p{Ll})-(\p{Ll})")]
    private static partial Regex IntraWordHyphen();

    private static string Trim(string needle) => needle.Trim(' ', '.', ',', ';', ':');

    /// <summary>
    /// Quotes of the answer with their quotation marks: „…” (also closed with “ or "), “…”, «…», »…« and "…", of any length and across lines.
    /// A quote inside a quote belongs to the outer one. A short quote ("-") consumes its own pair too, otherwise the next one would shift;
    /// <see cref="MinQuoteLetters"/> rejects the ones that are too short afterwards.
    /// </summary>
    private static List<Span> QuotesIn(string text)
    {
        const char Low = '\u201E', English = '\u201C', High = '\u201D', Left = '\u00AB', Right = '\u00BB', Straight = '"';
        var open = new List<(char Kind, int Index)>();   // „ and “ share the kind Low
        var openCount = new Dictionary<char, int> { [Low] = 0, [Left] = 0, [Right] = 0, [Straight] = 0 };
        var pairs = new List<(int Start, int End, char Kind)>();
        var (lines, paragraphs) = Breaks(text);
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case Low:
                    Open(Low, i);
                    break;
                case English when Opens(i) || (openCount[Low] == 0 && BeforeContent(i)):
                    Open(Low, i);
                    break;
                case English or High:
                    Close(Low, i);
                    break;
                case Left when openCount[Right] > 0 && !Opens(i):
                    Close(Right, i);
                    break;
                case Left:
                    Open(Left, i);
                    break;
                case Right when openCount[Left] > 0:
                    Close(Left, i);
                    break;
                case Right when Opens(i):
                    Open(Right, i);
                    break;
                case Straight:
                    ReadStraight(i);
                    break;
            }
        }

        pairs.Sort((a, b) => a.Start.CompareTo(b.Start));

        // „Zgodnie z „Regulaminem” zapłaci: the second closing mark is missing, so the quote runs from the first opening mark to the closing mark in the same line.
        var next = 0;
        foreach (var (kind, index) in open.Where(o => o.Kind == Low).ToList())
        {
            while (next < pairs.Count && (pairs[next].Start < index || pairs[next].Kind != Low))
            {
                next++;
            }

            if (next < pairs.Count && !Crosses(lines, index, pairs[next].End))
            {
                pairs[next] = (index, pairs[next].End, kind);
            }
        }

        pairs.Sort((a, b) => a.Start.CompareTo(b.Start));
        var quotes = new List<Span>();
        var end = 0;
        foreach (var pair in pairs.Where(p => p.End - p.Start > 2))
        {
            if (pair.Start >= end)
            {
                quotes.Add(new Span(pair.Start, pair.End - pair.Start));
                end = pair.End;
            }
        }

        return quotes;

        // A straight mark does not say whether it opens. In the same line it always closes the previous straight mark; in a later line only when it
        // looks like a closing mark and the paragraph is the same, otherwise the previous mark was never closed. A mark that does not look like an
        // opening one also closes „ from the same paragraph („…") and skips an unclosed « on the way. One that is left after a digit or letter means
        // inches or seconds.
        void ReadStraight(int at)
        {
            if (open.Count > 0 && open[^1] is (Straight, var from))
            {
                if (!Crosses(lines, from, at)
                    || (!char.IsWhiteSpace(text[at - 1]) && (at + 1 == text.Length || !char.IsLetterOrDigit(text[at + 1])) && !Crosses(paragraphs, from, at)))
                {
                    Close(Straight, at);
                    return;
                }

                Truncate(open.Count - 1);
            }

            var opens = Opens(at);
            if (!opens && openCount[Low] + openCount[Straight] > 0)
            {
                var (kind, index) = open.FindLast(o => o.Kind is Low or Straight);
                if (kind == Low && IsInch(at))
                {
                    return;
                }

                if (!Crosses(kind == Low ? paragraphs : lines, index, at))
                {
                    Close(kind, at);
                    return;
                }

                Close(kind, null);   // unclosed in another paragraph, so it must not pull in the next quotes
            }

            if (opens || at == 0 || !char.IsLetterOrDigit(text[at - 1]))
            {
                Open(Straight, at);
            }
        }

        // A straight quote after a digit can mean inches if the actual closing quote follows on the same line.
        bool IsInch(int at)
        {
            var rest = text.AsSpan(at + 1, Math.Min(500, text.Length - at - 1));
            return char.IsDigit(text[at - 1]) && rest.IndexOfAny(High, English, Low) is var next and >= 0 && rest[next] != Low
                && (rest[next] != English || !Opens(at + 1 + next)) && rest[..next].IndexOf('\n') < 0;
        }

        void Open(char kind, int at)
        {
            open.Add((kind, at));
            openCount[kind]++;
        }

        // Closes the last open mark of this kind together with the unclosed ones inside; without an end position it only drops it.
        void Close(char kind, int? at)
        {
            if (openCount[kind] == 0)
            {
                return;
            }

            var index = open.FindLastIndex(o => o.Kind == kind);
            if (at is { } position)
            {
                pairs.Add((open[index].Index, position + 1, kind));
            }

            Truncate(index);
        }

        void Truncate(int count)
        {
            for (var i = open.Count - 1; i >= count; i--)
            {
                openCount[open[i].Kind]--;
                open.RemoveAt(i);
            }
        }

        // An opening mark stands after a space, a bracket or another quotation mark (Markdown „**” and „_” on the way do not count) and before content.
        bool Opens(int at)
        {
            var before = at - 1;
            while (before >= 0 && text[before] is '*' or '_')
            {
                before--;
            }

            return (before < 0 || char.IsWhiteSpace(text[before])
                    || text[before] is '(' or '[' or '{' or '/' or '|' or '-' or '>' or '\u2013' or '\u2014' or Low or English or Left)
                && BeforeContent(at);
        }

        bool BeforeContent(int at) =>
            at + 1 < text.Length && !char.IsWhiteSpace(text[at + 1])
            && (text[at + 1] is not ('.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}') || text.AsSpan(at + 1).StartsWith("..."));
    }

    /// <summary>
    /// Content of a quote with the Markdown blockquote markers („&gt;”, „&gt;&gt;”) at the starts of lines replaced by spaces; null when there is
    /// nothing to replace. At most as many „&gt;” characters disappear as the line has in which the quote starts (when a new line follows the
    /// quotation mark directly, as many as that next line has): further ones and those inside a line are content („wiek &gt; 18 lat”).
    /// </summary>
    private static string? WithoutBlockquoteMarkers(string answer, Span quote)
    {
        var quoted = answer.AsSpan(quote.Start + 1, quote.Length - 2);
        var firstEnd = quoted.IndexOf('\n');
        if (firstEnd < 0)
        {
            return null;   // before searching for the start of the line: there may be thousands of quotes in one line
        }

        // A blockquote may be inside a list item („- > „Wykonawca…”); further lines then have an indent instead of the list marker.
        var firstLine = answer.LastIndexOf('\n', quote.Start) + 1;
        var listMarker = ListMarkerBeforeBlockquote().Match(answer[firstLine..quote.Start]);
        var depth = Markers(answer, firstLine, quote.Start, int.MaxValue, null)
            + (listMarker.Success ? Markers(answer, firstLine + listMarker.Length, quote.Start, int.MaxValue, null) : 0);
        if (depth == 0 && quoted[..firstEnd].IsWhiteSpace())
        {
            depth = Markers(quoted, firstEnd + 1, quoted.Length, int.MaxValue, null);
        }

        if (depth == 0)
        {
            return null;
        }

        return BlankMarkers(quoted, firstEnd + 1, depth);
    }

    /// <summary>
    /// A quote given on its own (structured extraction) and copied together with the Markdown blockquote markers: the markers at the starts of
    /// lines replaced by spaces, in later lines at most as many as in the first one. Null when the first line has no marker, or has one before
    /// a digit, because „&gt; 18 lat” may be a comparison.
    /// </summary>
    private static string? WithoutBlockquoteMarkers(string quote)
    {
        var text = quote.AsSpan().TrimStart();
        var depth = Markers(text, 0, text.Length, int.MaxValue, null);
        return depth == 0 || text.TrimStart("> \t") is [var first, ..] && char.IsDigit(first) ? null : BlankMarkers(text, 0, depth);
    }

    /// <summary>Replaces at most <paramref name="depth"/> blockquote markers with spaces in every line, starting with the line at <paramref name="from"/>.</summary>
    private static string BlankMarkers(ReadOnlySpan<char> text, int from, int depth)
    {
        var chars = text.ToArray();
        for (var line = from; line >= 0;)
        {
            Markers(text, line, text.Length, depth, chars);
            var next = text[line..].IndexOf('\n');
            line = next < 0 ? -1 : line + next + 1;
        }

        return new string(chars);
    }

    private static int Markers(ReadOnlySpan<char> text, int from, int to, int limit, char[]? blank)
    {
        var count = 0;
        for (var i = from; i < to && count < limit && text[i] is '>' or ' ' or '\t'; i++)
        {
            if (text[i] == '>')
            {
                count++;
                blank?[i] = ' ';
            }
        }

        return count;
    }

    [GeneratedRegex(@"^[ \t>]*(?:[-*+]|[0-9]{1,9}[.)])[ \t]+(?=>)")]
    private static partial Regex ListMarkerBeforeBlockquote();

    /// <summary>Positions of line ends and of empty lines (end of a paragraph), computed once, because the scanner asks about them at every quotation mark.</summary>
    private static (List<int> Lines, List<int> Paragraphs) Breaks(string text)
    {
        var lines = new List<int>();
        var paragraphs = new List<int>();
        var blank = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines.Add(i);
                if (blank)
                {
                    paragraphs.Add(i);
                }

                blank = true;
            }
            else if (!char.IsWhiteSpace(text[i]))
            {
                blank = false;
            }
        }

        return (lines, paragraphs);
    }

    /// <summary>Whether one of the given (sorted) breaks lies between the positions.</summary>
    private static bool Crosses(List<int> breaks, int from, int to)
    {
        var index = breaks.BinarySearch(from);
        index = index < 0 ? ~index : index;
        return index < breaks.Count && breaks[index] < to;
    }

    /// <summary>
    /// Parts of a quote between ellipses. <c>CutWord</c>: the ellipsis stands right after a letter („zapłaci karę umo…”), so the last word
    /// of the part may be cut off.
    /// </summary>
    private static List<(string Text, bool CutWord)> SplitAtEllipsis(string quote)
    {
        var parts = new List<(string, bool)>();
        var from = 0;
        foreach (Match ellipsis in Ellipsis().Matches(quote))
        {
            parts.Add((quote[from..ellipsis.Index], ellipsis.Index > from && char.IsLetter(quote[ellipsis.Index - 1]) && !char.IsWhiteSpace(ellipsis.Value[0])));
            from = ellipsis.Index + ellipsis.Length;
        }

        parts.Add((quote[from..], false));
        return parts;
    }

    [GeneratedRegex(@"\s*(?:\[(?:…|\.\.\.)\]|\((?:…|\.\.\.)\)|…|\.\.\.)\s*")]
    private static partial Regex Ellipsis();

    // End of a number: a character other than a letter or digit, or a unit attached without a space („100kW”, „5kWp”, „1,5MWp”, „20m²”, „230V”).
    // Sources and answers write „100 kW” in one place and „100kW” in another, while a number glued to arbitrary letters („12a”, „A4”, „FV11”) is
    // still not a number. This applies to integers: after a decimal part or a thousands group, any letter is a unit (GluedUnit). The list of
    // units is closed and case-sensitive: no single lowercase letters that may denote a point („art. 12a”).
    // English notation „12,500.00” and „1,234,567” comes before the general „\d+(?:[.,]\d+)?”, which read „12,500” and lost „.00”.
    private const string NumberStart = @"(?<![\p{L}\d.,])";
    private const string DottedNumber = @"(?<dotted>(?<part>\d{1,4})(?:\.(?<part>\d{1,4})){2,})(?!\d|,\d)";
    private const string DecimalNumber =
        @"(?<number>\d{1,3}(?:[ \u00A0\u202F]\d{3})+(?:[,.]\d+)?|\d{1,3}(?:\.\d{3})+,\d+|\d{1,3}(?:,\d{3})+\.\d+|\d{1,3}(?:,\d{3}){2,}(?!\d|\.\d)|\d+(?:[.,]\d+)?)";

    // Multiplier as an abbreviation or an inflected word: „15 tysięcy” and „15 milionów” are different amounts. A single letter only with a
    // currency („$3.4M”, „100k PLN”), because „art. 12k” is a point. Polish „bilion” is a thousand times English „billion”.
    private const string ScaleWord =
        @"(?:(?<=[€$£]\d[\d.,]*)[kKmMbB]n?|(?<=\d)[kKM](?=\s?(?i:zł|pln|eur|usd|gbp|chf)(?!\p{L}))|(?i:tys\.?|tyś\.?|mln|mld|thousands?|millions?|billions?|trillions?|bn|tysi(?:ąc(?:a|e|em|u|owi|ami|ach|om)?|ęcy)|milion(?:a|y|ów|em|ie|owi|ami|ach|om)?|miliard(?:a|y|ów|em|zie|owi|ami|ach|om)?))";

    // After a decimal part or a thousands group, an attached letter is a unit outside the list („12,5t”, „12 500t”), not the letter of a point („art. 12a”).
    // A scale abbreviation stays a multiplier also before an attached unit („12,5mlnCHF”, „12,5tys.t”); it is not a unit of the number 12,5.
    private const string GluedUnit = @"(?:(?<=[.,]\d+|" + NumberStart + @"\d{1,3}(?:[ \u00A0\u202F]\d{3})+)(?=\p{L})(?!" + ScaleWord + @")|(?<=\d\s?(?i:tys\.?|tyś\.?|mln|mld))(?=\p{L}))";

    // Atomic group: a number does not backtrack to its own part („12,5t” is not „12”). A scale may have an attached unit („12,5mlnCHF”,
    // „12,5mlnzł”), but „150 TYSKICH” is not one hundred and fifty thousand.
    [GeneratedRegex(NumberStart + "(?:" + DottedNumber + "|(?>" + DecimalNumber + @"(?!\d))"
        + @"(?:\s?(?<unit>" + ScaleWord + @")(?:(?<=\.)|(?!\p{L})|(?=(?i:zł|pln|eur|usd|chf|gbp)(?!\p{L}))|(?<=\p{Ll})(?=\p{Lu})))?(?<percent>\s?%)?)"
        + @"(?:(?![\p{L}\d])|" + GluedUnit + @"|(?=(?:k[Ww][hp]?|M[Ww][hpe]?|G[Ww][hp]?|TWh|W[hp]?|kVAr|kVA|MVAr|MVA|kV|mV|V|mAh|Ah|kA|mA|A|[kMG]Hz|Hz|km[²2]?|cm[²³23]?|mm[²³23]?|m[²³23]|kg|mg|ml|zł|PLN|EUR|USD|szt|[KMGT]i?B|[kMG]bps|min|mies|godz|pcs|px|dpi|rpm|ft|lbs?)(?![\p{L}\d])))")]
    private static partial Regex NumberPattern();

    internal const string CurrencyExpression = @"(?:(?i:zł(?:oty|otego|ote|otych)?|pln|eur|usd|gbp|chf|czk|cad|nok|sek)|[€$£])";

    // The confidentiality filter interprets the currency and verbal multipliers in the context of the amount.
    [GeneratedRegex(@"(?<![\p{L}\p{M}\d.,])(?:(?<currency>" + CurrencyExpression
        + @")[ \u00A0\u202F]*(?:(?<currencySign>[-\u2010-\u2014\u2212])[ \u00A0\u202F]*)?)?(?:" + DottedNumber + "|" + DecimalNumber
        + @")(?<percent>[ \u00A0\u202F]*%)?(?![.,]?\d)",
        RegexOptions.CultureInvariant)]
    private static partial Regex AmountPattern();

    [GeneratedRegex(@"^\d{1,3}(?:\.\d{3})+(?:,\d+)?$")]
    private static partial Regex DotThousands();

    [GeneratedRegex(@"^\d{1,3}\.\d{3}$")]
    private static partial Regex SingleDotGroup();

    [GeneratedRegex(@"^\d{1,3},\d{3}$")]
    private static partial Regex SingleCommaGroup();

    // Unambiguous English notation: a thousands comma and a decimal dot, or at least two groups after commas.
    [GeneratedRegex(@"^\d{1,3}(?:(?:,\d{3})+\.\d+|(?:,\d{3}){2,})$")]
    private static partial Regex EnglishThousands();

    [GeneratedRegex(@"[ \u00A0\u202F]+")]
    private static partial Regex Spaces();

    // Citations after the punctuation stay with their sentence, also several („[1] [2]”) and at the end of the text; the atomic group keeps them together.
    [GeneratedRegex(@"(?<=[.!?])(?:(?>\s*" + CitationReferences.Expression + @"(?:[^\S\n]*" + CitationReferences.Expression + @")*)\s+(?=\S)|(?!\s*"
        + CitationReferences.Expression + @")\s+(?=\S))|\n+")]
    private static partial Regex SentenceEnd();

    // Also an empty line, so that it does not separate the citations from their sentence.
    [GeneratedRegex(@"\A(?>\s*)(?>(?:[-*+•>]\s+)?)(?>(?:[\s,;*_(]*" + CitationReferences.Expression + @")*)[\s.,;*_)]*\z")]
    private static partial Regex OnlyCitations();

    // Numeric date: day, month, four-digit year with the same separator („24.11.2026”, „24-11-2026”, „24/11/2026”).
    // No digit, dot or comma before it; a hyphen and a slash are allowed so that the second date of the range „01.11.2026-30.11.2026” is a date too.
    [GeneratedRegex(@"(?<![\d.,])(?<d>\d{1,2})(?<s>[./-])(?<m>\d{1,2})\k<s>(?<y>\d{4})(?![\d])")]
    private static partial Regex NumericDate();

    // Year first: „2026-11-24”, „2026.11.24”, „2026/11/24”, also the second date of the range „2026-11-01/2026-11-30”.
    [GeneratedRegex(@"(?<![\d.,])(?<y>\d{4})(?<s>[-./])(?<m>\d{1,2})\k<s>(?<d>\d{1,2})(?![\d])")]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"(?<![\d.,])(?<d>\d{1,2})\s+(?<m>stycznia|lutego|marca|kwietnia|maja|czerwca|lipca|sierpnia|września|października|listopada|grudnia)\b(?:\s+(?<y>\d{4})(?![\d]))?", RegexOptions.IgnoreCase)]
    private static partial Regex WordDate();

    // „November 24, 2026”, „Nov. 24”, „24 November 2026”, „November 12–21, 2026”. With a capital letter, because „may” is also a verb.
    private const string EnglishMonth = "(?<m>Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|June?|July?|Aug(?:ust)?|Sept?(?:ember)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)";

    [GeneratedRegex(@"(?<!\p{L})(?:(?<sure>(?<=(?<!\p{L})[Oo]n[ \u00A0]))|)" + EnglishMonth + @"\.?[ \u00A0](?<d>\d{1,2})(?<sure>st|nd|rd|th)?(?:[ \u00A0]?(?:[-\u2010-\u2014]|to)[ \u00A0]?(?<d2>\d{1,2})(?:st|nd|rd|th)?(?!\d|[.:]\d))?"
        + @"(?:,?[ \u00A0](?<y>\d{4})(?!\d)|(?![\p{L}\d]|[.,:]\d|[ \u00A0]?%))"
        + @"|(?<![\d.,])(?<d>\d{1,2})(?:st|nd|rd|th)?[ \u00A0](?:of[ \u00A0])?" + EnglishMonth + @"(?!\p{L})\.?(?:,?[ \u00A0](?<y>\d{4})(?!\d))?")]
    private static partial Regex EnglishDate();

    [GeneratedRegex(@"(?:(?<sure>(?<!\p{L})(?i:od(?:[ \u00A0]dnia)?|from|dniach)[ \u00A0])|(?<![\d.,]))(?<d>[0-9]{1,2})(?:\.(?<m>[0-9]{1,2})\.?)?(?:st|nd|rd|th)?"
        + @"[ \u00A0]?(?:[-\u2010-\u2014]|do|to)[ \u00A0]?\z")]
    private static partial Regex FirstDayOfRange();

    // Without the zone offset after the seconds (in „10:30:00+01:00” the „01:00” is not a time). A colon after the time may be ordinary punctuation („06:30: -17,5 °C”).
    [GeneratedRegex(@"(?<![\d:.,])(?<!:\d\d:\d\d[+-])(?<h>\d{1,2})(?::(?<m>\d{2})(?::(?<s>\d{2}))?(?!\d|:[\p{L}\d:])(?:\s?(?<half>[aApP])\.?[mM](?![\p{L}\d]))?|\s?(?<half>[aApP])\.?[mM](?![\p{L}\d]))")]
    private static partial Regex TimePattern();

    // Unit or currency right after a number: „2026 zł” is an amount, not a year. In „2026 $500” the symbol belongs to the next number.
    [GeneratedRegex(@"^\s*(?![€$£]\d)(?:" + CurrencyExpression + @"|szt|tys|mln|mld|%|[kmg][wv][hp]?|kva|kg|m[²2]|km)(?![\p{L}])", RegexOptions.IgnoreCase)]
    private static partial Regex UnitAfter();

    // Currency in front of a number: „£2000”, „EUR 2000”. In „500 EUR 2026” it is the unit of the number before it.
    [GeneratedRegex(@"(?:[€$£][-\u2212]?|(?<!\d[ \u00A0\u202F]*(?:" + ScaleWord + @"[ \u00A0\u202F]*)?)(?<!\p{L})" + SignedCurrency + @"[ \u00A0\u202F]*)\z")]
    private static partial Regex CurrencyBefore();

    // „kredyt w CHF 2008 r.”
    [GeneratedRegex(@"^[ \u00A0\u202F]*r(?:\.|ok(?:u|iem)?(?!\p{L}))")]
    private static partial Regex YearWordAfter();

    // Page markers injected by a model into a quote that crosses a page boundary:
    // explicit HTML comments / square brackets (also inline) and standalone footer/header lines with a page number.
    // Full words („strona”, „page”) require a space before the digit. The Polish „p. 14” (a point or item) is not removed;
    // „p.” is accepted only with an explicit „of” or „/” (such as „p. 14 of 25”). ASCII digits only.
    [GeneratedRegex(
        @"<!--\s*(?:(?:strona|page)\s+|str\.\s*)[0-9]{1,5}(?:\s*(?:z|of|/)\s*[0-9]{1,5})?\s*-->|\[\s*(?:(?:strona|page)\s+|str\.\s*)[0-9]{1,5}(?:\s*(?:z|of|/)\s*[0-9]{1,5})?\s*\]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex BracketOrCommentPageMarker();

    [GeneratedRegex(
        @"^(?:(?:strona|page)\s+[0-9]{1,5}(?:\s*(?:z|of|/)\s*[0-9]{1,5})?|(?:str\.|s\.)\s*[0-9]{1,5}(?:\s*(?:z|of|/)\s*[0-9]{1,5})?|p\.\s*[0-9]{1,5}\s*(?:of|/)\s*[0-9]{1,5}|[-–—]\s*[0-9]{1,5}\s*[-–—])$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 500)]
    private static partial Regex StandalonePageFooterLine();

    private static List<Span>? FindQuoteWithStatedPage(string quote, SourceText source, int? statedPage, bool skipLetterless, int? maxSpan)
    {
        List<Span>? found = null;
        if (statedPage is { } stated && source.PageRange(stated, withNext: true) is { } range)
        {
            found = FindQuote(quote, source, range.Start, range.End, skipLetterless, maxSpan);
        }

        return found ?? FindQuote(quote, source, 0, source.Normalized.Length, skipLetterless, maxSpan);
    }

    /// <summary>
    /// Removes from a quote only explicit page markers (<c>&lt;!-- strona N --&gt;</c>, <c>[strona N]</c>, <c>[page N]</c>) and
    /// standalone footer lines with page numbers (<c>str. 14</c>, <c>Strona 14 z 25</c>, <c>s. 14</c>, <c>- 14 -</c>).
    /// Used only as a fallback after an exact match of the quote has failed; it never cuts prose in the middle of a line.
    /// </summary>
    private static bool TryStripInjectedPageMarkers(string quote, out string cleaned) =>
        TryStripInjectedPageMarkers(quote, out cleaned, out _, null);

    private static bool TryStripInjectedPageMarkers(string quote, out string cleaned, out bool strippedAll, List<Span>? removedSpans)
    {
        cleaned = "";
        strippedAll = false;
        removedSpans?.Clear();
        if (string.IsNullOrEmpty(quote))
        {
            return false;
        }

        var hasAsciiDigit = false;
        for (var i = 0; i < quote.Length; i++)
        {
            if (char.IsAsciiDigit(quote[i]))
            {
                hasAsciiDigit = true;
                break;
            }
        }

        if (!hasAsciiDigit)
        {
            return false;
        }

        try
        {
            var removed = new List<Span>();
            foreach (var m in BracketOrCommentPageMarker().MatchesWithRetry(quote))
            {
                removed.Add(new Span(m.Index, m.Length));
            }

            // Split into lines, handling CRLF, LF and a lone CR while keeping the exact UTF-16 indexes in quote.
            var lines = new List<(int Start, int End)>();
            var lineStart = 0;
            for (var i = 0; i < quote.Length; i++)
            {
                if (quote[i] == '\r')
                {
                    lines.Add((lineStart, i));
                    if (i + 1 < quote.Length && quote[i + 1] == '\n')
                    {
                        i++;
                    }

                    lineStart = i + 1;
                }
                else if (quote[i] == '\n')
                {
                    lines.Add((lineStart, i));
                    lineStart = i + 1;
                }
            }

            lines.Add((lineStart, quote.Length));

            var bracketCount = removed.Count;
            foreach (var (start, end) in lines)
            {
                if (end <= start)
                {
                    continue;
                }

                var remaining = BuildLineWithoutSpans(quote, start, end, removed, bracketCount).Trim();
                if (remaining.Length is > 0 and <= 48 && StandalonePageFooterLine().MatchWithRetry(remaining).Success)
                {
                    removed.Add(new Span(start, end - start));
                }
            }

            if (removed.Count == 0)
            {
                return false;
            }

            removed.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Length.CompareTo(b.Length));
            var merged = new List<Span>(removed.Count);
            foreach (var span in removed)
            {
                if (merged.Count == 0)
                {
                    merged.Add(span);
                    continue;
                }

                var last = merged[^1];
                var lastEnd = last.Start + last.Length;
                if (span.Start <= lastEnd)
                {
                    var newEnd = Math.Max(lastEnd, span.Start + span.Length);
                    merged[^1] = new Span(last.Start, newEnd - last.Start);
                }
                else
                {
                    merged.Add(span);
                }
            }

            if (removedSpans is not null)
            {
                removedSpans.AddRange(merged);
            }

            var keptLines = new List<string>(lines.Count);
            foreach (var (start, end) in lines)
            {
                var lineText = BuildLineWithoutSpans(quote, start, end, merged, merged.Count);
                if (!string.IsNullOrWhiteSpace(lineText))
                {
                    keptLines.Add(lineText);
                }
            }

            var candidate = string.Join('\n', keptLines).Trim();
            if (candidate.Length == 0)
            {
                strippedAll = true;
                return false;
            }

            cleaned = candidate;
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            cleaned = "";
            strippedAll = false;
            removedSpans?.Clear();
            return false;
        }
    }

    private static string BuildLineWithoutSpans(string source, int lineStart, int lineEnd, List<Span> spans, int spanCount)
    {
        if (spanCount == 0)
        {
            return source.Substring(lineStart, lineEnd - lineStart);
        }

        StringBuilder? sb = null;
        var cursor = lineStart;
        for (var i = 0; i < spanCount; i++)
        {
            var span = spans[i];
            var spanEnd = span.Start + span.Length;
            if (spanEnd <= lineStart || span.Start >= lineEnd)
            {
                continue;
            }

            var cutStart = Math.Max(lineStart, span.Start);
            var cutEnd = Math.Min(lineEnd, spanEnd);
            sb ??= new StringBuilder(lineEnd - lineStart);
            if (cutStart > cursor)
            {
                sb.Append(source, cursor, cutStart - cursor);
            }

            // An inline marker between two fragments of a line is replaced with a space so that adjacent words are not glued together.
            if (sb.Length > 0 && cutEnd < lineEnd)
            {
                sb.Append(' ');
            }

            cursor = Math.Max(cursor, cutEnd);
        }

        if (sb is null)
        {
            return source.Substring(lineStart, lineEnd - lineStart);
        }

        if (cursor < lineEnd)
        {
            sb.Append(source, cursor, lineEnd - cursor);
        }

        return sb.ToString();
    }
}

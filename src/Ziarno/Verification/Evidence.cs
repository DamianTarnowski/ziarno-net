using System.Globalization;

namespace Ziarno.Verification;

/// <summary>
/// A page (PDF) or part (sheet, slide, section) of a source document with the number used by the application and the model.
/// The result of a reader that splits a document into pages converts to a list of pages in one line:
/// <c>[.. result.PageTexts.Select(p =&gt; (p.Number, p.Text))]</c> (implicit conversion from a number–text pair).
/// </summary>
/// <param name="Number">Number of the page or part (the one the model gives in the extraction).</param>
/// <param name="Text">Text of the page.</param>
public sealed record SourcePage(int Number, string Text)
{
    /// <summary>
    /// A page from a (number, text) pair, so that the result of a paged reader feeds the verifier in one line:
    /// <c>SourcePage[] pages = [.. result.PageTexts.Select(p =&gt; (p.Number, p.Text))];</c>
    /// </summary>
    public static implicit operator SourcePage((int Number, string Text) page) => new(page.Number, page.Text);
}

/// <summary>An extracted value that should be in the document: a number (amount, percentage, quantity) or a date.</summary>
/// <param name="Field">Extraction field (for messages, for example "deposit.amount").</param>
/// <param name="Number">Number, compared by value („10 000,00 zł” = 10000). A negative number is also confirmed without a minus
/// sign (−1230 by „strata 1 230,00”). A positive number is not confirmed by an amount that the document gives as negative („-1 230,00”, „−1 230,00”,
/// „1 230,00-”, „(1 230,00)”), unless the field is named after a loss, a discount, a refund or a cost („rabat”, „totalDiscount”).</param>
/// <param name="Date">Date, compared with the dates in the document in any notation („24.11.2026”, „2026-11-24”, „24 listopada 2026 r.”).</param>
public sealed record EvidenceValue(string Field, decimal? Number = null, DateOnly? Date = null)
{
    /// <summary>Value for a message (a number in Polish notation with a decimal comma, or a date as YYYY-MM-DD).</summary>
    public string Display => Date is { } date
        ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : Number?.ToString("0.############", CultureInfo.InvariantCulture).Replace('.', ',') ?? "";
}

/// <summary>Where an extracted value stands in the document.</summary>
public enum EvidenceLocation
{
    /// <summary>Not checked, for example a stored check without this field. Never returned by a check.</summary>
    Unknown = 0,

    /// <summary>In the document fragment matched to the quote (not in the quote text given by the model).</summary>
    InQuote = 1,

    /// <summary>On the page (or pages) of the quote, but outside the matched fragment.</summary>
    OnQuotePage = 2,

    /// <summary>Elsewhere in the document (or the quote was not found but the value is in the document).</summary>
    InSource = 3,

    /// <summary>Nowhere in the document.</summary>
    Missing = 4,
}

/// <summary>How far from the quote an extracted value may stand and still count as confirmed (<see cref="Extraction.ExtractionChecks.Evidence"/>).</summary>
public enum EvidenceScope
{
    /// <summary>The value must stand in the quoted fragment of the document (for example the price in the quoted offer line, not in a catalog next to it).</summary>
    Quote,

    /// <summary>The page of the quote is enough.</summary>
    QuotePage,

    /// <summary>Any place in the document is enough (as in <see cref="AnswerVerifier.Verify(string, IReadOnlyList{string}, AnswerVerifierOptions?)"/>).</summary>
    Document,
}

/// <summary>Result of searching for a quote in a paged document.</summary>
/// <param name="Found">The quote is in the document (after normalizing letter case, quotation marks, dashes, hyphenated line breaks and Markdown markers; parts between „…” in order).</param>
/// <param name="Page">Page on which the quote starts; null when not found.</param>
/// <param name="LastPage">Page on which the quote ends (a quote that crosses a page boundary).</param>
/// <param name="StatedPage">Page given by the model (null when it gave none).</param>
public sealed record QuoteCheck(bool Found, int? Page, int? LastPage, int? StatedPage)
{
    /// <summary>
    /// The quote stands on the page given by the model, also when it only continues or ends there. <see cref="AnswerVerifier"/> decides by the
    /// place of the pages in the document, so gaps and any order of page numbers are allowed.
    /// </summary>
    public bool OnStatedPage
    {
        // A record created without this value (older code, deserialization) derives it from the page numbers.
        get => _onStatedPage ?? (Found && StatedPage is { } stated && Page <= stated && stated <= (LastPage ?? Page));
        init => _onStatedPage = value;
    }

    private readonly bool? _onStatedPage;

    /// <summary>
    /// How the document covers the quote: <see cref="QuoteCoverage.Whole"/> means the whole quote (<see cref="Found"/>); with
    /// <see cref="EvidenceOptions.QuoteParts"/> also <see cref="QuoteCoverage.AllParts"/> and <see cref="QuoteCoverage.SomeParts"/>
    /// (then <see cref="Found"/> = false, and the places of the parts are in <see cref="Parts"/>).
    /// </summary>
    public QuoteCoverage Coverage
    {
        // A record created without this value (older code, deserialization) derives it from Found.
        get => _coverage ?? (Found ? QuoteCoverage.Whole : QuoteCoverage.None);
        init => _coverage = value;
    }

    private readonly QuoteCoverage? _coverage;

    /// <summary>
    /// Parts of the quote separated by ellipses and checked separately (only with <see cref="EvidenceOptions.QuoteParts"/>, when the whole
    /// quote is not in one place in the document). An empty list means that the mode is off or the quote was found as a whole.
    /// </summary>
    public IReadOnlyList<QuotePartCheck> Parts { get; init; } = [];

    /// <summary>The result in one sentence (for a log, issue notes or a user interface): the coverage, the pages and the parts without support.</summary>
    public string Describe() => Coverage switch
    {
        QuoteCoverage.Whole => Page is null ? (ZiarnoTexts.Polish ? "cały cytat w źródle" : "the whole quote is in the source")
            : Page == LastPage || LastPage is null ? (ZiarnoTexts.Polish
                ? $"cały cytat w źródle, strona {Page}"
                : $"the whole quote is in the source, page {Page}") : (ZiarnoTexts.Polish
                ? $"cały cytat w źródle, strony {Page}–{LastPage}"
                : $"the whole quote is in the source, pages {Page}–{LastPage}"),
        QuoteCoverage.AllParts => (ZiarnoTexts.Polish
            ? $"częściowy: wszystkie części w źródle, {Pages(Parts.Where(p => p.Found))}"
            : $"partial: all parts are in the source, {Pages(Parts.Where(p => p.Found))}"),
        QuoteCoverage.SomeParts => (ZiarnoTexts.Polish
            ? $"częściowy: {Parts.Count(p => p.Found)} z {Parts.Count} części w źródle ({Pages(Parts.Where(p => p.Found))}), "
            : $"partial: {Parts.Count(p => p.Found)} of {Parts.Count} parts are in the source ({Pages(Parts.Where(p => p.Found))}), ")
            + (ZiarnoTexts.Polish
                ? $"bez pokrycia: {string.Join(", ", Parts.Where(p => !p.Found).Select(p => p.TooShort ? $"„{p.Text}” (za krótka)" : $"„{p.Text}”"))}"
                : $"not supported: {string.Join(", ", Parts.Where(p => !p.Found).Select(p => p.TooShort ? $"'{p.Text}' (too short)" : $"'{p.Text}'"))}"),
        _ => (ZiarnoTexts.Polish ? "cytatu nie ma w źródle" : "the quote is not in the source"),
    };

    private static string Pages(IEnumerable<QuotePartCheck> parts)
    {
        // Start and end page of each part, without a range between them: page numbers do not have to be consecutive.
        var pages = parts.SelectMany(p => new[] { p.Page, p.LastPage }).OfType<int>().Distinct().Order().ToList();
        return pages.Count switch
        {
            0 => (ZiarnoTexts.Polish ? "bez numerów stron" : "no page numbers"),
            1 => (ZiarnoTexts.Polish ? $"strona {pages[0]}" : $"page {pages[0]}"),
            _ => ZiarnoTexts.Polish
                ? $"strony {string.Join(", ", pages.Take(pages.Count - 1))} i {pages[^1]}"
                : $"pages {string.Join(", ", pages.Take(pages.Count - 1))} and {pages[^1]}",
        };
    }
}

/// <summary>How the document covers a quote.</summary>
public enum QuoteCoverage
{
    /// <summary>The quote is not in the document (nor, in parts mode, is any part that counts as evidence).</summary>
    None = 0,

    /// <summary>The whole quote stands in one place in the document (parts between „…” in order, close to each other).</summary>
    Whole = 1,

    /// <summary>Every part of the quote is in the document, but in different places (for example sentences from pages 24 and 25 spliced with „…”).</summary>
    AllParts = 2,

    /// <summary>Only some parts are in the document; the rest are made up, altered or too short to be accepted (<see cref="QuoteCheck.Parts"/>).</summary>
    SomeParts = 3,
}

/// <summary>One part of a quote (between ellipses) checked separately.</summary>
/// <param name="Text">Part of the quote as given by the model (without the ellipsis and surrounding spaces).</param>
/// <param name="Found">The part is in the document and is long enough to count as evidence.</param>
/// <param name="Page">Page on which the part starts; null when not found or too short.</param>
/// <param name="LastPage">Page on which the part ends.</param>
/// <param name="TooShort">
/// The part has fewer than <see cref="EvidenceOptions.MinPartWords"/> words, so it is not searched for and does not support the quote. This
/// protects against a made-up quote cut by ellipses into single words that appear somewhere in any long document.
/// </param>
public sealed record QuotePartCheck(string Text, bool Found, int? Page, int? LastPage, bool TooShort = false);

/// <summary>Settings of <see cref="AnswerVerifier.VerifyEvidence(string?, IEnumerable{EvidenceValue}, IReadOnlyList{SourcePage}, int?, EvidenceOptions?)"/>.</summary>
public sealed record EvidenceOptions
{
    /// <summary>
    /// Splits a quote that is not in one place in the document at its ellipses (<c>…</c>, <c>...</c>, <c>[…]</c>,
    /// <c>[...]</c>, <c>(…)</c>, <c>(...)</c>) and searches for each part separately in the whole document. The result is in
    /// <see cref="QuoteCheck.Coverage"/> and <see cref="QuoteCheck.Parts"/>. <see cref="QuoteCheck.Found"/> and <see cref="EvidenceCheck.Verified"/>
    /// still mean "the whole quote in one place". With <see cref="QuoteCoverage.AllParts"/> the extracted values are searched for in the found
    /// parts (InQuote) and on their pages (OnQuotePage). Off by default.
    /// </summary>
    public bool QuoteParts { get; init; }

    /// <summary>
    /// Minimum number of words of at least two letters (numbers and single letters such as „w” or „i” do not count) that a part needs to count
    /// as evidence (4 by default, at least 2).
    /// A shorter part is <see cref="QuotePartCheck.TooShort"/>: it does not support the quote and rules out <see cref="QuoteCoverage.AllParts"/>.
    /// </summary>
    public int MinPartWords { get; init; } = 4;
}

/// <summary>Result of checking one value.</summary>
/// <param name="Value">The extracted value.</param>
/// <param name="Location">Where it stands in the document.</param>
/// <param name="Page">Page on which it was found (closest to the quote); null when not found.</param>
public sealed record EvidenceValueCheck(EvidenceValue Value, EvidenceLocation Location, int? Page)
{
    /// <summary>The value is <see cref="EvidenceLocation.Missing"/> because the document gives this amount only with a minus sign.</summary>
    public bool OnlyNegative { get; init; }
}

/// <summary>Result of <see cref="AnswerVerifier.VerifyEvidence(string?, IEnumerable{EvidenceValue}, IReadOnlyList{SourcePage}, int?, EvidenceOptions?)"/>: the quote and the extracted values against the document.</summary>
public sealed record EvidenceCheck(QuoteCheck Quote, IReadOnlyList<EvidenceValueCheck> Values)
{
    /// <summary>The quote is in the document and every value is in the quoted fragment.</summary>
    public bool Verified => Quote.Found && Values.All(v => v.Location == EvidenceLocation.InQuote);

    /// <summary>Whether the value stands in a place allowed by <paramref name="scope"/>.</summary>
    public static bool Within(EvidenceLocation location, EvidenceScope scope) => scope switch
    {
        EvidenceScope.Quote => location == EvidenceLocation.InQuote,
        EvidenceScope.QuotePage => location is EvidenceLocation.InQuote or EvidenceLocation.OnQuotePage,
        _ => location is not (EvidenceLocation.Missing or EvidenceLocation.Unknown),
    };
}

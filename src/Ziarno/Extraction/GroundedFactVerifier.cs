using System.Diagnostics.CodeAnalysis;
using Ziarno.Verification;

namespace Ziarno.Extraction;

/// <summary>A finding from an extraction, attributed by the model to one document, page and quote.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public sealed record GroundedFactClaim(string SubjectId, string DocumentId, int Page, string Quote, EvidenceValue Value);

/// <summary>Confirms a value and its meaning in the visible content of one document.</summary>
[Experimental(ZiarnoDiagnostics.ProviderKit)]
public static class GroundedFactVerifier
{
    /// <summary>
    /// Checks the identifiers against the application's registry, the literal quote on the stated page, and the value within that fragment.
    /// The meaning rule receives the verified quote. The application's implementation ties the label and unit to the field,
    /// for example to tell a gross amount in PLN from a net amount next to it.
    /// </summary>
    public static CrossCheckReport Verify(GroundedFactClaim claim, string subjectId, string documentId,
        IReadOnlyList<SourcePage> pages, Func<EvidenceValue, string, bool> matchesField)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(matchesField);

        if (claim.Value is not { } value || string.IsNullOrWhiteSpace(value.Field) || value is { Number: null, Date: null })
            return Issue(ZiarnoTexts.Polish ? "wartosc" : "value", "missing_value", (ZiarnoTexts.Polish
                ? "Brakuje pola i odpowiadającej mu liczby albo daty."
                : "The field and its number or date are missing."), missing: true);
        if (value is { Number: not null, Date: not null })
            return Issue(value.Field, "ambiguous_value", (ZiarnoTexts.Polish
                ? "Podaj jedną liczbę albo datę."
                : "Provide either one number or one date."));

        if (!string.Equals(claim.SubjectId, subjectId, StringComparison.Ordinal)
            || !string.Equals(claim.DocumentId, documentId, StringComparison.Ordinal))
            return Issue(value.Field, "wrong_source", (ZiarnoTexts.Polish
                ? "Dokument i podmiot muszą odpowiadać rejestrowi."
                : "The document and the subject must match the registry."));

        if (claim.Page < 1)
            return Issue(value.Field, "invalid_page", (ZiarnoTexts.Polish
                ? "Numer strony musi być dodatni."
                : "The page number must be positive."));

        SourcePage? page = null;
        foreach (var source in pages)
        {
            if (source?.Number != claim.Page) continue;
            if (page is not null)
                return Issue(value.Field, "ambiguous_page", (ZiarnoTexts.Polish
                    ? "Numer strony powtarza się w źródle."
                    : "The page number is repeated in the source."));
            page = source;
        }

        if (page is null || string.IsNullOrWhiteSpace(page.Text))
            return Issue(value.Field, "missing_page", (ZiarnoTexts.Polish
                ? "Wskazanej strony nie ma w źródle."
                : "The stated page is not in the source."), missing: true);
        if (string.IsNullOrWhiteSpace(claim.Quote))
            return Issue(value.Field, "missing_quote", (ZiarnoTexts.Polish
                ? "Ustalenie wymaga cytatu."
                : "A finding requires a quote."), missing: true);
        if (claim.Quote.Length > 800 || !HasUniqueWholeQuote(page.Text, claim.Quote))
            return Issue(value.Field, "quote_not_found", (ZiarnoTexts.Polish
                ? "Cytat wymaga jednego dokładnego położenia obejmującego pełne wartości."
                : "The quote must have exactly one exact location that covers complete values."));

        var evidence = AnswerVerifier.VerifyEvidence(claim.Quote, [value], [page], claim.Page);
        if (!evidence.Quote.OnStatedPage || evidence.Quote.Coverage != QuoteCoverage.Whole
            || evidence.Values is not [{ Location: EvidenceLocation.InQuote }])
            return Issue(value.Field, "value_not_in_quote", (ZiarnoTexts.Polish
                ? "Cytowany fragment nie potwierdza wartości."
                : "The quoted fragment does not confirm the value."));
        if (value.Number < 0 && !AnswerVerifier.StatesNegative(claim.Quote, value.Number.Value))
            return Issue(value.Field, "value_not_in_quote", (ZiarnoTexts.Polish
                ? "Cytowany fragment nie podaje wartości ze znakiem minus."
                : "The quoted fragment does not state the value with a minus sign."));

        return matchesField(value, claim.Quote)
            ? new(CrossCheckStatus.Pass, 1, [])
            : Issue(value.Field, "wrong_meaning", (ZiarnoTexts.Polish
                ? "Znaczenie lub jednostka cytatu nie zgadzają się z polem."
                : "The meaning or unit of the quote does not match the field."));
    }

    private static bool HasUniqueWholeQuote(string text, string quote)
    {
        var index = text.IndexOf(quote, StringComparison.Ordinal);
        if (index < 0 || text.IndexOf(quote, index + 1, StringComparison.Ordinal) >= 0)
            return false;
        if (index > 0 && char.IsLetterOrDigit(quote[0]) &&
            (char.IsLetterOrDigit(text[index - 1]) || (char.IsDigit(quote[0]) && text[index - 1] is '-' or '+' or '\u2212')))
            return false;
        var end = index + quote.Length;
        return end >= text.Length || !char.IsLetterOrDigit(quote[^1]) ||
            (!char.IsLetterOrDigit(text[end]) && !(char.IsDigit(quote[^1]) && text[end] is ',' or '.'
                && end + 1 < text.Length && char.IsDigit(text[end + 1])));
    }

    private static CrossCheckReport Issue(string field, string code, string message, bool missing = false) =>
        new(missing ? CrossCheckStatus.InsufficientData : CrossCheckStatus.Fail, 1, [new(code, field, message, MissingData: missing)]);
}

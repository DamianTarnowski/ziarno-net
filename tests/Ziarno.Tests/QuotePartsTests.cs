using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>
/// The quote parts mode in <see cref="AnswerVerifier.VerifyEvidence(string?, IEnumerable{EvidenceValue}, IReadOnlyList{SourcePage}, int?, EvidenceOptions?)"/>:
/// a quote joined with an ellipsis from two distant places of a document (pages 24 and 25) is told apart from an invented one. The texts
/// are synthetic and no model is used; the default behavior of the verifier does not change.
/// </summary>
public sealed class QuotePartsTests
{
    private const string Filler =
        "Zamawiający zastrzega sobie prawo do unieważnienia postępowania w przypadkach określonych w ustawie Prawo zamówień publicznych. ";

    private static readonly SourcePage[] Document =
    [
        (23, "Rozdział IX. Wadium. " + string.Concat(Enumerable.Repeat(Filler, 8))),
        (24, string.Concat(Enumerable.Repeat(Filler, 6)) + "Wykonawca jest zobowiązany wnieść wadium w wysokości 50 000,00 zł przed upływem terminu składania ofert. "
            + string.Concat(Enumerable.Repeat(Filler, 6))),
        (25, string.Concat(Enumerable.Repeat(Filler, 6)) + "Wadium wnosi się przelewem na rachunek bankowy zamawiającego wskazany w specyfikacji. "
            + string.Concat(Enumerable.Repeat(Filler, 6))),
    ];

    private static readonly EvidenceOptions Parts = new() { QuoteParts = true };

    private const string Glued =
        "Wykonawca jest zobowiązany wnieść wadium w wysokości 50 000,00 zł […] Wadium wnosi się przelewem na rachunek bankowy zamawiającego";

    [Fact]
    public void By_default_a_quote_joined_from_two_pages_is_not_supported()
    {
        var check = AnswerVerifier.VerifyEvidence(Glued, [new("kwota", 50000m)], Document, statedPage: 24);

        Assert.False(check.Quote.Found);
        Assert.Equal(QuoteCoverage.None, check.Quote.Coverage);
        Assert.Empty(check.Quote.Parts);
        Assert.Equal(EvidenceLocation.InSource, check.Values[0].Location);
    }

    [Theory]
    [InlineData("…")]
    [InlineData("...")]
    [InlineData("[…]")]
    [InlineData("[...]")]
    [InlineData("(…)")]
    [InlineData("(...)")]
    public void Joined_real_sentences_all_parts_found_with_pages(string separator)
    {
        var quote = Glued.Replace("[…]", separator, StringComparison.Ordinal);

        var check = AnswerVerifier.VerifyEvidence(quote, [new("kwota", 50000m)], Document, 24, Parts);

        Assert.False(check.Quote.Found);                 // the whole quote still does not stand in one place
        Assert.False(check.Verified);
        Assert.Equal(QuoteCoverage.AllParts, check.Quote.Coverage);
        Assert.Equal([(true, (int?)24), (true, 25)], check.Quote.Parts.Select(p => (p.Found, p.Page)));
        Assert.Equal("partial: all parts are in the source, pages 24 and 25", check.Quote.Describe());
        Assert.Equal((EvidenceLocation.InQuote, (int?)24), (check.Values[0].Location, check.Values[0].Page));
    }

    [Fact]
    public void One_real_part_and_one_invented_gives_only_some_parts()
    {
        var quote = "Wykonawca jest zobowiązany wnieść wadium w wysokości 50 000,00 zł … Wadium można wnieść także w formie gwarancji ubezpieczeniowej";

        var check = AnswerVerifier.VerifyEvidence(quote, [], Document, null, Parts);

        Assert.Equal(QuoteCoverage.SomeParts, check.Quote.Coverage);
        Assert.Equal([true, false], check.Quote.Parts.Select(p => p.Found));
        Assert.Equal(24, check.Quote.Parts[0].Page);
        Assert.Null(check.Quote.Parts[1].Page);
        Assert.StartsWith("partial: 1 of 2 parts are in the source (page 24), not supported: 'Wadium można", check.Quote.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void Invented_quote_with_no_part_found()
    {
        var check = AnswerVerifier.VerifyEvidence(
            "Zamawiający dopuszcza składanie ofert częściowych na każdą z pozycji … Termin związania ofertą wynosi dziewięćdziesiąt dni", [], Document, null, Parts);

        Assert.Equal(QuoteCoverage.None, check.Quote.Coverage);
        Assert.All(check.Quote.Parts, p => Assert.False(p.Found));
        Assert.Equal("the quote is not in the source", check.Quote.Describe());
    }

    /// <summary>
    /// Abuse: an invented sentence cut by ellipses into single words, each of which stands somewhere in the document. Parts shorter than
    /// 4 words are not evidence, so the result is no support rather than "partial". The same holds for a short part attached to a real
    /// sentence: it does not give "all parts".
    /// </summary>
    [Fact]
    public void Cutting_into_single_words_does_not_give_partial()
    {
        // Every word stands in the document, but not in this order: the whole quote does not match, and single words are not evidence.
        var sliced = AnswerVerifier.VerifyEvidence("zamawiającego … przelewem … wadium … Rozdział", [], Document, null, Parts);
        Assert.False(sliced.Quote.Found);
        Assert.Equal(QuoteCoverage.None, sliced.Quote.Coverage);
        Assert.Equal(4, sliced.Quote.Parts.Count);
        Assert.All(sliced.Quote.Parts, p => Assert.True(p.TooShort && !p.Found));

        var threeWords = AnswerVerifier.VerifyEvidence(
            "Wykonawca jest zobowiązany wnieść wadium w wysokości 50 000,00 zł … rachunek bankowy zamawiającego", [], Document, null, Parts);
        Assert.Equal(QuoteCoverage.SomeParts, threeWords.Quote.Coverage);
        Assert.True(threeWords.Quote.Parts[1].TooShort);
        Assert.Contains("(too short)", threeWords.Quote.Describe(), StringComparison.Ordinal);

        // The threshold is configurable (at least 2): with 3 words the same part already counts.
        var lower = AnswerVerifier.VerifyEvidence(
            "Wykonawca jest zobowiązany wnieść wadium w wysokości 50 000,00 zł … rachunek bankowy zamawiającego", [], Document, null,
            new EvidenceOptions { QuoteParts = true, MinPartWords = 3 });
        Assert.Equal(QuoteCoverage.AllParts, lower.Quote.Coverage);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AnswerVerifier.VerifyEvidence("a … b", [], Document, null, new EvidenceOptions { QuoteParts = true, MinPartWords = 1 }));
    }

    /// <summary>
    /// Selected pages with distant numbers (retrieved fragments): the description and the pages of a part are the start page and the end page,
    /// without a range between them; a <see cref="QuoteCheck"/> record created without <c>Coverage</c> derives it from <c>Found</c>; single
    /// letters („w”, „i”) do not count as words of a part.
    /// </summary>
    [Fact]
    public void Non_consecutive_pages_record_without_Coverage_and_single_letter_words()
    {
        SourcePage[] fragments = [(2, Document[1].Text), (10_000_000, Document[2].Text)];
        var check = AnswerVerifier.VerifyEvidence(Glued, [], fragments, null, Parts);
        Assert.Equal(QuoteCoverage.AllParts, check.Quote.Coverage);
        Assert.Equal("partial: all parts are in the source, pages 2 and 10000000", check.Quote.Describe());

        Assert.Equal(QuoteCoverage.Whole, new QuoteCheck(true, 3, 3, 3).Coverage);
        Assert.Equal(QuoteCoverage.None, new QuoteCheck(false, null, null, 3).Coverage);
        Assert.Equal("the whole quote is in the source", new QuoteCheck(true, null, null, null).Describe());

        // The same fragment repeated on both sides of the ellipsis is one place in the document, not two.
        var repeated = AnswerVerifier.VerifyEvidence(
            "przelewem na rachunek bankowy zamawiającego … Wadium wnosi się przelewem na rachunek bankowy", [], Document, null, Parts);
        Assert.Equal(QuoteCoverage.SomeParts, repeated.Quote.Coverage);

        var letters = AnswerVerifier.VerifyEvidence("w a i o … z u w i", [], Document, null, new EvidenceOptions { QuoteParts = true, MinPartWords = 2 });
        Assert.All(letters.Quote.Parts, p => Assert.True(p.TooShort));
    }

    [Fact]
    public void Whole_quote_in_one_place_stays_Whole_without_parts()
    {
        var check = AnswerVerifier.VerifyEvidence(
            "Wykonawca jest zobowiązany wnieść wadium w wysokości 50 000,00 zł", [new("kwota", 50000m)], Document, 24, Parts);

        Assert.True(check.Verified);
        Assert.Equal(QuoteCoverage.Whole, check.Quote.Coverage);
        Assert.Empty(check.Quote.Parts);
        Assert.Equal("the whole quote is in the source, page 24", check.Quote.Describe());
    }
}

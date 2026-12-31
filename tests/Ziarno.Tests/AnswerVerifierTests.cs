using Microsoft.Extensions.AI;
using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>Quotes and numbers from a model answer against the sources, in code, without a judge.</summary>
public sealed class AnswerVerifierTests
{
    private static readonly string[] Sources =
    [
        "Art. 15. Podmiot, który świadczy usługi określone w art. 12–14, nie jest obowiązany do sprawdzania przekazywanych danych. "
        + "Kara wynosi do 1 234 567 zł. Termin zwrotu to 14 dni od dnia 04.11.2026.",
        "Sprzedaż w październiku: 1.230,50 zł brutto, marża 3,2%, a udział kart 12 345 transakcji.",
    ];

    [Fact]
    public void Verbatim_quote_and_quote_with_ellipsis_are_supported_an_altered_one_is_not()
    {
        var check = AnswerVerifier.Verify(
            "Ustawa mówi: „Podmiot, który świadczy usługi określone w art. 12-14, nie jest obowiązany do sprawdzania” [1]. "
            + "Też: „Podmiot […] nie jest obowiązany do sprawdzania przekazywanych danych”. "
            + "Ale nie: „Podmiot jest obowiązany do sprawdzania danych”.",
            Sources);

        var quotes = check.Claims.Where(c => c.Kind == ClaimKind.Quote).ToList();
        Assert.Equal([true, true, false], quotes.Select(q => q.Supported));
        Assert.Equal(0, quotes[0].Source);
    }

    [Theory]
    [InlineData("Kara to do 1 234 567 zł.", true, false)]
    [InlineData("Kara to do 1234567 zł.", true, false)]
    [InlineData("Kara to ok. 1,2 mln zł.", true, true)]
    [InlineData("Kara to 1 200 tys. zł.", true, true)]
    [InlineData("Kara to 1,5 mln zł.", false, false)]
    [InlineData("Sprzedaż wyniosła 1230,50 zł.", true, false)]
    [InlineData("Sprzedaż wyniosła 1 230,50 zł.", true, false)]
    [InlineData("Marża to 3.2 %.", true, false)]
    [InlineData("Marża to 3,4%.", false, false)]
    [InlineData("Kart było 12 tys. transakcji.", true, true)]
    [InlineData("Kart było 345 transakcji.", false, false)]
    [InlineData("Sprzedaż wyniosła około 1200 zł.", true, true)] // an approximation word
    [InlineData("Sprzedaż wyniosła 1000 zł netto.", false, false)] // a bare 1000 is an exact amount, not an approximation of 1230,50
    public void Numbers_are_compared_by_value_not_by_text(string answer, bool supported, bool approximate)
    {
        var claim = Assert.Single(AnswerVerifier.Verify(answer, Sources).Claims, c => c.Kind == ClaimKind.Number && c.Text != "2026" && c.Text != "11");

        Assert.Equal(supported, claim.Supported);
        Assert.Equal(approximate, claim.Approximate);
    }

    /// <summary>
    /// Rounding to decimal places: on .NET 11 a power of ten from <c>(decimal)Math.Pow</c> gave
    /// 12,300000000000000682… instead of 12,3, and an approximate number with a fractional part found no support in the source.
    /// </summary>
    [Theory]
    [InlineData("Rentowność wyniosła ok. 12,3%.", true)]
    [InlineData("Średni koszt to ok. 0,046 zł.", true)]
    [InlineData("Rentowność wyniosła ok. 12,4%.", false)]
    public void Approximation_with_a_fractional_part_agrees_with_the_source(string answer, bool supported)
    {
        string[] sources = ["Rentowność w kwartale: 12,345%. Średni koszt wiadomości: 0,04567 zł."];

        var claim = Assert.Single(AnswerVerifier.Verify(answer, sources).Claims, c => c.Kind == ClaimKind.Number);

        Assert.Equal(supported, claim.Supported);
        Assert.Equal(supported, claim.Approximate);
    }

    /// <summary>A number near the upper limit of decimal does not break verification with an overflow during rounding.</summary>
    [Fact]
    public void Number_near_the_decimal_limit_does_not_throw_when_rounded()
    {
        string[] sources = ["Licznik zdarzeń: 76000000000000000000000000000."];

        var check = AnswerVerifier.Verify("Zdarzeń było ok. 70000000000000000000000000000.", sources);

        Assert.DoesNotContain(check.Claims, c => c.Kind == ClaimKind.Number && c.Supported);
    }

    [Fact]
    public void Short_inflected_quote_matches_and_is_marked_a_long_one_must_be_verbatim()
    {
        // From an answer benchmark (Flash): a defined term put into a sentence in the accusative case.
        string[] sources = ["2) informacja handlowa – każdą informację przeznaczoną bezpośrednio lub pośrednio do promowania towarów"];

        var term = Assert.Single(AnswerVerifier.Verify("Źródła definiują „informację handlową” [1].", sources).Claims);
        var changed = Assert.Single(AnswerVerifier.Verify(
            "Ustawa mówi o „każdej informacji przeznaczonej bezpośrednio lub pośrednio do promowania usług” [1].", sources).Claims);

        Assert.True(term.Supported);
        Assert.True(term.Approximate);
        Assert.False(changed.Supported);
    }

    [Fact]
    public void Table_in_thousands_agrees_with_an_amount_in_millions()
    {
        string[] scaled = ["Przychody (w tys. zł): 2023 — 1 234; 2024 — 1 520."];
        string[] plain = ["Przychody: 2023 — 1 234; 2024 — 1 520."];

        Assert.True(AnswerVerifier.Verify("Przychody w 2024 r. wyniosły 1,52 mln zł.", scaled).AllSupported);
        Assert.False(AnswerVerifier.Verify("Przychody w 2024 r. wyniosły 1,52 mln zł.", plain).AllSupported);
        // Without a scale in the source "1 520" is simply 1520; "1 520 tys. zł" is a different amount.
        Assert.False(AnswerVerifier.Verify("Przychody w 2024 r. wyniosły 1 520 tys. zł.", plain).AllSupported);
        Assert.False(AnswerVerifier.Verify("Przychody w 2024 r. wyniosły 1,62 mln zł.", scaled).AllSupported);
    }

    [Fact]
    public void Fractions_citation_lists_separate_lines_and_short_quotes()
    {
        // "0.125" from a tool's JSON is a fraction, not 125.
        Assert.True(AnswerVerifier.Verify("Stopa wynosi 0,125.", ["{\"stopa\": 0.125}"]).AllSupported);
        Assert.False(AnswerVerifier.Verify("Stopa wynosi 125.", ["{\"stopa\": 0.125}"]).AllSupported);
        Assert.True(AnswerVerifier.Verify("Kurs wynosi 1,25.", ["{\"kurs\": 1.250}"]).AllSupported);

        // The citation list "[1, 2]" points to sources and is not the number "1,2".
        var listed = AnswerVerifier.Verify("Przychody wyniosły 50 mln zł [1, 2].", ["Koszty 12 mln zł.", "Przychody 50 mln zł."]);
        Assert.Equal(["50 mln"], listed.Claims.Select(c => c.Text));
        Assert.True(listed.AllSupported);

        // List lines without periods are separate sentences with their own citations.
        string[] sources = ["Przychody 120 mln zł, koszty 80 mln zł.", "Zatrudnienie 340 osób."];
        Assert.False(AnswerVerifier.Verify("- Przychody: 120 mln zł [1]\n- Koszty: 80 mln zł [2]", sources).AllSupported);
        Assert.True(AnswerVerifier.Verify("- Przychody: 120 mln zł [1]\n- Koszty: 80 mln zł [1]", sources).AllSupported);

        // "r. [1]" ends the sentence; the amount in the next sentence is checked only in its own source.
        var year = AnswerVerifier.Verify("Umowę zawarto w 2024 r. [1] Kara wyniosła 500 tys. zł [2].",
            ["Umowa z 2024 r. przewiduje karę 500 tys. zł.", "Regulamin bez kar."]);
        Assert.False(Assert.Single(year.Claims, c => c.Text == "500 tys.").Supported);

        // The short quote "-" does not shift the pairing of quotation marks.
        var quotes = AnswerVerifier.Verify("Znak \"-\" oznacza \"brak danych\".", ["W tabeli „-” oznacza brak danych."]);
        Assert.Equal(["brak danych"], quotes.Claims.Where(c => c.Kind == ClaimKind.Quote).Select(c => c.Text));
        Assert.True(quotes.AllSupported);
    }

    [Fact]
    public void Date_is_a_single_claim()
    {
        // A date is one claim compared with the dates in the source ("4.11.2026" = "04.11.2026"), not the parts 11 and 2026,
        // which would also confirm a date assembled from numbers scattered over the source.
        var check = AnswerVerifier.Verify("Termin mija 4.11.2026 r.", Sources);

        var date = Assert.Single(check.Claims);
        Assert.Equal("4.11.2026", date.Text);
        Assert.Equal(new DateOnly(2026, 11, 4), date.Date);
        Assert.True(check.AllSupported);
    }

    [Fact]
    public void Citation_points_to_the_source_that_must_contain_the_number()
    {
        // The margin is in source 2 but the sentence cites source 1; with citations, the cited source is the one that counts.
        var cited = AnswerVerifier.Verify("Marża wyniosła 3,2% [1]. Kara do 1 234 567 zł [1].", Sources);
        Assert.Equal([false, true], cited.Claims.Select(c => c.Supported));
        Assert.StartsWith("1 of 2 claims are not supported by the sources: 3,2%", cited.Describe(), StringComparison.Ordinal);

        var loose = AnswerVerifier.Verify("Marża wyniosła 3,2% [1].", Sources, new AnswerVerifierOptions { RespectCitations = false });
        Assert.True(loose.AllSupported);
    }

    [Fact]
    public void Small_numbers_citations_and_list_numbering_are_skipped()
    {
        var check = AnswerVerifier.Verify("1. Zwrot w 14 dni [1].\n2. Trzeba wypełnić 2 formularze [2].", Sources);

        Assert.Equal(["14 dni"], check.Claims.Select(c => c.Text));
        Assert.True(check.AllSupported);
    }

    [Fact]
    public void Numbers_only_from_tool_results()
    {
        // The agent states numbers; they must come from the tool results of this conversation (the model calculates nothing).
        List<ChatMessage> conversation =
        [
            new(ChatRole.User, "Ile wyniosła sprzedaż?"),
            new(ChatRole.Tool, [new FunctionResultContent("1", "Sprzedaż: 48 912,40 zł, paragonów 1 873.")]),
        ];

        var good = AnswerVerifier.Verify("Sprzedaż to 48 912,40 zł z 1873 paragonów.", AnswerVerifier.ToolResults(conversation));
        var made = AnswerVerifier.Verify("Sprzedaż to 48 912,40 zł, średni paragon 26,11 zł.", AnswerVerifier.ToolResults(conversation));

        Assert.True(good.AllSupported);
        Assert.Equal("26,11", Assert.Single(made.Unsupported).Text);
    }

    /// <summary>A unit outside the list attached without a space: the whole value counts, not only the part before the comma or space.</summary>
    [Theory]
    [InlineData("Masa wynosi 12,5t.", "Masa wynosi 12,9t.", "12,5")]
    [InlineData("Masa wynosi 12 500t.", "Masa wynosi 12 900t.", "12 500")]
    [InlineData("Działka ma 15,7ha.", "Działka ma 15,2ha.", "15,7")]
    [InlineData("Wykop ma 12,5m.", "Wykop ma 12,9m.", "12,5")]
    public void Changed_number_with_an_attached_unit_outside_the_list_is_detected(string answer, string source, string number)
    {
        var claim = Assert.Single(AnswerVerifier.Verify(answer, [source]).Claims);

        Assert.Equal(number, claim.Text);
        Assert.False(claim.Supported);
    }

    [Theory]
    [InlineData("Masa wynosi 12 500t.", "Masa wynosi 12 500 t.")]
    [InlineData("Masa wynosi 12,5 t.", "Masa wynosi 12,5t.")]
    [InlineData("Wartość to 12,5mlnCHF.", "Wartość to 12,5 mln CHF.")]
    [InlineData("Masa to 12,5tys.t.", "Masa to 12,5 tys. t.")]
    [InlineData("Wartość to 12 500 000 CHF.", "Wartość to 12,5mlnCHF.")]
    [InlineData("Wartość to 12 500 000 zł.", "Wartość to 12,5mlnzł.")]
    [InlineData("Wartość to 12 500 000 zł.", "WARTOŚĆ TO 12,5MLNZŁ.")]
    [InlineData("Wartość to 150 000 000 PLN.", "WARTOŚĆ TO 150 MLNPLN.")]
    [InlineData("Masa to 12 500 t.", "Masa to 12,5tyś.t.")]
    [InlineData("Wystawiono 150 tyskich faktur.", "WYSTAWIONO 150 TYSKICH FAKTUR.")]
    public void Same_number_with_an_attached_unit_outside_the_list_is_supported(string answer, string source)
    {
        var check = AnswerVerifier.Verify(answer, [source]);

        Assert.Single(check.Claims);
        Assert.True(check.AllSupported, check.Describe());
    }

    [Fact]
    public void An_article_letter_after_an_integer_is_still_not_a_unit() =>
        Assert.Empty(AnswerVerifier.Verify("Zgodnie z art. 28t ustawy.", ["Art. 28t. Podatnik wybiera ryczałt."]).Claims);

    /// <summary>The tolerance for inflection in a short quote applies to letters: an invoice number that differs by a digit is another document.</summary>
    [Theory]
    [InlineData("Do zapłaty faktura FV123456.", false)]
    [InlineData("Do zapłaty faktura FV1234.", false)]
    [InlineData("Do zapłaty faktura FV12345.", true)]
    public void Document_number_in_a_short_quote_must_match_to_the_digit(string source, bool supported)
    {
        var claim = Assert.Single(AnswerVerifier.Verify("Dotyczy „faktury FV12345”.", [source]).Claims);

        Assert.Equal(ClaimKind.Quote, claim.Kind);
        Assert.Equal(supported, claim.Supported);
    }
}

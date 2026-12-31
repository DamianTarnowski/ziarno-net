using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>Amounts, units and signs in Polish text and JSON.</summary>
public sealed class AnswerVerifierAmountTests
{
    private static bool Supported(string answer, params string[] sources) => AnswerVerifier.Verify(answer, sources).AllSupported;

    [Theory]
    [InlineData("""{"raport":"Saldo:\n-120,00 zł"}""")]
    [InlineData("""{"raport":"Saldo:\t-120,00 zł"}""")]
    [InlineData("""{"raport":"Saldo:\n(120,00)"}""")]
    [InlineData("""{"saldo":"(120,00)"}""")]
    [InlineData("""{"a":"-120,00 zł\nod klienta","b":"-50,00 zł\nod dostawcy"}""")]
    [InlineData("""{"raport":"Saldo:\n-120,00 zł","firma":"A"}""")]
    public void A_minus_after_a_JSON_escape_keeps_its_sign(string source)
    {
        Assert.False(Supported("Saldo wynosi 120,00 zł.", source));
        Assert.True(Supported("Saldo wynosi -120,00 zł.", source));
    }

    [Theory]
    [InlineData("""{"salda":[50,-200,-300]}""")]
    [InlineData("""{"salda":[50.00,-200.00,-300.00]}""")]
    [InlineData("""[-200,-300]""")]
    [InlineData("{\n  \"salda\": [\n    50,\n    -200,\n    -300\n  ]\n}")]
    public void Negative_numbers_in_JSON_arrays_are_not_list_items(string source)
    {
        Assert.False(Supported("Saldo to 200 zł.", source));
        Assert.False(Supported("Saldo to 300 zł.", source));
        Assert.True(Supported("Saldo to -200 zł, potem -300 zł.", source));
    }

    [Fact]
    public void A_table_scale_does_not_multiply_percentages_or_explicit_units()
    {
        const string Source = "Bilans (w tys. zł)\nPrzychody: 1 200\nMarża: 15%\nKary umowne: 50 tys. zł";

        Assert.True(Supported("Przychody: 1 200 000 zł, kary umowne: 50 000 zł.", Source));
        Assert.False(Supported("Kary umowne wynoszą 50 mln zł.", Source));
        Assert.False(Supported("Koszt to 15 000 zł.", Source));
        var evidence = AnswerVerifier.VerifyEvidence("Kary umowne: 50 tys. zł", [new EvidenceValue("kara", 50_000_000m)], [new SourcePage(1, Source)]);
        Assert.False(evidence.Verified);
    }

    [Fact]
    public void A_comma_after_a_grouped_number_ends_the_clause()
    {
        Assert.True(Supported("Wartość wynosi 1 234 567 zł.", "Wartość wynosi 1.234.567, a wadium wniesiono."));
        Assert.False(Supported("Wartość wynosi 1 234 zł.", "Wartość wynosi 1.234.567, a wadium wniesiono."));
        Assert.True(Supported("Zgodnie z pkt 5.1.2, wykonawca składa ofertę.", "Zgodnie z pkt 5.1.2 wykonawca składa ofertę."));
    }

    [Theory]
    [InlineData("Rozwiązaniem równania jest x = -5.", "Rozwiązaniem równania jest x = 5.", false)]
    [InlineData("Rozwiązaniem równania jest x = -5.", "x = -5", true)]
    [InlineData("Temperatura: -8°C.", "Temperatura: 8°C", false)]
    [InlineData("Cena jednostkowa: 10,00 zł.", "Cena jednostkowa: 12,50 zł.", false)]
    [InlineData("Cena jednostkowa: 10,00 zł.", "Cena jednostkowa: 10 zł.", true)]
    [InlineData("Zaległość: 0,00 zł.", "Brak zaległości.", true)]
    [InlineData("Umowa ma 5 stron i 3-5 załączników.", "Umowa.", true)]
    [InlineData("- 5 sztuk\n- 3 worki", "Lista.", true)]
    [InlineData("-5 sztuk\n-3 worki", "Lista.", true)]
    [InlineData("Etap -5 zaczyna się jutro.", "Etapy.", true)]
    public void Small_negative_numbers_and_decimal_prices_are_checked(string answer, string source, bool supported) =>
        Assert.Equal(supported, Supported(answer, source));

    [Fact]
    public void An_inch_mark_does_not_end_a_Polish_quotation()
    {
        const string Source = "Zastosowano gwint 3/4\" spełniający wymóg normy, rura 2\" stalowa, cena 500 zł.";

        Assert.False(Supported("W opisie zapisano: „gwint 3/4\" nie spełnia wymogu normy”.", Source));
        Assert.True(Supported("W opisie zapisano: „gwint 3/4\" spełniający wymóg normy”.", Source));
        Assert.True(AnswerVerifier.Verify("W ofercie: „rura 2\" stalowa, cena 500 zł”.", [Source], new() { NumbersInQuotedFragment = true }).AllSupported);
        Assert.False(Supported("Zapis: „1/2\" całkowicie zmyślony warunek”.", Source));
        // A straight quote may also end a Polish quotation, even after a digit.
        Assert.True(Supported("W ofercie: „cena 500\", a w opisie „wymóg normy”.", Source));
    }

    [Fact]
    public void A_negative_number_is_not_a_calendar_year()
    {
        Assert.False(Supported("Wynik: -2025.", "Faktura z dnia 12.05.2025 r., saldo 500 zł."));
        Assert.True(Supported("Faktura jest z 2025 r.", "Faktura z dnia 12.05.2025 r., saldo 500 zł."));
    }

    [Theory]
    [InlineData("Rabat wyniósł $50, a wynik: +1200 USD.", "Rabat: $50. Wynik: -1200 USD")]
    [InlineData("Rabat wyniósł PLN 50, a wynik: +1200 PLN.", "Rabat: PLN 50. Wynik: -1200 PLN")]
    public void A_leading_currency_separates_a_discount_from_the_next_amount(string answer, string source) => Assert.False(Supported(answer, source));

    [Fact]
    public void A_negative_heading_ends_at_the_next_table()
    {
        const string Source = "Montaż: -500,00 zł. Projekt A: -1 200,00 zł.";
        const string First = "| Pozycja | Koszt |\n| --- | --- |\n| Montaż | 500,00 |\n";

        Assert.True(Supported(First, Source));
        Assert.False(Supported(First + "\n| Pozycja | Zysk |\n| --- | --- |\n| Projekt A | 1 200,00 |\n", Source));
    }
}

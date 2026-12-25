using Ziarno.Verification;

namespace Ziarno.Tests;

public sealed class AmountLayoutEdgeTests
{
    [Theory]
    [InlineData("Rabat 5%, czyli +1200,00 zł.", true)]
    [InlineData("Zwrot 100%, czyli +1200,00 zł.", true)]
    [InlineData("Zwrot 100%, tj. +1200,00 zł.", true)]
    [InlineData("Rabat 5% czyli kwota +1200,00 zł.", true)]
    [InlineData("Rabat 50,00 zł, a zwrot to kwota +1200,00 zł.", true)]
    [InlineData("Rabat 50,00 zł i zwrot w kwocie +1200,00 zł.", true)]
    [InlineData("Rabat 50,00 zł (wynik: +1200,00 zł).", false)]
    [InlineData("Rabat 50,00 zł (wynik końcowy: +1200,00 zł).", false)]
    [InlineData("Rabat 50,00 zł i wyniki: +1200,00 zł.", false)]
    [InlineData("Rabat 50 zł, salda: +1200,00 zł.", false)]
    [InlineData("Rabat 50 zł i zyski +1200 zł.", false)]
    [InlineData("Rabat 5%, a wynik wynosi +1200 zł.", false)]
    [InlineData("Rabat 50 zł a wynik to kwota +1200 zł.", false)]
    [InlineData("Rabat 5%, a kwota wyniku to +1200 zł.", false)]
    [InlineData("Zwrot w kwocie +1200 zł oraz rabat 50 zł.", true)]
    [InlineData("Wynik +1200 zł (rabat 5%).", false)]
    [InlineData("Rabat 50,00 zł, zwrot po korekcie wyniósł +1200,00 zł.", true)]
    [InlineData("Discount 50.00 USD and refund amount +1200.00 USD.", true)]
    [InlineData("Discount 50.00 USD and total amount +1200.00 USD.", false)]
    [InlineData("Refund 100%, or +1200.00 USD.", true)]
    public void The_percent_and_full_label_can_describe_the_same_amount(string answer, bool supported)
    {
        var source = answer.Contains("USD", StringComparison.Ordinal)
            ? "Discount 50.00 USD. Total -1200.00 USD."
            : "Rabat 5% to 50,00 zł. Wynik: -1200,00 zł.";
        var check = AnswerVerifier.Verify(answer, [source]);
        Assert.Equal(supported, Assert.Single(check.Claims, c => c.Text.Contains("1200", StringComparison.Ordinal)).Supported);
    }

    [Theory]
    [InlineData("Rabat 50,00 zł a wynik: +1200,00 zł.", false)]
    [InlineData("Rabat 50 zł i wynik +1200,00 zł.", false)]
    [InlineData("Rabat 50,00 zł oraz saldo: +1200,00 zł.", false)]
    [InlineData("Rabat 50,00 zł wynik +1200,00 zł.", false)]
    [InlineData("Rabat 50,00 zł — wynik +1200,00 zł.", false)]
    [InlineData("Wynik: +1200,00 zł po rabacie 50,00 zł.", false)]
    [InlineData("Wynik: +1200,00 zł a rabat 50 zł.", false)]
    [InlineData("Rabat 5% i wynik +1200 zł.", false)]
    [InlineData("Rabat wyniósł 50,00 zł a zwrot +1200,00 zł.", true)]
    [InlineData("Zwrot +1200 zł oraz rabat 50 zł.", true)]
    [InlineData("Zwrot z faktury 15/2026 to +1200,00 zł.", true)]
    [InlineData("Dwa zwroty: 50,00 zł i +1200,00 zł.", true)]
    [InlineData("Wynik: -1200,00 zł po rabacie 50,00 zł.", true)]
    public void A_discount_for_another_amount_does_not_explain_a_changed_sign(string answer, bool supported)
    {
        var check = AnswerVerifier.Verify(answer, ["Faktura 15/2026. Rabat 5% to 50,00 zł. Wynik: -1200,00 zł."]);
        Assert.Equal(supported, Assert.Single(check.Claims, c => c.Text.Contains("1200", StringComparison.Ordinal)).Supported);
    }

    private static bool Supported(string answer, string source) => AnswerVerifier.Verify(answer, [source]).AllSupported;

    [Theory]
    [InlineData("Wybrano ofertę \"Alfa\" (500,00 zł).", false)]
    [InlineData("Wybrano ofertę „Alfa” (500,00 zł).", false)]
    [InlineData("Wybrano ofertę \"Alfa\"\u00A0(500,00 zł).", false)]
    [InlineData("""{"saldo":"(500,00 zł)"}""", true)]
    [InlineData("""{"saldo": " (500,00 zł)"}""", true)]
    [InlineData("Saldo: (500,00 zł).", true)]
    public void Parentheses_after_a_quoted_name_differ_from_accounting_notation(string source, bool negative)
    {
        Assert.Equal(!negative, Supported("Kwota to 500,00 zł.", source));
        Assert.Equal(negative, Supported("Kwota to -500,00 zł.", source));
    }

    [Theory]
    [InlineData("W ofercie: „cena 500\", a w opisie “wymóg normy”.")]
    [InlineData("W ofercie: „cena 500\", a w opisie „wymóg normy”.")]
    public void An_English_opening_quote_does_not_make_the_previous_closing_quote_an_inch_mark(string answer)
    {
        const string source = "Cena 500 zł, wymóg normy.";
        Assert.True(Supported(answer, source));
        Assert.False(Supported(answer, "Cena 500 zł, inna umowa."));
    }

    [Theory]
    [InlineData("Saldo -5 zł.", "Saldo 5 zł.")]
    [InlineData("Temperatura wynosi -8°C.", "Temperatura wynosi 8°C.")]
    [InlineData("Wynik wynosi -5 zł.", "Wynik wynosi 5 zł.")]
    [InlineData("Odczyt zmalał do -8°C.", "Spadek temperatury do 8°C.")]
    [InlineData("Spadek temperatury do -8°C.", "Spadek temperatury do 8°C.")]
    public void Small_negative_amounts_or_temperatures_are_checked_after_words(string answer, string source)
    {
        Assert.False(Supported(answer, source));
        Assert.True(Supported(answer, answer));
    }

    [Fact]
    public void A_blockquote_marker_before_a_number_still_means_a_comparison()
    {
        const string text = "Limit wynosi 500 zł.";
        SourcePage[] pages = [new(1, text)];
        var actual = AnswerVerifier.VerifySpan(pages, 1, text.IndexOf("500", StringComparison.Ordinal), "500 zł".Length, "> 500 zł",
            normalizedTextComparison: true);
        Assert.False(actual.IsVerified);
    }

    [Theory]
    [InlineData(0.040, 0.012)]
    [InlineData(0.030, 0.010)]
    public void A_tall_heading_next_to_two_text_rows_does_not_merge_them(double heading, double row)
    {
        var merged = AnswerVerifier.MergeLineBoxes(
        [
            new(0.10, 0.100, 0.20, heading),
            new(0.32, 0.100, 0.20, row),
            new(0.32, 0.100 + heading - row, 0.20, row),
        ]);

        Assert.Equal([heading, row, row], merged.Select(b => Math.Round(b.Height, 3)).OrderDescending());
    }

    [Fact]
    public void A_single_low_dash_stays_between_the_words_it_separates()
    {
        var line = AnswerVerifier.MergeLineBoxes(
        [
            new(0.10, 0.200, 0.08, 0.014), new(0.185, 0.2075, 0.008, 0.001), new(0.20, 0.200, 0.05, 0.014),
        ]);
        Assert.Single(line);
    }

    [Theory]
    [InlineData("Termin − 14 dni.", "Termin wynosi 14 dni.")]
    [InlineData("Etap -5 zaczyna się jutro.", "Etapy.")]
    [InlineData("Długość: 3-5 dni.", "Okres.")]
    [InlineData("Temperatura spadła o -8°C.", "Spadek temperatury o 8°C.")]
    public void A_dash_or_a_decrease_is_not_a_changed_sign(string answer, string source) =>
        Assert.True(Supported(answer, source));

    [Fact]
    public void An_unfinished_JSON_escape_is_ordinary_source_text()
    {
        const string source = "{\"price\":500,\"note\":\"\\";
        Assert.True(Supported("Cena 500 zł.", source));
    }
}

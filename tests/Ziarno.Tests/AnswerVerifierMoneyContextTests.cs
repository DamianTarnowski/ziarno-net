using Ziarno.Verification;

namespace Ziarno.Tests;

public class AnswerVerifierMoneyContextTests
{
    [Theory]
    [InlineData("Wadium 2026 euro.", "Termin: 13.11.2026 r.", "2026")]
    [InlineData("Koszt: Euro 2026.", "Termin: 13.11.2026 r.", "2026")]
    [InlineData("Cena EUR: 30.11.", "Termin: 2026-11-30. Cena: 30,11 PLN, rabat 5 EUR.", "EUR: 30.11")]
    [InlineData("Kwota USD: 7.03.", "Due: 2025-03-07.", "7.03")]
    [InlineData("The deposit is 2026 dollars.", "Deadline: 2026-11-13.", "2026")]
    [InlineData("Opłata wynosi 2025 franków.", "Notowanie: 17 czerwca 2025 r.", "2025")]
    [InlineData("Opłata wynosi 2025 JPY.", "Notowanie: 17 czerwca 2025 r.", "2025")]
    [InlineData("Cena to €30.11.", "Termin: 2026-11-30", "30.11")]
    [InlineData("Cena to EUR 30.11.", "Termin: 2026-11-30", "30.11")]
    [InlineData("The fee is $7.03.", "Due: 2025-03-07.", "7.03")]
    [InlineData("Cena to CHF\u00A017.06.", "Termin: 17 czerwca 2025 r.", "17.06")]
    [InlineData("Cena to €30.11.", "Termin: 2026-11-30. Cena: 30,11 PLN.", "€30.11")]
    [InlineData("Wadium 2026 euro.", "Wadium: 2 026 PLN.", "2026 euro")]
    public void A_date_cannot_confirm_a_price(string answer, string source, string amount)
    {
        var check = AnswerVerifier.Verify(answer, [source]);
        var issue = Assert.Single(check.Claims);
        Assert.False(issue.Supported);
        Assert.Equal(amount, issue.Text);
        Assert.Equal(answer.IndexOf(amount, StringComparison.Ordinal), issue.Start);
    }

    [Theory]
    [InlineData("W 2026 euro się umocniło.", "Umowa z 13.11.2026 r.")]
    [InlineData("W 2025 USD zyskał.", "Notowanie: 17 czerwca 2025 r.")]
    [InlineData("Mistrzostwa Euro 2026.", "Turniej odbędzie się 13.11.2026 r.")]
    [InlineData("Cena to €30.11.", "Cena: 30,11 EUR.")]
    [InlineData("Wpływ EUR: 30.11.", "Data wpływu: 2026-11-30.")]
    [InlineData("Termin przypada 30.11.", "Termin: 2026-11-30")]
    [InlineData("Wadium 2026 euro.", "Wadium: 2 026,00 EUR.")]
    public void A_year_a_date_or_a_matching_amount_still_has_support(string answer, string source)
    {
        Assert.True(Assert.Single(AnswerVerifier.Verify(answer, [source]).Claims).Supported);
    }

    [Theory]
    [InlineData("Po kursie NBP 4,30 kwota faktury wynosi 430,00 EUR.",
        "Faktura na 100 EUR, przeliczona po kursie NBP 4,30 na 430,00 PLN.", "430,00 EUR")]
    [InlineData("Po kursie NBP 4,30 cena to 999,99 EUR.", "Kurs NBP: 4,30. Wartość: 999,99 PLN.", "999,99 EUR")]
    [InlineData("Kurs NBP: 4,25. Rata: 12,75 EUR.", "Kurs NBP: 4,25. Rata: 12,75 PLN.", "12,75 EUR")]
    [InlineData("FX rate 4.30, total 430.00 EUR.", "FX rate 4.30, total 430.00 PLN.", "430.00 EUR")]
    [InlineData("Exchange rate 4.20. Fee: £84.00.", "Rate: 4.20. Fee: USD 84.00.", "£84.00")]
    [InlineData("Kurs 4,30 PLN: 430,00 EUR.", "Kurs 4,30 PLN: 430,00 PLN.", "430,00 EUR")]
    [InlineData("Po kursie NBP 4,3 kwota 430,00 EUR.", "Kurs NBP 4,3. Razem 430,00 PLN.", "430,00 EUR")]
    [InlineData("Kurs 4,20, wpłata €84.00.", "Kurs 4,20. Wpłata 84,00 PLN.", "€84.00")]
    public void A_rate_does_not_cancel_the_currency_of_the_next_amount(string answer, string source, string wrong)
    {
        var check = AnswerVerifier.Verify(answer, [source]);
        Assert.Equal(2, check.Claims.Count);
        Assert.True(check.Claims[0].Supported);
        var issue = Assert.Single(check.Unsupported);
        Assert.Equal(wrong, issue.Text);
        Assert.Equal(answer.IndexOf(wrong, StringComparison.Ordinal), issue.Start);
    }

    [Theory]
    [InlineData("Kursy NBP: EUR 4,3012, USD 3,9810.", "Kursy: 4,3012 PLN i 3,9810 PLN.")]
    [InlineData("Kurs: kupno 4,20 zł, sprzedaż 4,35 zł.", "EUR 4,20 i EUR 4,35.")]
    [InlineData("Kurs EUR: kupno 4,20 zł, sprzedaż 4,35 zł.", "EUR 4,20 i EUR 4,35.")]
    [InlineData("Kursy NBP: EUR 4,3012 zł, USD 3,9810 zł.", "EUR 4,3012; USD 3,9810.")]
    [InlineData("Kurs EUR z 18.09 to 4,2512 zł.", "Kurs z 18.09: EUR 4,2512.")]
    [InlineData("Kurs za 09.2025: 4,2512 zł.", "Tabela 09.2025: EUR 4,2512.")]
    [InlineData("Kurs EUR z 18.09.2025 to 4,2512 zł.", "Notowanie 18.09.2025: EUR 4,2512.")]
    [InlineData("FX rate on 2025-09-18: 4.2512 PLN.", "Quote on 2025-09-18: EUR 4.2512.")]
    [InlineData("Kurs NBP z tabeli 123: 4,25 zł.", "Tabela 123. Notowanie: EUR 4,25.")]
    [InlineData("Kurs 4,20, wpłata 84,00 zł.", "Kurs 4,20. Wpłata 84,00 PLN.")]
    public void A_date_or_table_number_can_precede_the_rate(string answer, string source)
    {
        var check = AnswerVerifier.Verify(answer, [source]);
        Assert.Equal(2, check.Claims.Count);
        Assert.True(check.AllSupported, check.Describe());
    }

    [Fact]
    public void A_list_of_rates_stops_at_the_next_field()
    {
        var prices = AnswerVerifier.Verify("Kurs EUR 4,20. Kwota: 100 PLN; EUR 50,00.",
            ["Kurs EUR 4,20. Kwota: 100 PLN; 50,00 PLN."]);
        Assert.Equal(3, prices.Claims.Count);
        Assert.Equal("EUR 50,00", Assert.Single(prices.Unsupported).Text);

        var rates = AnswerVerifier.Verify("Kursy: EUR 4,30, USD 3,98, CHF 4,55.", ["4,30 PLN, 3,98 PLN, 4,55 PLN."]);
        Assert.Equal(3, rates.Claims.Count);
        Assert.True(rates.AllSupported, rates.Describe());
    }
}

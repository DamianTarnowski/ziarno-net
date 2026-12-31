using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>The currency of an amount, dates without a year and dimensions.</summary>
public class AnswerVerifierCurrencyTests
{
    [Theory]
    [InlineData("Do zapłaty jest 1 230,00 EUR.", "Razem do zapłaty: 1 230,00 zł", "1 230,00 EUR")]
    [InlineData("Do zapłaty jest 1230 €.", "Razem: 1 230,00 PLN brutto", "1230 €")]
    [InlineData("Do zapłaty jest **1 230,00** USD.", "Razem: 1 230,00 EUR", "1 230,00** USD")]
    [InlineData("The total is $1,230.00.", "Total: EUR 1,230.00", "$1,230.00")]
    [InlineData("The total is £1,230.00.", "Total: $1,230.00", "£1,230.00")]
    [InlineData("Obrót to 1,2 mln euro.", "Obrót wyniósł 1 200 000 zł", "1,2 mln euro")]
    [InlineData("Obrót to ok. 1,2 mln EUR.", "Obrót wyniósł 1 234 567 zł", "1,2 mln EUR")]
    [InlineData("Kredyt to 300 000 franków.", "Kwota kredytu: 300 000 zł", "300 000 franków")]
    [InlineData("Czynsz to 6 150,00 EUR.", "| Tytuł | Kwota (zł) |\n|---|---|\n| Czynsz | 6 150,00 |", "6 150,00 EUR")]
    [InlineData("Czynsz to 6 150,00 PLN.", "| Tytuł | Kwota | Waluta |\n|---|---|---|\n| Czynsz | 6 150,00 | EUR |\n| Prąd | 310,00 | PLN |", "6 150,00 PLN")]
    [InlineData("Czynsz to 6 150,00 EUR.", "Tytuł;Kwota PLN\nCzynsz;6150,00\nPrąd;310,00", "6 150,00 EUR")]
    [InlineData("Faktura jest na 1 230 zł.", "{\"numer\":\"FV/1\",\"kwota\":1230.00,\"waluta\":\"EUR\"}", "1 230 zł")]
    [InlineData("Faktura jest na 1 230 zł.", "{\"numer\":\"FV/1\",\"amountEur\":1230.00}", "1 230 zł")]
    [InlineData("Faktura jest na 1 230 zł.", "{\"currency\":\"EUR\",\"items\":[{\"name\":\"stal\",\"amount\":1230.00}]}", "1 230 zł")]
    [InlineData("Składki to 1 455,00 EUR.", "Saldo początkowe: 12 450,10 PLN\n2026-11-30  Składki ZUS  −1 455,00\nSaldo końcowe: −1 310,45 PLN", "1 455,00 EUR")]
    [InlineData("Składki to 1 455,00 EUR.", "Rachunek zysków i strat, kwoty w zł\nSkładki ZUS  1 455,00", "1 455,00 EUR")]
    [InlineData("Cena wynosi 500 EUR.", "Cena (PLN): 500", "500 EUR")]
    [InlineData("Przychody wyniosły 12 500 tys. EUR.", "Sprawozdanie (kwoty w tys. PLN):\nPrzychody: 12 500\nKoszty: 9 800", "12 500 tys. EUR")]
    [InlineData("Saldo to 1,637.22 EUR.", "Account summary, December 2026 (GBP)\nClosing balance 1,637.22", "1,637.22 EUR")]
    [InlineData("Płatność wyniosła 4 300 EUR.", "{\"invoiceCurrency\":\"EUR\",\"invoiceAmount\":1000,\"paymentCurrency\":\"PLN\",\"paymentAmount\":4300}", "4 300 EUR")]
    [InlineData("Pierwsza pozycja to 1 230 PLN.",
        "{\"items\":[{\"currency\":\"EUR\",\"tax\":{\"rate\":23},\"total\":1230},{\"currency\":\"PLN\",\"tax\":{\"rate\":23},\"total\":500}]}", "1 230 PLN")]
    [InlineData("Kwota wynosi 1 200 EUR.", "{\"amount_sek\":1200}", "1 200 EUR")]
    [InlineData("Kwota wynosi 1 200 EUR.", "{\"amount\":1200,\"currency\":\"jpy\"}", "1 200 EUR")]
    [InlineData("Stawka godzinowa wynosi 100 PLN.", "{\"hourly_rate\":100,\"currency\":\"EUR\"}", "100 PLN")]
    [InlineData("Licencja kosztuje 1 200 PLN.", "| Opis | Kwota | Kod waluty |\n|---|---|---|\n| Licencja | 1 200 | EUR |\n| Usługa | 500 | PLN |", "1 200 PLN")]
    [InlineData("Przychód to 1 200 PLN.", "| Pozycja | 2025 |\n|---|---|\n| 1. Przychód (EUR) | 1 200 |\n| 2. Koszty (EUR) | 500 |", "1 200 PLN")]
    [InlineData("Wartość to 4 300 USD.", "Raport w PLN\n| Pozycja | Kwota | Waluta | Kwota bazowa |\n|---|---|---|---|\n| Licencja | 1 000 | EUR | 4 300 |", "4 300 USD")]
    [InlineData("Po kursie NBP 4,30 kwota faktury wynosi 4 300 EUR.", "Faktura na 1 000 EUR, przeliczona po kursie NBP 4,30 na 4 300 PLN.", "4 300 EUR")]
    [InlineData("Opłata roczna wynosi 2000 EUR.", "Opłata roczna wynosi 2000 PLN.", "2000 EUR")]
    [InlineData("Opłata roczna wynosi $1999.", "Opłata roczna wynosi 1999 zł.", "$1999")]
    [InlineData("Wynik za Q4 USD 500.", "Wynik za Q4: 500 PLN.", "USD 500")]
    [InlineData("Total due is 500 USD.", "Total due: $500 CAD.", "500 USD")]
    [InlineData("Cena wynosi 100 EUR.", "Zamówiono 100 szt. za 100 PLN.", "100 EUR")]
    [InlineData("Cena wynosi od 100 EUR.", "Cena wynosi 100–200 PLN.", "100 EUR")]
    [InlineData("Kwota: EUR/PLN 100.", "Kwota: 100 USD.", "EUR/PLN 100")]
    [InlineData("Do zapłaty jest 1 230 (EUR) netto.", "Do zapłaty jest 1 230 zł netto.", "1 230 (EUR)")]
    [InlineData("Kontrakt opiewa na 50 000 dolarów.", "Kontrakt opiewa na 50 000 EUR.", "50 000 dolarów")]
    public void Amount_in_another_currency_is_not_supported(string answer, string source, string claim)
    {
        var check = AnswerVerifier.Verify(answer, [source]);

        var unsupported = Assert.Single(check.Unsupported);
        Assert.Equal(claim, unsupported.Text);
        Assert.Equal(claim, answer.Substring(unsupported.Start, claim.Length));
    }

    [Theory]
    [InlineData("Do zapłaty jest 1 230,00 zł.", "Razem: 1 230,00 PLN")]
    [InlineData("Do zapłaty jest 1230 złotych.", "Razem: 1 230,00 zł")]
    [InlineData("Do zapłaty jest PLN 1 230.", "Razem: 1 230,00 zł")]
    [InlineData("Do zapłaty jest 1 230 euro.", "Total: € 1,230.00")]
    [InlineData("Do zapłaty jest 1 230 USD.", "Total: $1,230.00")]
    [InlineData("The total is $1,230.00.", "Total: 1,230.00 CAD")]
    [InlineData("Do zapłaty jest 1 230,00 zł.", "Razem: 1 230,00")]                              // a source without a currency
    [InlineData("Do zapłaty jest 1 230,00 zł.", "Razem: 1 230,00. Dostawa na paletach EUR.")]
    [InlineData("Do zapłaty jest 1 230,00 zł (290,00 EUR).", "Razem: 1 230,00 zł, czyli 290,00 EUR")]
    [InlineData("Do zapłaty jest 290 EUR.", "PLN 1 230 EUR 290 PLN 500")]                          // text from a PDF
    [InlineData("Do zapłaty jest 1 230,00 zł.", "| Tytuł | Kwota | Waluta |\n|---|---|---|\n| Czynsz | 1 230,00 | PLN |\n| Licencja | 1 230,00 | EUR |")]
    [InlineData("Do zapłaty jest 1 230,00 zł.", "| Tytuł | EUR | PLN |\n|---|---|---|\n| Czynsz | 290,00 | 1 230,00 |")]
    [InlineData("Kurs EUR wynosi 4,2512 zł.", "| Waluta | Kurs średni |\n|---|---|\n| EUR | 4,2512 |")]
    [InlineData("Kurs: 1 EUR = 4,2512 zł.", "{\"currency\":\"EUR\",\"rate\":4.2512}")]
    [InlineData("Według kursu EUR 4,2512 to dużo.", "Kurs średni NBP: 4,2512 zł")]
    [InlineData("Kurs to 4,2512 PLN/EUR.", "EUR/PLN 4,2512")]
    [InlineData("W 2026 EUR umocniło się o 300 zł.", "Rok 2026: zmiana o 300 zł, 12 zł i 15 zł")]
    [InlineData("Umowa z 2026 r. opiewa na 81,6 mln zł.", "Sprzedaż w 2026 r. (mln PLN): 81,6")]
    [InlineData("Wynosi 1 520 tys. zł.", "Przychody (tys. zł)\n1 520")]
    [InlineData("Koszt to 100–200 EUR.", "Koszt: od 100 do 200 EUR")]
    [InlineData("Licencja kosztuje 4 300 PLN.", "Pozycja\tKwota\tWaluta\tKwota (PLN)\nLicencja\t1 000\tEUR\t4 300")]
    [InlineData("Licencja kosztuje 4 300 PLN.", "Pozycja    Kwota   Waluta   Kwota (PLN)\nLicencja    1 000   EUR      4 300")]
    [InlineData("Licencja kosztuje 4 300 PLN.", "Pozycja Kwota Waluta Kwota (PLN)\nLicencja 1 000 EUR 4 300")]
    [InlineData("Licencja kosztuje 4 300 EUR.", "Pozycja\tKwota (EUR)\tWaluta\tKwota\nLicencja\t4 300\tUSD\t1 000")]
    [InlineData("Płatność wyniosła 4 300 PLN.", "{\"invoiceCurrency\":\"EUR\",\"invoiceAmount\":1000,\"paymentCurrency\":\"PLN\",\"paymentAmount\":4300}")]
    [InlineData("Płatność wyniosła 4 300 PLN.",
        "| Firma | Waluta faktury | Kwota faktury | Waluta płatności | Kwota płatności |\n|---|---|---|---|---|\n| ACME | EUR | 1 000 | PLN | 4 300 |")]
    [InlineData("Wartość to 4 300 PLN.", "Raport w PLN\n| Pozycja | Kwota | Waluta | Kwota bazowa |\n|---|---|---|---|\n| Licencja | 1 000 | EUR | 4 300 |")]
    [InlineData("Faktura na 1 000 EUR.", "{\"paymentCurrency\":\"PLN\",\"paymentAmount\":4300,\"invoiceAmount\":1000,\"note\":\"kontrakt w EUR\"}")]
    [InlineData("Kontrakt opiewa na 50 000 dolarów kanadyjskich.", "Kontrakt z Kanadą opiewa na 50 000 CAD.")]
    [InlineData("Kontrakt opiewa na 50 000 CAD.", "Kontrakt opiewa na 50 000 dolarów kanadyjskich.")]
    [InlineData("Sprzedaż w strefie euro to 12 000 PLN.", "{\"euro_zone_sales\":12000,\"currency\":\"PLN\"}")]
    [InlineData("Sprzedaż w strefie euro to 12 000 PLN.", "| Sprzedaż strefa euro | Waluta |\n|---|---|\n| 12 000 | PLN |")]
    [InlineData("Euro Trade: 2 500 PLN, firma X: 3 000 PLN.",
        "Waluta: PLN\n| Kontrahent | Status | Kwota |\n|---|---|---|\n| Euro Trade | OK | 2 500 |\n| Firma X | NOK | 3 000 |")]
    [InlineData("The UK fee is 200 GBP.", "Invoice currency: EUR (1 000 EUR, 500 EUR). UK fee: 200 pounds.")]
    [InlineData("The box weighs 200 pounds.", "Prices: 1 000 EUR, 500 EUR. Weight: 200 lb.")]
    [InlineData("Druga pozycja kosztuje 200 CAD.", "{\"items\":[{\"amount\":1000,\"currency\":\"EUR\"},{\"amount\":200,\"currency\":\"cad\"}]}")]
    [InlineData("The fee is NZ$100.", "Prices: 1 000 EUR, 500 EUR, 100 NZD.")]
    [InlineData("The fee is ¥100.", "Prices: 1 000 EUR, 500 EUR, 100 CNY.")]
    [InlineData("Opłata to 150 PLN.", "Ceny: 1 000 EUR, 500 EUR, oplata 150 zlotych.")]
    [InlineData("Równowartość to 4 300 PLN.", "{\"text\":\"Waluta dokumentu: PLN\\nKwota obca: 1 000 EUR\\n4 300 — równowartość w złotych\"}")]
    [InlineData("Usługa kosztuje 500 PLN.", "Licencja; 1 000 EUR\nUsługa; 500\nRazem: 4 800 PLN")]
    [InlineData("Wpływ EUR: 15.05.", "Data wpływu w EUR: 2026-05-15. Kwota: 1 000 EUR.")]
    public void Same_currency_in_another_notation_or_no_currency_is_supported(string answer, string source)
    {
        var check = AnswerVerifier.Verify(answer, [source]);

        Assert.True(check.AllSupported, check.Describe());
        Assert.False(check.NothingChecked);
    }

    [Theory]
    [InlineData("Składki ZUS: 1 455,00 PLN (30.11).", "2026-11-30  Składki ZUS  1 455,00")]
    [InlineData("Składki ZUS zapłacono 3.11.", "Zapłacono 3 listopada 2026 r.")]
    [InlineData("Pomiar z 29 grudnia wyniósł 297 cm.", "29.12: 297 cm")]
    [InlineData("Pomiar z 29 grudnia 2026 r. wyniósł 297 cm.", "Odczyty z 2026 r.\n29.12: 297 cm")]
    [InlineData("Nadwyżkę ma wkręt 4×40.", "Wkręt 4x40 | 12 500 | 12 800")]
    [InlineData("Płyta ma 1250x600 mm.", "Płyta 1250 × 600 mm")]
    [InlineData("W tym półroczu oddano 2 310 kWh.", "Oddano do sieci: 2 310 kWh")]
    [InlineData("W zamkniętym półroczu oddano 2 310 kWh.", "Oddano do sieci: 2 310 kWh")]
    [InlineData("Wsparcie 24x7 kosztuje 2 310 zł.", "Całodobowe wsparcie: 2 310 zł")]
    public void Date_without_a_year_dimension_and_current_half_year_are_supported(string answer, string source)
    {
        var check = AnswerVerifier.Verify(answer, [source]);

        Assert.True(check.AllSupported, check.Describe());
    }

    [Theory]
    [InlineData("Składki ZUS: 1 455,00 PLN (29.11).", "2026-11-30  Składki ZUS  1 455,00", "29.11")]
    [InlineData("Pomiar z 28 grudnia wyniósł 297 cm.", "29.12: 297 cm", "28 grudnia")]
    [InlineData("Pomiar z 29 grudnia 2025 r. wyniósł 297 cm.", "Odczyty z 2026 r.\n29.12: 297 cm", "29 grudnia 2025")]
    [InlineData("Płyta ma 1250x800 mm.", "Płyta 1250 × 600 mm", "800")]
    [InlineData("Cena to 30.11 zł.", "Termin: 2026-11-30", "30.11")]
    [InlineData("Wpłata przyszła 15.05.2026.", "{\"year\":2026,\"price\":15.05,\"currency\":\"USD\"}", "15.05.2026")]
    [InlineData("Umowa obowiązuje przez następne półrocze.", "Umowa obowiązuje przez 3 miesiące.", "półrocze")]
    public void Another_date_and_another_dimension_are_not_supported(string answer, string source, string claim)
    {
        var check = AnswerVerifier.Verify(answer, [source]);

        Assert.Equal(claim, Assert.Single(check.Unsupported).Text);
    }
}

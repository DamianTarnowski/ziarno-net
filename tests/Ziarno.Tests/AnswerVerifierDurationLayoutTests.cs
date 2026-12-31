using System.Diagnostics;
using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>Periods in tables, JSON, CSV and abbreviations.</summary>
public sealed class AnswerVerifierDurationLayoutTests
{
    [Theory]
    // Tables and CSV.
    [InlineData("Termin to 14 dni.", "Nazwa,Dni,Kwota\nUmowa A,14,500")]
    [InlineData("Termin to 14 dni.", "Nazwa;Termin (dni);Kwota\nUmowa A;14;500")]
    [InlineData("Termin to 30 dni.", "Dni;Kwota\n14;500\n30;1000")]
    [InlineData("Termin to 30 dni.", "Dni|Kwota\n14|500\n30|1000")]
    [InlineData("Gwarancja trwa 24 miesiące.", "| Lp. | Parametr | Wartość |\n| --- | --- | --- |\n| 1 | Gwarancja (miesiące) | 24 |")]
    [InlineData("Gwarancja trwa 2 lata.", "| Parametr | Wartość | Jednostka |\n| --- | --- | --- |\n| Gwarancja | 24 | miesiące |")]
    [InlineData("Termin dostawy to 14 dni.", "| Parametr | Termin (dni) |\n| --- | --- |\n| Dostawa | 14 roboczych |")]
    [InlineData("Termin płatności to 7 dni.", "| Parametr | Termin (dni) |\n| --- | --- |\n| Płatność | 7 lub 14 |")]
    // Lists.
    [InlineData("Termin płatności to 14 dni.", "Terminy płatności: 7, 14, 30 dni.")]
    [InlineData("Termin płatności to 14 dni.", """{"terminDni":[7,14]}""")]
    // Abbreviated units.
    [InlineData("Okres to 2 lata.", "| Okres (mies.) |\n| --- |\n| 24 |")]
    [InlineData("Okres to 2 lata.", """{"okres_mies": 24}""")]
    [InlineData("Czas to 2 dni.", "| Czas (h) |\n| --- |\n| 48 |")]
    [InlineData("Czas to 1 godzina.", "Czas (min.): 60")]
    [InlineData("Gwarancja trwa 24 miesiące.", "Gwarancja: **24** mies.")]
    [InlineData("Gwarancja trwa 24 miesiące.", "Gwarancja: 24 (dwadzieścia cztery) mies.")]
    [InlineData("Czas reakcji to 8 godzin.", "Czas reakcji: **8** h")]
    [InlineData("Czas reakcji to 8 godzin.", "Czas reakcji: 8 godz")]
    // The unit in its own field.
    [InlineData("Termin to 2 tygodnie.", """{"termin":{"wartosc":14,"jednostka":"dni"}}""")]
    [InlineData("Termin to 2 tygodnie.", """{"unit":"days","value":14}""")]
    // Words in brackets before a qualifier.
    [InlineData("Payment is due within 30 days.", "Payment is due within 30 (thirty) calendar days.")]
    [InlineData("Termin wynosi 2 tygodnie.", "Termin wynosi 14 (czternastu) kolejnych dni.")]
    // Fractions and words after the number.
    [InlineData("Czas trwa 1,5 godziny.", """{"durationHours": 1.5}""")]
    [InlineData("Termin to 14 dni.", """{"terminDni": 14.0}""")]
    [InlineData("Okres to 18 miesięcy.", "| Okres (lata) |\n| --- |\n| 1,5 |")]
    [InlineData("Czas reakcji to 1,5 godziny.", "Czas reakcji (godz.): 1,5")]
    [InlineData("Termin zapłaty to 14 dni.", "Termin zapłaty (dni): 14 od doręczenia.")]
    // Minus sign.
    [InlineData("Zmiana terminu to -2 tygodnie.", "Zmiana terminu: -14 dni.")]
    // A percentage and an article number are not periods.
    [InlineData("Revenue grew 15% year over year.", "Revenue grew 15% YoY.")]
    [InlineData("Przychód wzrósł o 1,5% rok do roku.", "Przychód wzrósł o 1,5% r/r.")]
    [InlineData("Na mocy art. 14b i 14h Ordynacji podatkowej organ ma 30 dni.", "Na mocy art. 14b oraz art. 14h Ordynacji podatkowej organ ma 30 dni.")]
    // A unit without a number.
    [InlineData("Okres wypowiedzenia wynosi 1 miesiąc.", "Obowiązuje miesięczne wypowiedzenie.")]
    [InlineData("Okres wypowiedzenia wynosi 7 dni.", "Strony przewidują tygodniowe wypowiedzenie.")]
    [InlineData("Reakcja następuje w 60 minut.", "Reakcja następuje w ciągu godziny.")]
    [InlineData("Umowa wygasa po 12 miesiącach.", "Umowa wygasa z upływem roku od podpisania.")]
    [InlineData("Wniosek składa się 30 dni przed terminem.", "Wniosek składa się 30 dni przed terminem albo miesiąc przed rozprawą.")]
    // Approximation.
    [InlineData("Umowa trwa około roku.", "Umowa trwa 12 miesięcy.")]
    [InlineData("Termin wynosi ok. 100 dni.", "Termin wynosi 95 dni.")]
    [InlineData("Termin zapłaty kary to 14 dni.", "Termin zapłaty kary: 14")]
    [InlineData("Umowa trwa około roku.", "Umowa trwa 11 miesięcy.")]
    [InlineData("To około 3 miesiące.", "Termin wynosi 100 dni.")]
    // Other layouts from tools and documents.
    [InlineData("Urlop to 26 dni.", "| Liczba dni | Rodzaj |\n| --- | --- |\n| 26 | wypoczynkowy |")]
    [InlineData("Urlop to 26 dni.", """{"rodzaj":"wypoczynkowy","liczbaDni":26}""")]
    [InlineData("Urlop to 26 dni.", "| Dni urlopu | 26 |\n| --- | --- |\n| Stawka | 100 zł |")]
    [InlineData("The notice period is 3 months.", "| Item | Value | Unit |\n|---|---|---|\n| Notice period | 3 | month |")]
    [InlineData("The notice period is 3 months.", "Notice period (months): 3")]
    [InlineData("The warranty is 24 months.", """[{"name":"warranty","value":24,"unit":"month"}]""")]
    [InlineData("The trial lasts 14 days.", """{"plan":"pro","trial_days":14,"price":49}""")]
    [InlineData("Dostawa w 3 dni.", """{"dostawa":3,"koszt":19}""")]
    [InlineData("Limit czasu to 30 minut.", "Limit czasu (min): 30")]
    [InlineData("Czas pracy to 40 godzin.", "Czas pracy w tygodniu: 40")]
    [InlineData("Gwarancja w ofercie B trwa 36 miesięcy.", "| Parametr | Oferta A | Oferta B |\n| --- | --- | --- |\n| Gwarancja (mies.) | 24 | 36 |")]
    [InlineData("Umowa obowiązuje przez 3 miesiące.", "Obowiązuje 3 miesięczne wypowiedzenie.")]
    [InlineData("Termin to 14 dni.", "Termin\n14")]
    [InlineData("Termin to 14 dni.", "Termin\t14")]
    [InlineData("Termin to 30 dni.", "Dni\n14\n30")]
    [InlineData("Termin to 14 dni.", "Umowa\tTermin (dni)\nA\t14")]
    [InlineData("Zapłata w 14 dni.", "Zapłata w terminie 500 zł: 14")]
    [InlineData("Termin skrócono, zmiana to -14 dni.", "Termin skrócono o 14 dni.")]
    public void The_same_period_in_another_layout_is_not_reported(string answer, string source)
    {
        var check = AnswerVerifier.Verify(answer, [source]);

        Assert.True(check.AllSupported, check.Describe());
    }

    [Theory]
    [InlineData("Termin to 500 dni.", "Kwota;Dni\n500;14")]
    [InlineData("Termin to 500 dni.", "Kwota|Dni\n500|14")]
    [InlineData("Zmiana terminu to -14 dni.", "Zmiana terminu: -14 miesięcy.")]
    [InlineData("Zmiana terminu to -14 dni.", "Korekta kwoty: -14 zł. Zmiana terminu: -30 dni.")]
    [InlineData("Okres to 12 lat.", "| Okres (mies.) |\n| --- |\n| 12 |")]
    [InlineData("Okres to 12 dni.", """{"okres_mies": 12}""")]
    [InlineData("Czas to 30 dni.", "Czas (min.): 30")]
    [InlineData("The duration is 2 years.", """{"price_per_month": 24, "duration_months": 12}""")]
    [InlineData("Czas pracy to 2 dni.", """{"stawka_za_godzine": 48, "czas_godziny": 4}""")]
    [InlineData("Czas pracy to 200 godzin.", "| Stawka za godzinę (zł) | Czas pracy (godz.) |\n| --- | --- |\n| 200 | 40 |")]
    [InlineData("Termin to 100 dni.", "Kara za dzień zwłoki: 100. Termin: 14 dni.")]
    [InlineData("Termin to 500 dni.", "Kara za opóźnienie: 500. Termin: 14 dni.")]
    [InlineData("Gwarancja trwa 1200 miesięcy.", "Koszt gwarancji: 1200. Gwarancja: 24 miesiące.")]
    [InlineData("Termin to 100 miesięcy.", "| Opis | Kwota (zł) | Termin (dni) |\n| --- | --- | --- |\n| Abonament miesięczny | 100 | 14 |")]
    [InlineData("Termin to 14 lat.", """{"termin":{"wartosc":14,"jednostka":"dni"}}""")]
    [InlineData("Gwarancja trwa 24 lata.", "| Parametr | Wartość | Jednostka |\n| --- | --- | --- |\n| Gwarancja | 24 | miesiące |")]
    [InlineData("Termin to 7 dni.", """{"page": 7, "limit": 10, "lp": 3, "nr": 5, "terminDni": 14}""")]
    [InlineData("Termin to 3 lata.", """{"page": 7, "limit": 10, "lp": 3, "nr": 5, "terminDni": 14}""")]
    [InlineData("Termin wynosi 14 miesięcy.", "Termin wynosi 14 (czternastu) kolejnych dni.")]
    [InlineData("Payment is due within 7 (seven) business days.", "See art. 7. Payment is due within 30 days.")]
    [InlineData("Umowa trwa ok. 1 roku.", "Umowa trwa 6 miesięcy.")]
    [InlineData("Termin wynosi ok. 10 dni.", "Termin wynosi 5 dni.")]
    [InlineData("Termin wynosi ok. 100 dni.", "Termin wynosi 50 dni.")]
    [InlineData("Czas reakcji to ok. 1 dnia.", "Czas reakcji to 12 godzin.")]
    [InlineData("The contract lasts 15 years.", "Revenue grew 15% year over year. The contract lasts 3 years.")]
    [InlineData("Organ ma 14 godzin.", "Na mocy art. 14b i 14h Ordynacji podatkowej organ ma 30 dni.")]
    [InlineData("Termin dostawy to 7 dni.", "Spotkania odbywają się raz na tydzień. Termin dostawy to 30 dni.")]
    [InlineData("Gwarancja trwa 12 miesięcy.", "W drugim roku od uruchomienia przeprowadza się audyt. Gwarancja trwa 5 lat.")]
    [InlineData("Notice period is 1 month.", "Payment is due at the end of the month after invoicing. Notice period is 3 months.")]
    [InlineData("Okres wypowiedzenia wynosi 1 miesiąc.", "Wypowiedzenie ze skutkiem z upływem miesiąca kalendarzowego. Okres wypowiedzenia wynosi 3 miesiące.")]
    [InlineData("Gwarancja trwa 3 miesiące.", "Wykonawca składa raport kwartalny w terminie 14 dni. Gwarancja trwa 24 miesiące.")]
    [InlineData("Termin to 3 miesiące.", """{"rok":2026,"miesiąc":3}""")]
    [InlineData("Umowa trwa 5 lat.", """{"rok":5,"termin":"14 dni"}""")]
    [InlineData("Dostawa trwa 14 dni.", "Dzień dostawy: 14")]
    [InlineData("Termin to 14 dni.", """{"nazwa":"Cement","wartosc":14,"jednostka":"szt."}""")]
    [InlineData("Termin to 14 dni.", "| Nazwa | Wartość | J.m. |\n| --- | --- | --- |\n| Cement | 14 | szt. |")]
    [InlineData("Zespół pracuje 14 dni.", "Liczba pracowników: 14")]
    [InlineData("Zespół pracuje 14 dni.", """{"liczbaPracownikow":14}""")]
    public void A_number_from_another_field_or_unit_does_not_support_a_period(string answer, string source) =>
        Assert.False(AnswerVerifier.Verify(answer, [source]).AllSupported);

    [Fact]
    public void A_long_line_with_the_same_number_does_not_stop_the_check()
    {
        var source = $$"""{"values":[{{string.Join(',', Enumerable.Repeat("7", 60_000))}}],"terminDni":14}""";
        var watch = Stopwatch.StartNew();

        Assert.False(AnswerVerifier.Verify("Termin to 7 dni.", [source]).AllSupported);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"time {watch.Elapsed}");
    }
}

using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>False alarms found on real model answers, and errors that must still be noticed.</summary>
public sealed class AnswerVerifierMeasuredSignTests
{
    private const string Correction = """
        FAKTURA KORYGUJĄCA nr FK/12/2026 do faktury FV/310/2026
        Po korekcie: 6 szt., brutto 2 214,00 zł
        Różnica: -4 szt., netto -1 200,00 zł, VAT -276,00 zł, brutto -1 476,00 zł
        Kwota do zwrotu nabywcy: 1 476,00 zł
        """;

    private const string Payslip = """
        Premia 1 250,00
        Zaliczka na podatek -687,00
        Potrącenie: zajęcie komornicze -850,00
        Do wypłaty 6 710,39
        """;

    private const string Tool = """{"okres":"2026-11","wynik":-45210.5,"zmianaRokDoRoku":-0.184,"marza":0.0725,"saldoVat":-7420.0}""";

    private const string Freezer = "Alarm włącza się przy -14 °C. Odczyt z 29.12.2026, godz. 06:30: -17,5 °C. Temperatura w korytarzu: 12 °C.";

    private const string Budget = """
        Roboty ziemne: plan 120 000 zł, wykonanie 116 160 zł, odchylenie -3,2%
        Instalacje: plan 210 000 zł, wykonanie 184 000 zł, odchylenie -12,4%
        Rezerwa: plan 60 000 zł, pozostało -8 520 zł
        """;

    private const string CashFlow = """
        Rachunek przepływów pieniężnych (w tys. zł)
        A. Przepływy z działalności operacyjnej 342
        B. Przepływy z działalności inwestycyjnej (1 205)
           w tym zakup maszyn (1 340), sprzedaż samochodu 135
        D. Przepływy razem (253)
        """;

    private const string Stocktaking = "Śruba M8 | 4 200 | 4 137 | -63 | -44,10\nKątownik 50 | 860 | 812 | -48 | -172,80\nRazem różnica: -554,90 zł";

    private const string Vat = "VAT należny 41 236\nVAT naliczony 58 904\nRóżnica -17 668";

    [Theory]
    // Real answers.
    [InlineData(Correction, "Nabywca otrzyma zwrot **1 476,00 zł brutto**, ponieważ zwrócił **4 sztuki towaru**. Kwota obejmuje 1 200,00 zł netto i 276,00 zł VAT.")]
    [InlineData(Correction, "Nabywca dostanie z powrotem **1 476,00 zł**, ponieważ zwrócił 4 sztuki towaru. Kwota obejmuje **1 200,00 zł netto** i **276,00 zł VAT**.")]
    [InlineData(Correction, "Różnica w wartości to -1 200,00 zł netto i -276,00 zł VAT, czyli łącznie -1 476,00 zł brutto (1 200,00 + 276,00).")]
    [InlineData(Correction, "Po zwrocie wartość faktury zmniejszyła się do 2 214,00 zł brutto. Różnica wynosi 1 476,00 zł (1 200,00 zł netto + 276,00 zł VAT).")]
    [InlineData(Payslip, "- Komornik: **850,00 zł**\n- Zaliczka na podatek: **687,00 zł**")]
    [InlineData(Tool, "Firma ma **7 420 zł nadwyżki VAT do odzyskania**.")]
    [InlineData(Tool, "Firma odzyskuje **7 420,00 zł VAT** za listopad 2026 r.")]
    [InlineData(Tool, "Wynik rok do roku spadł o 18,4%.")]
    [InlineData(Tool, "Wynik zmienił się rok do roku o **-18,4%** (wartość `zmianaRokDoRoku`: -0,184).")]
    [InlineData(Freezer, "Ostatni odczyt: -17,5 °C (29.12.2026, godz. 06:30).")]
    [InlineData(Budget, "Instalacje są poniżej planu o 12,4%, a rezerwa jest przekroczona o 8 520 zł.")]
    [InlineData(Budget, "Instalacje: odchylenie -12,4%, w rezerwie pozostało -8 520 zł.")]
    [InlineData(Budget, "Z planowanych 60 000 zł pozostało -8 520 zł, czyli o 8 520 zł za dużo.")]
    [InlineData(CashFlow, "Wypływ netto na inwestycje wyniósł 1 205 tys. zł.")]
    [InlineData(CashFlow, "Spółka wydała na zakup maszyn 1 340 tys. zł, a środki spadły łącznie o 253 tys. zł.")]
    [InlineData(CashFlow, "Przepływy inwestycyjne: (1 205) tys. zł, razem -253 tys. zł.")]
    [InlineData("Różnica brutto: -1 476,00 zł", "Nabywca dostanie z\u00A0powrotem 1 476,00 zł.")]
    // Control set: „szt.” and „proc.” do not end a sentence, „brak” and „kara” speak of a loss, and a calculation shows the direction of a difference.
    [InlineData(Stocktaking, "- niedobór 63 szt. śrub M8: 44,10 zł,\n- niedobór 48 szt. kątowników 50: 172,80 zł.")]
    [InlineData(Stocktaking, "- **Śruba M8:** brak 63 szt. (-44,10 zł)\n- **Kątownik 50:** brak 48 szt. (-172,80 zł)")]
    [InlineData("Marża operacyjna: 4,2%, rok wcześniej 5,9%, zmiana -1,7 pkt proc.", "Marża operacyjna wyniosła 4,2%, o 1,7 pkt proc. mniej niż rok wcześniej.")]
    [InlineData("Kara za opóźnienie (6 dni)   −9 000,00 zł", "Kara wyniosła **9 000,00 zł** za **6 dni opóźnienia**.")]
    [InlineData(Vat, "To nadwyżka VAT naliczonego nad należnym (58 904 − 41 236 = 17 668 zł).")]
    [InlineData("Energia pobrana: 1 842 kWh, oddana: 2 310 kWh\nBilans energii: -468 kWh", "Oddałeś więcej, o 468 kWh. Różnica to 2 310 kWh − 1 842 kWh = 468 kWh.")]
    [InlineData("Wypłata do sejfu: -5 000,00 zł", "Do sejfu wypłacono 5 000,00 zł.")]
    [InlineData("Napływy netto w listopadzie: -12,6 mln zł", "Odpływy netto w listopadzie wyniosły 12,6 mln zł.")]
    // A rounded percentage from a fraction.
    [InlineData(Tool, "Marża wyniosła 7,3%.")]
    public void Real_answer_that_says_the_same_as_the_source_raises_no_alarm(string source, string answer) =>
        Assert.True(AnswerVerifier.Verify(answer, [source]).AllSupported, AnswerVerifier.Verify(answer, [source]).Describe());

    [Theory]
    [InlineData("Uczestnicy (1 205)", "Jest 1 205 uczestników.")]
    [InlineData("Klienci w tysiącach złotych obrotu, sekcja (253)\nObrót w tys. zł: 40", "Sekcja ma numer 253.")]
    [InlineData("Montaż -10% rabatu nie obejmuje", "Montaż: 10% rabatu.")]
    [InlineData("Rachunek przepływów (w tys. zł)\nDane za rok (2025)\nLiczba pracowników (340)\nPrzepływy operacyjne 342", "W 2025 r. pracowało 340 osób, a przepływy operacyjne to 342 tys. zł.")]
    [InlineData("Income statement in thousands\nActive stores (125)\nRevenue 1,500", "The company ran 125 stores.")]
    [InlineData("Urlop: pozostało - 14 dni", "Pozostało 14 dni urlopu.")]
    public void Bracket_or_dash_that_may_be_punctuation_raises_no_alarm(string source, string answer) =>
        Assert.True(AnswerVerifier.Verify(answer, [source]).AllSupported, AnswerVerifier.Verify(answer, [source]).Describe());

    [Theory]
    // A lost minus sign without any word that expresses it.
    [InlineData(Correction, "Wartość netto korekty to 1 200,00 zł.", "1 200,00")]
    [InlineData(Tool, "Wynik listopada to 45 210,50 zł.", "45 210,50")]
    [InlineData(Tool, "Wynik zmienił się o 18,4%.", "18,4%")]
    // A refund in the previous sentence says nothing about an amount that is not its breakdown, or about the next paragraph.
    [InlineData(Correction, "Nabywca otrzyma zwrot 1 476,00 zł. Wartość netto to 1 200,00 zł.", "1 200,00")]
    [InlineData(Correction, "Nabywca otrzyma zwrot 1 476,00 zł.\n\nFaktura obejmuje 1 200,00 zł netto.", "1 200,00")]
    // A plus sign at an amount that the source never gives as positive contradicts the minus sign in the same sentence.
    [InlineData(Correction, "Różnica to -1 200,00 zł netto, czyli +1 200,00 zł na korzyść sprzedawcy.", "1 200,00")]
    // A percentage only from a fraction below one, and a time only as in the source.
    [InlineData(Tool, "Marża wyniosła 72,5%.", "72,5%")]
    [InlineData("Kurs 1,84 zł.", "Wzrost o 184%.", "184%")]
    [InlineData("Opłata 0,99 zł.", "Marża 99%.", "99%")]
    [InlineData("{\"oplata\":0.99}", "Marża 99%.", "99%")]
    [InlineData("{\"inflacjaProc\":0.5}", "Inflacja wyniosła 50%.", "50%")]
    // A minus sign after the name of a result and parentheses in a statement in thousands.
    [InlineData(Budget, "Instalacje: odchylenie 12,4% względem planu.", "12,4%")]
    [InlineData(Budget, "W rezerwie pozostało 8 520 zł.", "8 520")]
    [InlineData(CashFlow, "Przepływy inwestycyjne netto wyniosły 1 205 tys. zł.", "1 205 tys.")]
    [InlineData(CashFlow, "Łączny przepływ w okresie to 253 tys. zł.", "253 tys.")]
    [InlineData("Napływy netto w listopadzie: -12,60 mln zł", "Napływy netto w listopadzie wyniosły 12,60 mln zł.", "12,60 mln")]
    // „W tym okresie” does not break down the previous amount, and a minus sign at another value does not excuse this one.
    [InlineData(Tool, "Rok do roku to spadek o 18,4%. W tym okresie wynik to 45 210,50 zł.", "45 210,50")]
    [InlineData(Correction, "W styczniu było -1 200,00 zł, a w lutym 1 200,00 zł.", "1 200,00")]
    // Words with the same beginning.
    [InlineData("Przechowywać w temperaturze: -18 °C.", "Norma zabrania przechowywania w 18 °C.", "18")]
    [InlineData("Temperatura za wymiennikiem: -14 °C.", "Przy odzysku ciepła jest 14 °C.", "14")]
    [InlineData(Correction, "Brak danych o przyczynie, różnica to 1 200,00 zł netto.", "1 200,00")]
    [InlineData(Stocktaking, "Brakowało śrub 63 szt. Razem różnica to 554,90 zł.", "554,90")]
    [InlineData(Vat, "Różnica to 17 668 zł.", "17 668")]
    [InlineData(Vat, "Różnica to 41 236 + 58 904 = 17 668 zł.", "17 668")]
    [InlineData(Budget, "Odchylenie instalacji wyniosło -12,4%, co oznacza wzrost o 12,4%.", "12,4%")]
    [InlineData(Tool, "Wynik wynosił -45 210,50 zł (obecnie to 45 210,50 zł zysku).", "45 210,50")]
    [InlineData(Tool, "W listopadzie 2026 r. nastąpił spadek. Okres obejmuje wynik 45 210,50 zł.", "45 210,50")]
    [InlineData(Tool, "Wynik wrócił z powrotem do 45 210,50 zł.", "45 210,50")]
    [InlineData("Przepływy (w tys. zł)\n| Pozycja | 2025 | 2024 |\n| Razem | (253) | 410 |", "Przepływy razem w 2025 to 253 tys. zł.", "253 tys.")]
    [InlineData("Przepływy (w tys. zł)\n**Przepływy razem (253)**\nKoniec", "Przepływy razem to 253 tys. zł.", "253 tys.")]
    // A part of a hardware address is not a time.
    [InlineData("Karta 12:34:ab:cd:ef:01", "Awaria była o 12:34.", "12:34")]
    [InlineData(Freezer, "Odczyt z godz. 07:30: -17,5 °C.", "07:30")]
    public void Wrong_sign_percent_or_time_is_still_reported(string source, string answer, string expected) =>
        Assert.Equal(expected, Assert.Single(AnswerVerifier.Verify(answer, [source]).Unsupported).Text);
}

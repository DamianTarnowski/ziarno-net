using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>A period in the answer needs the same length in the source, not only the same digit in the number of a provision.</summary>
public sealed class AnswerVerifierDurationTests
{
    private const string Contract = """
        § 7. Rozwiązanie umowy
        1. Każda ze stron może wypowiedzieć umowę z zachowaniem 14 dni wypowiedzenia, zgodnie z art. 7 ust. 2.
        2. Wykonawca usuwa wady w terminie 3 (trzech) dni roboczych.
        3. Gwarancja trwa 24 miesiące, a rękojmia dwa lata.
        7. Zamawiający płaci w terminie trzydziestu dni od doręczenia faktury.
        """;

    [Theory]
    [InlineData("Umowę można wypowiedzieć w terminie 7 dni.")]
    [InlineData("Umowę można wypowiedzieć w ciągu siedmiu dni.")]
    [InlineData("Obowiązuje siedmiodniowy okres wypowiedzenia.")]
    [InlineData("Obowiązuje 7-dniowy okres wypowiedzenia.")]
    [InlineData("Okres wypowiedzenia to tylko 1 tydzień.")]
    [InlineData("Wady usuwa się w 2 dni.")]
    [InlineData("Gwarancja trwa 3 lata.")]
    [InlineData("Gwarancja trwa 14 miesięcy.")]
    [InlineData("The notice period is seven days.")]
    [InlineData("Płatność w terminie 3–5 dni.")]
    public void A_wrong_period_is_unsupported_although_the_same_digit_is_in_the_source(string answer)
    {
        var check = AnswerVerifier.Verify(answer, [Contract]);

        Assert.False(check.AllSupported);
        Assert.False(check.NothingChecked);
    }

    [Theory]
    [InlineData("Umowę można wypowiedzieć w terminie 14 dni.")]
    [InlineData("Umowę można wypowiedzieć w ciągu czternastu dni.")]
    [InlineData("Umowę można wypowiedzieć z dwutygodniowym okresem wypowiedzenia.")]
    [InlineData("Okres wypowiedzenia to 2 tygodnie.")]
    [InlineData("Wady usuwa się w 3 dni robocze.")]
    [InlineData("Wady usuwa się w ciągu trzech dni.")]
    [InlineData("Gwarancja trwa 2 lata.")]
    [InlineData("Rękojmia trwa 24 miesiące.")]
    [InlineData("Płatność następuje w terminie 30 dni.")]
    [InlineData("Payment is due within thirty days.")]
    [InlineData("Payment is due within 30 days, the notice period is 14 days.")]
    public void The_same_period_is_supported_also_in_words_and_in_another_unit(string answer)
    {
        var check = AnswerVerifier.Verify(answer, [Contract]);

        Assert.True(check.AllSupported, check.Describe());
        Assert.False(check.NothingChecked);
    }

    [Theory]
    [InlineData("Termin to 7 dni.", """{"terminDni":7,"kwota":1200}""")]
    [InlineData("Termin to 7 dni.", "| Termin (dni) | Kara |\n| 7 | 500 zł |")]
    [InlineData("Termin to 7 dni.", "Termin zapłaty (dni): 7")]
    [InlineData("Termin to 7 dni.", "Termin: 7-miu dni roboczych")]
    [InlineData("Termin to 7 dni.", "w terminie siedmiu (7) dni")]
    [InlineData("Termin to 7 dni.", "w terminie 7, 14 lub 21 dni")]
    [InlineData("Termin to 7 dni.", "w terminie od 7 do 14 dni")]
    [InlineData("Termin to 7 dni.", "w terminie tygodnia")]
    [InlineData("Termin to 1 miesiąc.", "w terminie miesiąca od dnia doręczenia")]
    [InlineData("Okres to 6 miesięcy.", "w okresie pół roku")]
    [InlineData("Okres to 6 miesięcy.", "umowa półroczna")]
    [InlineData("Okres to 3 miesiące.", "trzymiesięczny okres wypowiedzenia")]
    [InlineData("Okres to 21 dni.", "w ciągu dwudziestu jeden dni")]
    [InlineData("Reakcja w 48 godzin.", "reakcja w ciągu 2 dni")]
    [InlineData("Reakcja w 8 h.", "czas reakcji: 8 godz.")]
    [InlineData("Within 7 days.", "a 7-day period")]
    [InlineData("Reakcja w 2 doby.", "reakcja w ciągu 48 godzin")]
    [InlineData("Reakcja w 24 godziny.", "reakcja w ciągu doby")]
    [InlineData("Płatne w 3 miesięczne raty.", "Płatne w trzech ratach miesięcznych.")]
    [InlineData("Zmiana terminu to -14 dni.", "Zmiana terminu: -14 dni")]
    [InlineData("**7** dni", "termin: **7 dni**")]
    [InlineData("Prace trwały ok. 1500 godzin.", "Przepracowano 1487 godzin.")]
    [InlineData("Prace trwały 1.250 godzin.", "Przepracowano 1250 godzin.")]
    [InlineData("Umowa trwa 1,5 roku.", "Umowa trwa 18 miesięcy.")]
    [InlineData("Umowa trwa 5 lat.", "Umowa zostaje zawarta na 5 (słownie: pięć) lat.")]
    [InlineData("Within 1 year.", "for a year from delivery")]
    public void The_source_may_write_a_period_in_many_ways(string answer, string source) =>
        Assert.True(AnswerVerifier.Verify(answer, [source]).AllSupported);

    [Theory]
    [InlineData("Termin to 7 dni.", "Zgodnie z art. 5 i 7 termin wynosi 14 dni.")]
    [InlineData("Termin to 7 dni.", "Zamówiono 7 sztuk. Dostawa w 14 dni.")]
    [InlineData("Termin to 7 dni.", "Opłata 7 zł, termin 14 dni.")]
    [InlineData("Termin to 7 dni.", "Termin 7 miesięcy.")]
    [InlineData("Termin to 7 dni.", "6) wykaz osób\n7) termin 14 dni")]
    [InlineData("Termin to 30 dni.", "Zgodnie z art. 30 termin wynosi 14 dni.")]
    [InlineData("Zmiana terminu to -14 dni.", "Termin wynosi 14 dni.")]
    [InlineData("Umowę przedłużono o 14 dni.", "Zmiana terminu: -14 dni")]
    [InlineData("Termin to 7 dni.", "6. Umowa wygasa. 7. Jeżeli strona nie zapłaci, termin wynosi 14 dni.")]
    public void A_reference_or_a_number_with_another_unit_does_not_confirm_a_period(string answer, string source) =>
        Assert.False(AnswerVerifier.Verify(answer, [source]).AllSupported);

    [Theory]
    [InlineData("W 3 roku umowy rośnie czynsz.")]
    [InlineData("Płatne do 5 dnia miesiąca.")]
    [InlineData("Umowa obowiązuje przez jeden rok kalendarzowy.")]
    [InlineData("Umowa ma 5 stron i 3 załączniki.")]
    public void An_ordinal_and_a_plain_small_number_are_still_skipped(string answer)
    {
        var check = AnswerVerifier.Verify(answer, ["Umowa."]);

        Assert.True(check.NothingChecked, check.Describe());
        Assert.True(check.AllSupported);
        Assert.Equal("The answer has no quotes or numbers to check.", check.Describe());
    }

    // The two sets below come from a code review and from a trial on 147 documents (statutes, manuals, court files).
    [Theory]
    [InlineData("Okres to 18 miesięcy.", "w okresie półtora roku")]
    [InlineData("Okres wypowiedzenia to 1 miesiąc.", "z miesięcznym okresem wypowiedzenia")]
    [InlineData("Umowa trwa 12 miesięcy.", "umowa na rok")]
    [InlineData("Termin to 7 dni.", """{"termin":{"wartosc":7,"jednostka":"dni"}}""")]
    [InlineData("Gwarancja trwa 24 miesiące.", """{"gwarancja":24}""")]
    [InlineData("Termin to 30 dni.", "w ciągu 30 kolejnych następujących po sobie dni")]
    [InlineData("Termin wynosi ok. 30 dni.", "Termin wynosi 29 dni.")]
    [InlineData("Obowiązujący termin to 14 dni.", "Korekta: -14 dni. Obowiązujący termin: dwa tygodnie.")]
    [InlineData("Wariant 2 to 14 dni.", "Wariant 2 przewiduje termin 14 dni.")]
    [InlineData("Art. 7 to 14 dni.", "W art. 7 określono termin 14 dni.")]
    [InlineData("Wariant 2 – 14 dni.", "Wariant 2 przewiduje termin 14 dni.")]
    [InlineData("Terminy to 14 i 28 dni.", "Terminy to dwa i cztery tygodnie.")]
    [InlineData("Payment is due within 14 days.", "Payment is due within seven, fourteen, or thirty days.")]
    [InlineData("- Liczba załączników: 3\n- Dni robocze: poniedziałek–piątek", "Liczba załączników: 3 sztuki. Dni robocze: poniedziałek–piątek.")]
    [InlineData("Termin wypowiedzenia: 14 dni.", "Termin wypowiedzenia wynosi 14\ndni od doręczenia.")]
    [InlineData("Zgodnie z art. 1 (ust. 2) dni robocze to poniedziałek–piątek.", "Zgodnie z art. 1 ust. 2 za dni robocze uważa się poniedziałek–piątek.")]
    [InlineData("Przychód w 2H 2025 r. wyniósł 5 mln zł.", "Przychód w II półroczu 2025 r. wyniósł 5 mln zł.")]
    [InlineData("Termin wynosi sto osiemdziesiąt dni.", "Termin wynosi 180 dni.")]
    [InlineData("Termin wynosi 180 dni.", "Termin wynosi sto osiemdziesiąt dni.")]
    [InlineData("Termin wynosi 120 dni.", "Termin wynosi stu dwudziestu dni.")]
    [InlineData("Within 120 days.", "within one hundred and twenty days")]
    [InlineData("Prace trwały 1250 godzin.", "Przepracowano 1.250 godzin.")]
    [InlineData("The reporting period is 6 months.", "The reporting period is 2 quarters.")]
    [InlineData("Obowiązuje 12-godzinny dyżur.", "Obowiązuje dwunastogodzinny dyżur.")]
    [InlineData("Response time is 2 business days.", "Response time is 2 consecutive business days.")]
    [InlineData("Termin zapłaty to 14 dni.", "Obowiązuje 14 dniowy termin zapłaty.")]
    [InlineData("W I półroczu 2026 r. przychód wyniósł 5 mln zł.", "Przychód w I połowie 2026 r. wyniósł 5 mln zł.")]
    [InlineData("Gwarancja trwa 24 miesiące.", "Gwarancja: 24 mies.")]
    [InlineData("Gwarancja trwa dwa lata.", "Gwarancja: 24 mies.")]
    [InlineData("Rachunek 61109010140000071219812874 dni", "Rachunek 61109010140000071219812874 dni")]
    [InlineData("Umowę skrócono o 14 dni.", "Umowę skrócono: -14 dni.")]
    [InlineData("Termin wypowiedzenia to 14 dni.", "Termin wypowiedzenia: 14")]
    [InlineData("Urlop wynosi 26 dni.", "Liczba dni urlopu\n26")]
    [InlineData("Termin to 7 dni.", "7")]
    [InlineData("Umowa trwa 30 miesięcy.", "umowa na dwa i pół roku")]
    [InlineData("Termin dostawy to 14 dni.", "Lieferfrist: 14 Tage")]
    [InlineData("Termin to 14 dni.", "Lp.|Dni|Kwota\n1|14|500")]
    [InlineData("Umowę wypowiada się 14 dni przed końcem.", "Każda ze stron 14 dni przed końcem umowy może ją wypowiedzieć.")]
    [InlineData("Prace trwały ok. 1500 godzin.", "Przepracowano 1487 godzin.")]
    public void The_same_period_written_differently_raises_no_alarm(string answer, string source)
    {
        var check = AnswerVerifier.Verify(answer, [source]);

        Assert.True(check.AllSupported, check.Describe());
    }

    [Theory]
    [InlineData("Okres to 12 miesięcy.", "w okresie pół roku")]
    [InlineData("Okres to 12 miesięcy.", "w okresie półtora roku")]
    [InlineData("Wady usuwa się w 24 godziny.", "Umowa z dnia 10.03.2026 r. Wady usuwa się w 14 dni.")]
    [InlineData("Wypowiedzenie trwa 3 miesiące.", "Raport za II kwartał 2026. Wypowiedzenie trwa 14 dni.")]
    [InlineData("Termin dostawy to 7 dni.", "Spotkania raz w tygodniu. Termin dostawy to 30 dni.")]
    [InlineData("Umowa trwa 12 miesięcy.", "Budżet w roku 2025. Umowa trwa 3 lata.")]
    [InlineData("Termin to 7 lat.", "| Termin (dni) | Kara |\n| 7 | 500 zł |")]
    [InlineData("Termin to 7 miesięcy.", """{"terminDni":7,"kwota":1200}""")]
    [InlineData("Termin dostawy wynosi 14 dni.", "Zamówiono 14 sztuk. Termin dostawy wynosi 30 dni.")]
    [InlineData("Wypowiedzenie: 15 dni.", "Czynsz płatny do 15 dnia miesiąca. Wypowiedzenie: 30 dni.")]
    [InlineData("Termin dostawy: 2 dni.", "Liczba egzemplarzy: 2. Termin dostawy: 14 dni.")]
    [InlineData("Termin wynosi 7 dni.", "Opis w artykule 7. Termin wynosi 14 dni.")]
    [InlineData("Notice period is 7 days.", "See sec. 7. Notice period is 30 days.")]
    [InlineData("Termin wynosi ok. 7 dni.", "Termin wynosi 14 dni.")]
    [InlineData("Termin wynosi ok. 30 dni.", "Zgodnie z art. 30 termin wynosi 14 dni.")]
    [InlineData("Umowę przedłużono o czternaście dni.", "Zmiana terminu: -14 dni.")]
    [InlineData("Umowę przedłużono o 7 dni.", "Zmiana terminu: -7 dni.")]
    [InlineData("Termin wypowiedzenia wynosi 7 dni.", "Zgodnie z § 7, 14 dni wynosi termin wypowiedzenia.")]
    [InlineData("Termin wynosi 7 dni.", "Pkt 7 – 14 dni na usunięcie wad.")]
    [InlineData("Terminy wynoszą 7 i 14 dni.", "Termin wynosi 14 dni.")]
    [InlineData("Termin to **7** lub **14** dni.", "Termin wynosi 14 dni.")]
    [InlineData("Termin wypowiedzenia: 7 dni.", "Załącznik nr 7\nDni ustawowo wolne od pracy.\nTermin wypowiedzenia: 14 dni.")]
    [InlineData("Termin: 7 dni.", "Zgodnie z art. 1 (ust. 7) dni robocze to poniedziałek–piątek. Termin: 14 dni.")]
    [InlineData("Organ ma 14 godzin.", "Na mocy art. 14h Ordynacji podatkowej organ ma 30 dni.")]
    [InlineData("Termin wynosi 80 dni.", "Termin wynosi sto osiemdziesiąt dni.")]
    [InlineData("Prace trwały 1.250 godzin.", "Opłata wynosi 1250 zł. Przepracowano 500 godzin.")]
    [InlineData("Obowiązuje 2-godzinny czas reakcji.", "Czas reakcji to 8 godzin.")]
    [InlineData("Termin wynosi 6 miesięcy.", "W I półroczu 2026 r. termin wynosi 14 dni.")]
    [InlineData("Dostawa w 3 miesiące.", "Płatne w 3 miesięczne raty. Dostawa w 14 dni.")]
    [InlineData("Płatność nastąpi w 2 dni.", "Wiadomość 2\n\nPłatność nastąpi w 14 dni.")]
    [InlineData("Termin: 14 dni.", "Sygnatura akt: I C 14/26. Termin: 30 dni.")]
    [InlineData("Termin: 2 dni.", "| Lp. | Wierzyciel |\n| 2 | Firma B |\n\nTermin: 14 dni.")]
    [InlineData("Najpóźniej w 24 godziny.", "W terminie do dnia wejścia w życie przepisów, najpóźniej w 14 dni.")]
    [InlineData("Termin: 1 miesiąc.", "Przychód w roku 2025. Termin: 14 dni, liczony od końca miesiąca.")]
    public void A_different_period_is_not_confirmed_by_an_unrelated_number_or_unit(string answer, string source) =>
        Assert.False(AnswerVerifier.Verify(answer, [source]).AllSupported);

    [Fact]
    public void Rounding_of_periods_can_be_turned_off()
    {
        var check = AnswerVerifier.Verify("Prace trwały ok. 1500 godzin.", ["Przepracowano 1487 godzin."]);

        Assert.True(Assert.Single(check.Claims).Approximate);
        Assert.False(AnswerVerifier.Verify("Prace trwały ok. 1500 godzin.", ["Przepracowano 1487 godzin."], new() { AllowRounding = false }).AllSupported);
    }

    [Fact]
    public void A_claim_gives_the_number_with_its_unit()
    {
        const string Answer = "Termin to 7 dni, a potem siedem tygodni.";
        var check = AnswerVerifier.Verify(Answer, ["Termin: 14 dni."]);

        Assert.Equal(["7 dni", "siedem tygodni"], check.Unsupported.Select(c => c.Text));
        Assert.All(check.Claims, c => Assert.Equal(c.Text, Answer.Substring(c.Start, c.Text.Length)));
    }
}

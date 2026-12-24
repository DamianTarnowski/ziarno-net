using Ziarno.Extraction;
using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>
/// <see cref="AnswerVerifier"/>: Polish and English number formats, dates and times as separate claims (parts of dates do not confirm
/// numbers), hyphenated line breaks and Markdown markers in quotes, quotes joined with an ellipsis, a document with pages, extracted
/// values in the quoted fragment (the source of truth is the document, not the model's quote) and the option that scopes numbers in
/// a sentence with a quote. Every case goes both ways: confirmation of what is there, and no confirmation for a changed value
/// (false alarm and false confirmation).
/// </summary>
public sealed class AnswerVerifierFormatsAndPagesTests
{
    private static bool Supported(string answer, string source, AnswerVerifierOptions? options = null) =>
        AnswerVerifier.Verify(answer, [source], options ?? new AnswerVerifierOptions { IgnoreSmallIntegers = false }).AllSupported;

    private static Claim Single(string answer, string source) =>
        Assert.Single(AnswerVerifier.Verify(answer, [source]).Claims);

    // ---------- Numbers: Polish and English formats ----------

    [Theory]
    [InlineData("Wadium 10000 zł.", "Wadium w wysokości 10 000,00 zł.")]
    [InlineData("Wadium 10 000 zł.", "wadium 10.000 zł")]
    [InlineData("Kwota 1234567,89 PLN.", "kwota 1 234 567,89 PLN")]
    [InlineData("Moc 100 kW.", "moc 100kW (instalacja)")]
    [InlineData("Zabezpieczenie 5% ceny.", "zabezpieczenie 5% ceny")]
    [InlineData("Kara 0,2% dziennie.", "kara 0,2 % za każdy dzień")]
    [InlineData("Termin 30 dni.", "termin 30 dni")]
    [InlineData("Sprawność 21,5%.", "moduły o mocy min. 450 Wp i sprawności 21,5%")]
    [InlineData("Moc farmy 1,5 MWp.", "Budowa farmy o mocy 1,5MWp.")]
    [InlineData("Wartość 12 500 EUR.", "Wartość 12,500.00 EUR.")]
    [InlineData("Wartość 12500,00 EUR.", "Wartość 12,500.00 EUR.")]
    [InlineData("Budżet 1234567 zł.", "Budget: 1,234,567 PLN.")]
    [InlineData("Wadium 45 000 zł.", "wadium 45.000 zł")]
    [InlineData("Kurs 45,0.", "wadium 45.000 zł")]   // "45.000" can be a fraction in JSON, so both values count
    [InlineData("Kwota 12 500 zł.", "Kwota 12,500 zł.")]   // one group after a comma: 12.5 in Polish, 12500 in English
    public void Number_format_in_the_source_is_matched_by_value(string answer, string source) =>
        Assert.True(Supported(answer, source), $"{answer} against „{source}”");

    [Theory]
    [InlineData("Kara 1% dziennie.", "Kara umowna w wysokości 0,1% wynagrodzenia za każdy dzień zwłoki.")]
    [InlineData("Wadium 100000 zł.", "Wadium w wysokości 10 000,00 zł.")]
    [InlineData("Wartość 12,5 EUR.", "Wartość 12,500.00 EUR.")]   // "12,500.00" must not be read as 12.5, which would be a false confirmation
    [InlineData("Budżet 1,234 zł.", "Budget: 1,234,567 PLN.")]
    [InlineData("Moc 150 kW.", "moc 100kW (instalacja)")]
    [InlineData("Moc 1500 kWp.", "Budowa farmy o mocy 1,5 MWp.")]   // units are not converted (MW to kW); that is a decision of the domain
    public void Changed_number_is_unsupported(string answer, string source) =>
        Assert.False(Supported(answer, source), $"{answer} against „{source}”");

    [Fact]
    public void English_format_with_a_decimal_point_keeps_the_thousands()
    {
        // Reading "12,500.00" as 12.5 (dropping ".00") would make the amount 12 500 a false alarm.
        var claim = Single("Wartość zamówienia: 12 500 EUR.", "Wartość 12,500.00 EUR.");

        Assert.True(claim.Supported);
        Assert.False(claim.Approximate);
    }

    // ---------- Dates and times ----------

    [Theory]
    [InlineData("termin składania ofert: 24.11.2026 r. godz. 10:00")]
    [InlineData("do dnia 24 listopada 2026 r.")]
    [InlineData("2026-11-24T10:00")]
    [InlineData("24-11-2026")]
    [InlineData("24/11/2026")]
    public void Date_in_any_format_of_the_source(string source)
    {
        foreach (var answer in new[] { "Oferty do 24.11.2026 r.", "Oferty do 2026-11-24.", "Oferty do 24 listopada 2026 r." })
        {
            var claim = Single(answer, source);
            Assert.True(claim.Supported, $"{answer} against „{source}”");
            Assert.Equal(new DateOnly(2026, 11, 24), claim.Date);
        }
    }

    [Theory]
    [InlineData("Oferty do 25.11.2026 r.", "termin 24.11.2026")]
    [InlineData("Oferty do 24.12.2026 r.", "termin 24.11.2026")]
    [InlineData("Oferty do 2026-11-18.", "Termin składania ofert: 2026-11-16 11:30")]
    [InlineData("Oferty do 13.11.2026 r.", "Pozycji 13, rozdział 11, rok budżetowy 2026.")]   // numbers scattered over the source are not a date
    public void Different_date_is_unsupported(string answer, string source) =>
        Assert.False(Single(answer, source).Supported, $"{answer} against „{source}”");

    [Theory]
    [InlineData("Kara 13% wartości.", "Termin: 13.11.2026 r.")]
    [InlineData("Wymagane 11 referencji.", "Termin: 13.11.2026 r.")]
    [InlineData("Kara 10% wartości.", "Termin: 2026-11-16 10:00")]   // parts of a date and time
    [InlineData("Zwrot w 30 dni.", "Otwarcie ofert o 11:30.")]
    [InlineData("Wadium 14 tys. zł.", "Ustawa z dnia 14 lipca 2023 r.")]
    public void Parts_of_dates_and_times_do_not_confirm_numbers(string answer, string source) =>
        Assert.False(Supported(answer, source), $"{answer} against „{source}”");

    [Theory]
    [InlineData("Umowę zawarto w 2023 r.", "Ustawa z dnia 14 lipca 2023 r.")]
    [InlineData("Realizacja w 2027 roku.", "Termin realizacji: do 30.06.2027 r.")]
    public void Year_of_a_source_date_confirms_a_year_in_the_answer(string answer, string source) =>
        Assert.True(Supported(answer, source), $"{answer} against „{source}”");

    [Fact]
    public void Year_of_a_date_does_not_confirm_an_amount()
    {
        Assert.False(Supported("Wadium 2026 zł.", "Termin: 13.11.2026 r."));
        Assert.False(Supported("Udział 2026%.", "Termin: 13.11.2026 r."));
    }

    [Fact]
    public void Time_and_date_as_in_the_source()
    {
        const string source = "8.1.) Termin składania ofert: 2026-11-16 11:30";

        Assert.True(Supported("Oferty do 2026-11-16 o 11:30, 1 oferta.", source, new AnswerVerifierOptions()));
        Assert.False(Supported("Oferty do 2026-11-16 o 12:30.", source));
    }

    [Fact]
    public void Date_without_a_year_matches_day_and_month()
    {
        Assert.True(Single("Oferty składa się do 24 listopada.", "Termin: 24.11.2026 r.").Supported);
        Assert.False(Single("Oferty składa się do 25 listopada.", "Termin: 24.11.2026 r.").Supported);
    }

    [Fact]
    public void Impossible_date_in_the_source_is_not_a_date()
    {
        Assert.False(Single("Termin 28.02.2026 r.", "termin 31.02.2026").Supported);
    }

    // ---------- Quotes: hyphenated line breaks, Markdown, ellipsis ----------

    [Fact]
    public void Hyphenated_line_break_and_Markdown_in_the_source_do_not_break_a_quote()
    {
        const string page = "Wykonawca wniesie wadium w kwo-\ncie „10 000,00 zł”  | przed upływem |\n terminu składania ofert.";

        Assert.True(AnswerVerifier.VerifyEvidence("wniesie wadium w kwocie \"10 000,00 zł\" przed upływem terminu składania ofert",
            [new("kwota", 10000m)], [new SourcePage(1, page)]).Verified);
        Assert.True(Supported("„wniesienia zabezpie-czenia należytego wykonania umowy”",
            "Zamawiający wymaga wniesienia zabezpie-\r\nczenia należytego wykonania umowy w wysokości 5% ceny."));
        Assert.True(Supported("„termin składania ofert”", "**Termin składania** ofert upływa 24.11.2026."));
        Assert.False(Supported("„wniesie wadium w kwocie 20 000,00 zł”", page));
    }

    [Fact]
    public void Quote_joined_with_an_ellipsis_needs_its_parts_in_order()
    {
        const string notice = "Wadium w wysokości 10 000,00 zł należy wnieść przed upływem terminu składania ofert.";

        Assert.True(Supported("„Wadium w wysokości 10 000,00 zł … przed upływem terminu składania ofert”", notice));
        Assert.True(Supported("„[...] Wadium w wysokości 10 000,00 zł”", notice));
        Assert.False(Supported("„przed upływem terminu składania ofert … Wadium w wysokości 10 000,00 zł”", notice));
    }

    [Fact]
    public void Quote_joined_from_distant_places_is_rejected_only_with_a_limit()
    {
        var source = "Zamawiający nie wymaga wadium w części 2. " + new string('x', 2000) + " Kara umowna 500 000 zł.";
        const string answer = "„Zamawiający nie wymaga … Kara umowna 500 000 zł”";
        var limited = new AnswerVerifierOptions { MaxQuoteSpan = 800 };

        Assert.True(Assert.Single(AnswerVerifier.Verify(answer, [source]).Claims, c => c.Kind == ClaimKind.Quote).Supported);   // no limit by default
        Assert.False(Assert.Single(AnswerVerifier.Verify(answer, [source], limited).Claims, c => c.Kind == ClaimKind.Quote).Supported);
        Assert.True(Assert.Single(AnswerVerifier.Verify("„Zamawiający nie wymaga … w części 2”", [source], limited).Claims).Supported);
    }

    // ---------- Document with pages ----------

    private static readonly SourcePage[] Swz =
    [
        new(1, "Specyfikacja warunków zamówienia. Znak sprawy IF.271.75.2026."),
        new(2, "Rozdział XII. Wadium. Wykonawca jest zobowiązany wnieść wadium w wysokości 50 000,00 zł przed upływem terminu składania ofert."),
        new(3, "Rozdział XVIII. Kryteria oceny ofert: cena – 60%, okres gwarancji – 40%. Ofertę należy złożyć do dnia 24.11.2026 r. do godz. 10:00."),
    ];

    [Fact]
    public void Pages_of_the_claims_in_an_answer()
    {
        var check = AnswerVerifier.VerifyPages("Wadium wynosi 50 000 zł, a oferty składa się do 24.11.2026 r.: „Kryteria oceny ofert: cena – 60%”.", Swz);

        Assert.True(check.AllSupported, check.Describe());
        Assert.Equal(2, check.Claims.Single(c => c.Text == "50 000").Page);
        Assert.Equal(3, check.Claims.Single(c => c.Date is not null).Page);
        Assert.Equal(3, check.Claims.Single(c => c.Kind == ClaimKind.Quote).Page);
    }

    [Fact]
    public void Pages_from_number_and_text_pairs_in_one_line()
    {
        // Like the result of a reader that returns pages: a (number, text) pair converts to SourcePage.
        var odczyt = new[] { (Number: 7, Text: "Wadium 15 000 zł."), (Number: 8, Text: "Termin 24.11.2026.") };
        SourcePage[] strony = [.. odczyt.Select(p => (p.Number, p.Text))];

        Assert.Equal(8, Assert.Single(AnswerVerifier.VerifyPages("Termin 24.11.2026 r.", strony).Claims).Page);
    }

    [Fact]
    public void Quote_across_a_page_boundary()
    {
        var check = AnswerVerifier.VerifyEvidence("przed upływem terminu składania ofert. Rozdział XVIII. Kryteria oceny ofert", [], Swz, statedPage: 2);

        Assert.True(check.Quote.Found);
        Assert.Equal(2, check.Quote.Page);
        Assert.Equal(3, check.Quote.LastPage);
        Assert.True(check.Quote.OnStatedPage);
    }

    [Fact]
    public void Quote_and_amount_on_the_page_stated_by_the_model()
    {
        var check = AnswerVerifier.VerifyEvidence("Wykonawca jest zobowiązany wnieść wadium w wysokości 50 000,00 zł", [new("kwota", 50000m)], Swz, statedPage: 2);

        Assert.True(check.Verified);
        Assert.True(check.Quote.OnStatedPage);
        Assert.Equal(new EvidenceValueCheck(new("kwota", 50000m), EvidenceLocation.InQuote, 2), Assert.Single(check.Values));
    }

    [Fact]
    public void Quote_on_another_page_gets_the_corrected_page()
    {
        var check = AnswerVerifier.VerifyEvidence("wnieść wadium w wysokości 50 000,00 zł", [new("kwota", 50000m)], Swz, statedPage: 3);

        Assert.True(check.Quote.Found);
        Assert.Equal(2, check.Quote.Page);
        Assert.False(check.Quote.OnStatedPage);
        Assert.True(check.Verified);
        var issue = Assert.Single(ExtractionChecks.Evidence("wadium", "wnieść wadium w wysokości 50 000,00 zł", [new("kwota", 50000m)], Swz, statedPage: 3));
        Assert.Equal(IssueLevel.Info, issue.Level);
        Assert.Contains("page 2", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Amount_outside_the_document_and_an_invented_quote()
    {
        var wrong = AnswerVerifier.VerifyEvidence("wnieść wadium w wysokości 50 000,00 zł", [new("kwota", 5000m)], Swz, statedPage: 2);
        Assert.Equal(EvidenceLocation.Missing, Assert.Single(wrong.Values).Location);
        Assert.False(wrong.Verified);

        var invented = AnswerVerifier.VerifyEvidence("Wadium należy wnieść przelewem na rachunek bankowy zamawiającego", [], Swz, statedPage: 2);
        Assert.False(invented.Quote.Found);
        Assert.Null(invented.Quote.Page);
        Assert.Contains(ExtractionChecks.Evidence("wadium", "Wadium należy wnieść przelewem na rachunek bankowy zamawiającego", [], Swz, 2),
            i => i.Level == IssueLevel.Error && i.Field == "wadium.quote");
    }

    [Fact]
    public void Date_and_percentage_in_a_quote_with_an_ellipsis()
    {
        var term = AnswerVerifier.VerifyEvidence("Ofertę należy złożyć do dnia 24.11.2026 r.", [new("termin", Date: new DateOnly(2026, 11, 24))], Swz, 3);
        var criterion = AnswerVerifier.VerifyEvidence("Kryteria oceny ofert: cena – 60% … okres gwarancji", [new("waga", 60m)], Swz, 3);

        Assert.True(term.Verified);
        Assert.True(criterion.Verified);
    }

    /// <summary>
    /// A number that is only in the text of the model's quote must not confirm a row. The part "… 999" has no letters, so it does not point
    /// to a place in the document; the number 999 is not in the quoted fragment of the document, so it is unsupported even though it is in
    /// the model's quote.
    /// </summary>
    [Fact]
    public void Number_only_in_the_model_quote_does_not_confirm_a_row()
    {
        SourcePage[] pages =
        [
            new(1, "Zamawiający wymaga wniesienia zabezpie-\r\nczenia należytego wykonania umowy w wysokości 5% ceny oferty brutto."),
            new(2, "Kryterium: CENA 80 % 80,00 pkt. Liczba punktów w kryterium „CENA” zostanie obliczona według wzoru: najniższa cena\n"
                + "oferty spośród ofert niepodlegających odrzuceniu / cena oferty badanej x 80 pkt."),
            new(3, "Kara umowna w wysokości 0,1% wynagrodzenia za każdy dzień zwłoki. Strona 999."),
        ];

        var bond = AnswerVerifier.VerifyEvidence("wniesienia zabezpie-czenia należytego wykonania umowy w wysokości 5% ceny oferty brutto", [new("procent", 5m)], pages, 1);
        Assert.True(bond.Verified);

        var price = AnswerVerifier.VerifyEvidence(
            "CENA 80 % 80,00 pkt … Liczba punktów w kryterium „CENA” zostanie obliczona według wzoru: najniższa cena oferty spośród ofert",
            [new("waga", 80m)], pages, 2);
        Assert.True(price.Verified);

        var invented = AnswerVerifier.VerifyEvidence("wniesienia zabezpieczenia należytego wykonania umowy … 999", [new("procent", 999m)], pages, 1);
        Assert.True(invented.Quote.Found);
        Assert.Equal(EvidenceLocation.InSource, Assert.Single(invented.Values).Location);   // 999 only as the number of page 3
        Assert.False(invented.Verified);

        var penalty = AnswerVerifier.VerifyEvidence("Kara umowna w wysokości 0,1% wynagrodzenia", [new("stawka", 1m)], pages, 3);
        Assert.Equal(EvidenceLocation.Missing, Assert.Single(penalty.Values).Location);   // "0,1" is not 1
    }

    /// <summary>
    /// Cost estimate: a price counts as found in the quote only when it is in the quoted row of the offer; the same price in the item
    /// catalog (given to the model next to the offer) does not confirm it.
    /// </summary>
    [Fact]
    public void Price_must_be_in_the_quoted_row_of_the_offer()
    {
        SourcePage[] offer =
        [
            new(1, "OFERTA nr 17/2026\n| Kod | Nazwa | Cena netto |\n| KAB-01 | Kabel YDY 3x2,5 | 4,20 zł/m |\n| GN-02 | Gniazdo podwójne | 18,90 zł/szt |"),
            new(2, "Katalog pozycji kosztorysu: KAB-01 Kabel YDY 3x2,5 — cena katalogowa 4,35 zł/m; GN-02 Gniazdo podwójne — 18,90 zł/szt."),
        ];

        var good = AnswerVerifier.VerifyEvidence("KAB-01 | Kabel YDY 3x2,5 | 4,20 zł/m", [new("cena", 4.20m)], offer, 1);
        var catalogPrice = AnswerVerifier.VerifyEvidence("KAB-01 | Kabel YDY 3x2,5 | 4,20 zł/m", [new("cena", 4.35m)], offer, 1);

        Assert.True(good.Verified);
        Assert.Equal(EvidenceLocation.InSource, Assert.Single(catalogPrice.Values).Location);
        var warning = Assert.Single(ExtractionChecks.Evidence("pozycje[0]", "KAB-01 | Kabel YDY 3x2,5 | 4,20 zł/m", [new("cena", 4.35m)], offer, 1));
        Assert.Equal(IssueLevel.Warning, warning.Level);
        Assert.Equal("pozycje[0].cena", warning.Field);
        Assert.Empty(ExtractionChecks.Evidence("pozycje[0]", "KAB-01 | Kabel YDY 3x2,5 | 4,20 zł/m", [new("cena", 4.35m)], offer, 1, EvidenceScope.Document));
    }

    // ---------- Edge cases ----------

    [Fact]
    public void Amount_with_one_group_after_a_comma_is_not_skipped_as_a_small_number()
    {
        // "5,000" is 5 in Polish and 5000 in English; it is not skipped as a "small number" (without a source it is unsupported, not
        // "everything supported").
        var check = AnswerVerifier.Verify("Cena wynosi 5,000 USD.", [""]);
        Assert.False(check.AllSupported);
        Assert.True(AnswerVerifier.Verify("Cena wynosi 5,000 USD.", ["Cena: 5000 USD."]).AllSupported);
    }

    [Fact]
    public void Thousands_space_with_a_decimal_point()
    {
        Assert.True(Supported("Kwota wynosi 12 500.75 zł.", "Kwota wynosi 12 500,75 zł."));
        Assert.False(Supported("Kwota wynosi 12 500.75 zł.", "Kwota wynosi 12 500,00 zł."));
    }

    [Fact]
    public void Amount_with_the_tys_abbreviation_in_the_quoted_fragment()
    {
        SourcePage[] page = [new(1, "Wadium wynosi 50 tys. zł i należy je wnieść przed terminem.")];

        Assert.True(AnswerVerifier.VerifyEvidence("Wadium wynosi 50 tys.", [new("wadium", 50_000m)], page).Verified);
        Assert.True(AnswerVerifier.Verify("Umowa: „Wadium wynosi 50 tys.”.", [page[0].Text], new AnswerVerifierOptions { NumbersInQuotedFragment = true }).AllSupported);
    }

    [Fact]
    public void Quote_with_an_ellipsis_at_the_second_occurrence_of_its_first_part()
    {
        SourcePage[] pages = [new(1, "Zamawiający wymaga złożenia oferty. " + new string('x', 1000) + " Zamawiający wymaga wniesienia wadium w kwocie 50 000 zł.")];

        var check = AnswerVerifier.VerifyEvidence("Zamawiający wymaga … w kwocie 50 000 zł", [new("wadium", 50_000m)], pages);

        Assert.True(check.Verified);
    }

    [Fact]
    public void Quote_from_the_stated_page_to_the_next_goes_before_an_earlier_occurrence()
    {
        SourcePage[] pages =
        [
            new(1, "Wykonawca wnosi wadium. Treść ogólna."),
            new(2, "Rozdział XII. Wykonawca wnosi wadium"),
            new(3, "w wysokości 50 000,00 zł przed upływem terminu."),
        ];

        var check = AnswerVerifier.VerifyEvidence("Wykonawca wnosi wadium w wysokości 50 000,00 zł", [new("kwota", 50_000m)], pages, statedPage: 2);

        Assert.Equal(2, check.Quote.Page);
        Assert.Equal(3, check.Quote.LastPage);
        Assert.True(check.Verified);
    }

    [Fact]
    public void Date_range_and_year_month_day_format_with_dots()
    {
        const string source = "Okres realizacji: 01.11.2026-30.11.2026, odbiór 2026.12.15, rozliczenie 2026-12-01/2026-12-31.";

        Assert.True(Single("Koniec okresu: 30 listopada 2026 r.", source).Supported);
        Assert.True(Single("Odbiór 15.12.2026.", source).Supported);
        Assert.True(Single("Rozliczenie do 31.12.2026.", source).Supported);
        Assert.False(Supported("Dostawa 30 szt.", source));
        Assert.False(Supported("Rabat 11%.", source));
    }

    [Fact]
    public void Year_before_a_word_that_starts_like_a_unit()
    {
        Assert.True(Supported("W 2026 złożono wniosek.", "Data wpływu: 24.11.2026"));
        Assert.True(Supported("W 2026 kwota wzrosła.", "Data wpływu: 24.11.2026"));
        Assert.False(Supported("Moc 2000 kWp.", "Data: 15.05.2000"));
        Assert.False(Supported("Kwota 2000 GBP.", "Data: 15.05.2000"));
        Assert.False(Supported("Kwota 2000 $.", "Data: 15.05.2000"));
        Assert.True(Supported("W 2026 $500 wpłacono.", "Data wpływu: 24.11.2026, kwota $500"));   // the symbol belongs to the next number
        Assert.False(AnswerVerifier.Verify("Kwota 2026 [1] zł.", ["Data wpływu: 24.11.2026"]).AllSupported);
    }

    [Theory]
    [InlineData("Kwota £2000.", false)]
    [InlineData("Kwota $ 2000.", false)]
    [InlineData("Kwota EUR 2000.", false)]
    [InlineData("Kwota US$2000.", false)]
    [InlineData("Kwota €-2000.", false)]
    [InlineData("Dopłacono 500 £2000.", false)]
    // The currency is the unit of the number before it, a word, or another cell of a table.
    [InlineData("Wpłacono 500 EUR 2000 r.", true)]
    [InlineData("Wpłacono 5 tys. zł 2000 roku.", true)]
    [InlineData("Kredyt w CHF 2000 r.", true)]
    [InlineData("Mistrzostwa Euro 2000.", true)]
    [InlineData("EUR\t2000", true)]
    [InlineData("| EUR | 2000 |", true)]
    [InlineData("W 2000 zapłacono £500.", true)]
    public void Currency_in_front_of_a_number_makes_it_an_amount(string answer, bool supported) =>
        Assert.Equal(supported, Supported(answer, "Data: 15.05.2000, kwoty 500 i 5000."));

    [Fact]
    public void Year_and_table_scale_in_extracted_values()
    {
        Assert.Equal(EvidenceLocation.InQuote,
            Assert.Single(AnswerVerifier.VerifyEvidence("Umowę zawarto 24.11.2026", [new("rok", 2026m)], [new(1, "Umowę zawarto 24.11.2026 r.")]).Values).Location);
        Assert.Equal(EvidenceLocation.InQuote,
            Assert.Single(AnswerVerifier.VerifyEvidence("Przychody (w tys. zł): 1 520", [new("przychody", 1_520_000m)], [new(1, "Przychody (w tys. zł): 1 520.")]).Values).Location);
    }

    [Fact]
    public void Table_scale_applies_on_its_own_page()
    {
        SourcePage[] pages = [new(1, "Termin wykonania: 14 dni."), new(2, "Tabela przychodów (w tys. zł): 500.")];

        Assert.False(AnswerVerifier.VerifyPages("Wadium wynosi 14 000 zł.", pages).AllSupported);
        var scaled = Assert.Single(AnswerVerifier.VerifyPages("Przychody 500 000 zł.", pages).Claims);
        Assert.True(scaled.Supported);
        Assert.Equal(2, scaled.Page);
    }

    [Fact]
    public void Dash_between_words_is_not_a_hyphenated_line_break()
    {
        Assert.True(Supported("„relacja Kraków–Warszawa”", "Kurs na relacji: relacja Kraków–Warszawa, codziennie."));
        Assert.True(Supported("„relacja Kraków-Warszawa”", "Kurs na relacji: relacja Kraków–Warszawa, codziennie."));
        Assert.True(Supported("„relacja Kraków–Warszawa”", "Kurs na relacji: relacja Kraków-Warszawa, codziennie."));
        Assert.True(Supported("„umowa— zlecenie”", "Forma: umowa— zlecenie."));
        Assert.False(Supported("„umowazlecenie”", "Forma: umowa— zlecenie."));
    }

    [Fact]
    public void Impossible_date_and_time_zone_offset()
    {
        // "29 lutego 2026" (February 29) does not exist; it must not split into the numbers 29 and 2026 confirmed by "pkt 29" and "2026 r.".
        Assert.False(AnswerVerifier.Verify("Termin mija 29 lutego 2026 r.", ["Zgodnie z pkt 29 w 2026 r."]).AllSupported);
        // "+01:00" after the seconds is a time zone, not a time.
        Assert.False(Supported("Spotkanie o 1:00.", "{\"start\": \"2026-11-24T10:30:00+01:00\"}"));
        Assert.True(Supported("Spotkanie o 10:30.", "{\"start\": \"2026-11-24T10:30:00+01:00\"}"));
        Assert.True(Supported("Otwarcie 10:00-12:00.", "Godziny otwarcia: 10:00-12:00."));
    }

    [Fact]
    public void Option_for_numbers_in_the_quoted_fragment_of_an_answer()
    {
        string[] sources =
        [
            "Oferta: Kabel YDY 3x2,5 — 4,20 zł/m. Gniazdo podwójne — 18,90 zł/szt.",
            "Katalog: Kabel YDY 3x2,5 — 4,35 zł/m.",
        ];
        const string answer = "Pozycja „Kabel YDY 3x2,5 — 4,20 zł/m” kosztuje 4,35 zł/m.";
        var scoped = new AnswerVerifierOptions { NumbersInQuotedFragment = true };

        // By default 4,35 is supported, because it is in the sources (the catalog).
        Assert.True(AnswerVerifier.Verify(answer, sources).AllSupported);
        var check = AnswerVerifier.Verify(answer, sources, scoped);
        Assert.Equal("4,35", Assert.Single(check.Unsupported).Text);
        Assert.True(AnswerVerifier.Verify("Pozycja „Kabel YDY 3x2,5 — 4,20 zł/m” kosztuje 4,20 zł/m.", sources, scoped).AllSupported);
        // A sentence without a quote is not affected.
        Assert.True(AnswerVerifier.Verify("Gniazdo kosztuje 18,90 zł.", sources, scoped).AllSupported);
    }

    [Theory]
    [InlineData("Total 42. [2]", false)]
    [InlineData("Total 42. [2]\n", false)]
    [InlineData("Total 42. [2] [2]", false)]
    [InlineData("Total 42. [2] [2] Next sentence.", false)]
    [InlineData("Total 42. [2] [1]", true)]
    [InlineData("Total 42. [2] [1] Next sentence.", true)]
    [InlineData("Total 42. [1]", true)]
    [InlineData("Total 42. [1] Total 88. [2]", true)]
    [InlineData("Total 88. [1] Total 42. [2]", false)]
    [InlineData("Total 42.\n[2]", false)]
    [InlineData("Total 42.\n[2]  \n", false)]
    [InlineData("Total 42.\r\n  [2]\r\n", false)]
    [InlineData("Total 42.\n \n[2]\n\nNext sentence.", false)]   // an empty line in between
    [InlineData("Total 42\n[2]", false)]   // no period
    [InlineData("Total 42.\n[2]\n[2]", false)]
    [InlineData("Total 42.\n[2], [2]", false)]
    [InlineData("Total 42.\n**[2]**.", false)]
    [InlineData("- Total 88\n- Total 42\n- [2]", false)]
    [InlineData("Total 42.\n[1]", true)]
    [InlineData("Total 42.\n[2]\n[1]", true)]
    [InlineData("Total 42. [2]\n[1]\nNext sentence.", true)]
    [InlineData("Total 42.\n[1]\nTotal 88.\n[2]", true)]
    [InlineData("- Total 42\n- Total 88\n\n[2]", true)]   // after a list and after a paragraph: the last claim, as on one line
    [InlineData("Total 42. Total 88.\n[2]", true)]
    [InlineData("Total 42. [2]\n\n[1] First report\n[2] Second report", false)]   // a list of sources
    public void Citations_after_the_period_belong_to_the_sentence_before_them(string answer, bool supported)
    {
        var check = AnswerVerifier.Verify(answer, ["Total 42", "Total 88"], new() { RequireValidCitedSource = true });
        Assert.Equal(supported, check.AllSupported);
    }

    [Theory]
    [InlineData("Start 10:30:59", "Start 10:30:01", false)]
    [InlineData("Start 10:30:59", "Start 10:30", false)]
    [InlineData("Start 10:30:59", "Start 10:30:59", true)]
    [InlineData("Start 10:30:00", "Start 10:30", true)]
    [InlineData("Start 10:30", "Start 10:30:59", true)]   // the answer gives only the minute
    public void Seconds_given_in_the_answer_must_match(string answer, string source, bool grounded)
    {
        Assert.Equal(grounded, AnswerVerifier.VerifyGroundedText(answer, [source]).IsGrounded);
        Assert.Equal(grounded, AnswerVerifier.Verify(answer, [source]).AllSupported);
    }

    [Fact]
    public void Pages_of_a_quote_follow_the_document_and_not_the_range_of_page_numbers()
    {
        SourcePage[] pages = [new(10, "The quick"), new(12, "brown fox"), new(11, "Price 125")];
        var check = AnswerVerifier.VerifyEvidence("The quick brown fox", [new("price", 125m)], pages, statedPage: 11);
        Assert.True(check.Quote.Found);
        Assert.Equal((10, 12), (check.Quote.Page, check.Quote.LastPage));
        Assert.False(check.Quote.OnStatedPage);
        Assert.Equal(EvidenceLocation.InSource, Assert.Single(check.Values).Location);

        // Every page of the quote counts, also the middle one and with numbers that go down.
        SourcePage[] descending = [new(7, "The quick"), new(3, "brown fox jumps"), new(5, "over the dog. Price 125")];
        foreach (var stated in new[] { 7, 3, 5 })
        {
            var whole = AnswerVerifier.VerifyEvidence("quick brown fox jumps over the dog", [new("price", 125m)], descending, stated);
            Assert.True(whole.Quote.OnStatedPage);
            Assert.Equal(EvidenceLocation.OnQuotePage, Assert.Single(whole.Values).Location);
        }

        // A record without the page check (older code) still derives it from the numbers.
        Assert.True(new QuoteCheck(true, 2, 3, 3).OnStatedPage);
        Assert.False(new QuoteCheck(true, 2, 3, 4).OnStatedPage);
    }

    [Theory]
    [InlineData("> The contractor pays a penalty", true)]
    [InlineData("> The contractor pays\n> a penalty of 125 PLN\n> for every day", true)]
    [InlineData(">> The contractor pays\n>> a penalty", true)]
    [InlineData("> The contractor pays\n> [page 3]\n> a penalty", true)]
    [InlineData("> The contractor pays no penalty", false)]
    [InlineData("> 125 PLN for every day", false)]   // before a number it may be a comparison
    public void Quote_copied_with_blockquote_markers_is_found(string quote, bool found)
    {
        SourcePage[] pages = [new(1, "The contractor pays a penalty of 125 PLN for every day.")];
        Assert.Equal(found, AnswerVerifier.VerifyEvidence(quote, [], pages).Quote.Found);
        Assert.Equal(found, AnswerVerifier.LocateQuote(quote, pages).Found);
    }

    [Fact]
    public void Greater_than_sign_of_the_document_is_still_compared()
    {
        SourcePage[] pages = [new(1, "Wiek > 18 lat")];
        Assert.True(AnswerVerifier.VerifyEvidence("wiek > 18 lat", [], pages).Quote.Found);
        Assert.False(AnswerVerifier.VerifyEvidence("wiek\n> 18 lat", [], [new(1, "Wiek 18 lat")]).Quote.Found);
    }

    [Theory]
    [InlineData("Dokument Strategia -2030 obowiązuje.", true)]
    [InlineData("Dokument **Strategia** -2030 obowiązuje.", true)]
    [InlineData("Dokument Strategia –2030 obowiązuje.", true)]
    [InlineData("Strategia: -2030", false)]
    [InlineData("Strategia \u22122030", false)]
    [InlineData("Strategia -2030 zł", false)]
    [InlineData("Strategia -1200", false)]
    public void Dash_before_a_year_in_a_name_is_not_a_minus_sign(string answer, bool supported) =>
        Assert.Equal(supported, AnswerVerifier.Verify(answer, ["Strategia 2030, 1200 i 2030 zł."]).AllSupported);
}

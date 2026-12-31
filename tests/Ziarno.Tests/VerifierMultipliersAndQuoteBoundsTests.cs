using Ziarno.Extraction;
using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>
/// <see cref="AnswerVerifier"/> against values and quotes that differ from the source in meaning, not in notation: a multiplier written as a word
/// („tysięcy” against „milionów”), a quote that starts or breaks off inside a word or a number, quotes in other quotation marks, long and
/// multi-line quotes, a negative extracted value. Every case goes both ways: the change is detected and there is no false alarm.
/// </summary>
public sealed class VerifierMultipliersAndQuoteBoundsTests
{
    private static Claim Quote(string answer, string source) =>
        Assert.Single(AnswerVerifier.Verify(answer, [source]).Claims, c => c.Kind == ClaimKind.Quote);

    private static EvidenceLocation Locate(string document, decimal value) =>
        Assert.Single(AnswerVerifier.VerifyEvidence(document, [new("kwota", value)], [new SourcePage(1, document)], 1).Values).Location;

    // ---------- Multiplier written as a word ----------

    [Theory]
    [InlineData("Zysk wyniósł 15 milionów zł.", "Zysk wyniósł 15 tysięcy zł.")]
    [InlineData("Zysk wyniósł 5 milionów zł.", "Zysk wyniósł 5 tysięcy zł.")]   // „5 milionów” is not a "small number"
    [InlineData("Zysk wyniósł 2 miliardy zł.", "Zysk wyniósł 2 mln zł.")]
    [InlineData("Zysk wyniósł 15 zł.", "Zysk wyniósł 15 tysięcy zł.")]
    [InlineData("Zysk wyniósł 15 TYSIĘCY zł.", "Zysk wyniósł 15 zł.")]
    public void Different_word_multiplier_is_not_supported(string answer, string source)
    {
        Assert.False(Assert.Single(AnswerVerifier.Verify(answer, [source]).Claims).Supported);
        Assert.Equal(GroundedTextStatus.UngroundedClaims, AnswerVerifier.VerifyGroundedText(answer, [source]).Status);
    }

    [Theory]
    [InlineData("Zysk wyniósł 1,2 mln zł.", "Zysk wyniósł 1,2 miliona zł.")]
    [InlineData("Zysk wyniósł 15 milionów zł.", "Zysk wyniósł 15 000 000 zł.")]
    [InlineData("Zysk wyniósł 3 miliardy zł.", "Zysk wyniósł 3 mld zł.")]
    [InlineData("Zysk wyniósł 21 tysięcy zł.", "Zysk wyniósł 21000 zł.")]
    [InlineData("Zysk wyniósł 1 tysiąc zł.", "Zysk wyniósł 1 tys. zł.")]
    [InlineData("Obrót na poziomie 15 milionami zł.", "Obrót 15 Milionów zł.")]
    public void Same_amount_with_a_word_multiplier_is_supported(string answer, string source)
    {
        var claim = Assert.Single(AnswerVerifier.Verify(answer, [source]).Claims);
        Assert.True(claim.Supported);
        Assert.False(claim.Approximate);
        Assert.Equal(GroundedTextStatus.Grounded, AnswerVerifier.VerifyGroundedText(answer, [source]).Status);
    }

    [Fact]
    public void Extracted_value_with_a_word_multiplier()
    {
        const string document = "Kara umowna wynosi 15 milionów zł.";

        Assert.Equal(EvidenceLocation.InQuote, Locate(document, 15_000_000m));
        Assert.Equal(EvidenceLocation.Missing, Locate(document, 15m));
        Assert.Empty(ExtractionChecks.Evidence("kara", document, [new("kwota", 15_000_000m)], [new(1, document)], 1));
        // A word that starts like a multiplier is not a multiplier.
        Assert.Equal(EvidenceLocation.InQuote, Locate("Nagroda dla 15 milionerów z listy.", 15m));
    }

    // ---------- Word and number boundaries in a quote ----------

    [Theory]
    [InlineData("Umowa przewiduje „odpłatne świadczenie usług serwisowych”.", "Strony ustaliły nieodpłatne świadczenie usług serwisowych.")]
    [InlineData("To „ważna umowa”.", "Jest to nieważna umowa.")]
    [InlineData("Działanie było „zgodne z prawem”.", "Działanie było niezgodne z prawem.")]
    [InlineData("Zapis: „odpłatne świadczenie usług serwisowych”.", "Ustalono nieod-\npłatne świadczenie usług serwisowych.")]   // line-break hyphenation
    [InlineData("Zapis: „…odpłatne świadczenie usług serwisowych”.", "Ustalono nieodpłatne świadczenie usług serwisowych.")]
    [InlineData("Zapis: „kara wynosi 10”.", "Zgodnie z umową kara wynosi 10 000 zł.")]
    [InlineData("Zapis: „wysokość kary umownej wynosi 10”.", "Zgodnie z umową wysokość kary umownej wynosi 10\u00A0000 zł.")]
    [InlineData("Zapis: „wysokość kary umownej wynosi 10”.", "Zgodnie z umową wysokość kary umownej wynosi 10,5 zł.")]
    [InlineData("Zapis: „wysokość kary umownej wynosi 1”.", "Zgodnie z umową wysokość kary umownej wynosi 100 zł.")]
    [InlineData("Zapis: „wysokość kary umownej wynosi 10…”.", "Zgodnie z umową wysokość kary umownej wynosi 10 000 zł.")]
    [InlineData("Zapis: „000 zł kary umownej za zwłokę”.", "Ustalono 10 000 zł kary umownej za zwłokę.")]
    [InlineData("Zapis: „5 zł za każdy dzień zwłoki”.", "Kara wynosi 1,5 zł za każdy dzień zwłoki.")]
    public void Quote_cut_inside_a_word_or_a_number_is_not_supported(string answer, string source) =>
        Assert.False(Quote(answer, source).Supported);

    [Theory]
    [InlineData("„czerwony sztandar na wieży”", "Powiewał biało-czerwony sztandar na wieży ratusza.")]
    [InlineData("„umowa jest ważna”", "Strony oświadczają, że (umowa jest ważna).")]
    [InlineData("„termin wynosi 10”", "Ustalono, że termin wynosi 10, licząc od odbioru.")]
    [InlineData("„kabel ziemny miedziany 10”", "| kabel ziemny miedziany 10 | 200 | szt. |")]   // a neighboring table cell does not continue the number
    [InlineData("„kabel ziemny miedziany 10”", "kabel ziemny miedziany 10\n200 sztuk")]
    [InlineData("„w roku 2026”", "Wydano w roku 2026 100 decyzji.")]   // „2026 100” is not a thousands group
    [InlineData("„Wykonawca zapłaci karę umo…”", "Wykonawca zapłaci karę umowną za zwłokę.")]   // the cut word is marked with an ellipsis
    [InlineData("„14 dni roboczych”", "Odbiór w 14 dniach roboczych.")]   // inflected term with a number
    public void Quote_at_a_word_boundary_is_supported(string answer, string source) =>
        Assert.True(Quote(answer, source).Supported);

    [Fact]
    public void Locator_skips_the_inside_of_a_word_and_finds_a_later_occurrence()
    {
        const string source = "Nieważna umowa wygasa. Ważna umowa trwa.";

        var location = AnswerVerifier.LocateQuote("ważna umowa", source);

        Assert.Equal("Ważna umowa", location.OriginalText);
        Assert.True(location.IsUnique);
        Assert.False(AnswerVerifier.LocateQuote("ważna umowa", "Nieważna umowa wygasa.").Found);
        Assert.False(AnswerVerifier.VerifyEvidence("odpłatne świadczenie usług", [], [new(1, "Ustalono nieodpłatne świadczenie usług.")]).Quote.Found);
        Assert.Equal(GroundedTextStatus.UngroundedClaims,
            AnswerVerifier.VerifyGroundedText("Zapis: „odpłatne świadczenie usług”.", ["Ustalono nieodpłatne świadczenie usług."]).Status);
    }

    [Fact]
    public void Quote_part_cut_off_at_an_ellipsis_in_parts_mode()
    {
        SourcePage[] pages =
        [
            new(1, "Wykonawca zapłaci karę umowną za zwłokę. " + new string('x', 5000)),
            new(2, "Zamawiający może odstąpić od umowy w terminie trzydziestu dni."),
        ];

        var check = AnswerVerifier.VerifyEvidence("Wykonawca zapłaci karę umo… Zamawiający może odstąpić od umowy", [], pages, 1,
            new EvidenceOptions { QuoteParts = true });

        Assert.Equal(QuoteCoverage.AllParts, check.Quote.Coverage);
    }

    // ---------- Quotation marks, length and lines of a quote ----------

    private const string Penalty = "Wykonawca zapłaci karę umowną za każdy dzień zwłoki";

    public static TheoryData<string> QuoteForms =>
    [
        "Umowa stanowi: „{0}“.",
        "Umowa stanowi: «{0}».",
        "Umowa stanowi: »{0}«.",
        "Umowa stanowi: „{0}”.",
        "Umowa stanowi: “{0}”.",
        "Umowa stanowi: \"{0}\".",
        "Umowa stanowi: „**{0}**“.",
    ];

    [Theory]
    [MemberData(nameof(QuoteForms))]
    public void Invented_quote_in_any_quotation_marks_is_reported_and_a_real_one_is_not(string form)
    {
        var answer = form.Replace("{0}", Penalty, StringComparison.Ordinal);

        Assert.False(Quote(answer, "Strony nie przewidują kar umownych.").Supported);
        Assert.Equal(GroundedTextStatus.UngroundedClaims, AnswerVerifier.VerifyGroundedText(answer, ["Strony nie przewidują kar umownych."]).Status);
        Assert.True(Quote(answer, $"§ 5. {Penalty}.").Supported);
    }

    [Theory]
    [InlineData("„{0}”")]
    [InlineData("\"{0}\"")]
    public void Multi_line_and_long_quote_is_checked_as_a_whole(string form)
    {
        var twoLines = form.Replace("{0}", "Wykonawca zapłaci karę\numowną za każdy dzień zwłoki", StringComparison.Ordinal);
        Assert.True(Quote(twoLines, $"§ 5. {Penalty}.").Supported);
        Assert.False(Quote(twoLines, "Strony nie przewidują kar umownych.").Supported);

        var clause = string.Join(' ', Enumerable.Range(1, 60).Select(i => $"Wykonawca odpowiada za szkodę numer {i}."));
        Assert.True(clause.Length > 1000);
        var changed = clause.Replace("numer 60.", "numer 61.", StringComparison.Ordinal);
        Assert.True(Quote(form.Replace("{0}", clause, StringComparison.Ordinal), clause).Supported);
        Assert.False(Quote(form.Replace("{0}", changed, StringComparison.Ordinal), clause).Supported);
    }

    [Fact]
    public void Two_quotes_in_one_line_in_different_quotation_marks_do_not_merge()
    {
        const string source = $"§ 5. {Penalty}. § 6. Zamawiający może odstąpić od umowy.";

        var claims = AnswerVerifier.Verify($"Mamy „{Penalty}“ oraz „Zamawiający może odstąpić od umowy”.", [source]).Claims;

        Assert.Equal([Penalty, "Zamawiający może odstąpić od umowy"], claims.Select(c => c.Text));
        Assert.All(claims, c => Assert.True(c.Supported));
    }

    [Fact]
    public void Nested_quote_and_unclosed_quotation_mark_do_not_shift_pairs()
    {
        const string source = "Zgodnie z „Regulaminem sklepu” kupujący płaci z góry. Zwrot trwa dwa tygodnie.";

        var nested = Assert.Single(AnswerVerifier.Verify("Zapis: „Zgodnie z „Regulaminem sklepu” kupujący płaci z góry”.", [source]).Claims);
        Assert.Equal("Zgodnie z „Regulaminem sklepu” kupujący płaci z góry", nested.Text);
        Assert.True(nested.Supported);

        // An unclosed quotation mark and an inch mark in one line do not pull in a quote from the next one.
        var next = Assert.Single(AnswerVerifier.Verify("Monitor \"matowy 27 cali\n\nZapis: \"Zwrot trwa dwa tygodnie\".", [source]).Claims, c => c.Kind == ClaimKind.Quote);
        Assert.Equal("Zwrot trwa dwa tygodnie", next.Text);
        Assert.True(next.Supported);
        var inch = Assert.Single(AnswerVerifier.Verify("Rura 27\" i „Zwrot trwa dwa tygodnie”.", [source + " Rura 27."]).Claims, c => c.Kind == ClaimKind.Quote);
        Assert.True(inch.Supported);
    }

    // ---------- Negative extracted value ----------

    [Theory]
    [InlineData("Razem brutto -1 230,00 zł")]
    [InlineData("Razem brutto \u22121 230,00 zł")]
    [InlineData("Razem brutto (1 230,00) zł")]
    [InlineData("Razem brutto (1 230,00 zł)")]
    [InlineData("Razem brutto 1 230,00- zł")]
    public void Correction_with_a_sign_in_the_document_confirms_a_negative_value(string row)
    {
        Assert.Equal(EvidenceLocation.InQuote, Locate(row, -1230m));
        Assert.Empty(ExtractionChecks.Evidence("korekta", row, [new("brutto", -1230m)], [new(1, row)], 1));
        Assert.Equal(EvidenceLocation.Missing, Locate(row, -1231m));
        Assert.Equal(CrossCheckStatus.Pass, Fact(row, -1230m).Status);
    }

    [Fact]
    public void Sign_that_is_not_written_in_the_document()
    {
        // The verifier compares without the sign („strata 15 mln” against −15 mln), but a grounded fact does not accept a minus sign that the quote lacks.
        Assert.Equal(EvidenceLocation.InQuote, Locate("Strata netto 15 mln zł", -15_000_000m));
        Assert.Equal(CrossCheckStatus.Fail, Fact("Razem brutto 1 230,00 zł", -1230m).Status);
        Assert.Equal(CrossCheckStatus.Fail, Fact("Pozycje 10-1230 w cenie", -1230m).Status);
        Assert.Equal(CrossCheckStatus.Pass, Fact("Razem brutto 1 230,00 zł", 1230m).Status);
    }

    [Theory]
    [InlineData("Balance: -$120.00", -120, true)]
    [InlineData("Balance: $-120.00", -120, true)]
    [InlineData("Balance: -EUR 120.00", -120, true)]
    [InlineData("Balance: EUR -120.00", -120, true)]
    [InlineData("Balance: \u2212 120.00 EUR", -120, true)]
    [InlineData("Balance: $120.00", -120, false)]
    [InlineData("Loss: $120.00", -120, false)]   // a word is not a sign
    [InlineData("Balance: -$120.00", 120, false)]
    [InlineData("Balance: $-120.00", 120, false)]
    [InlineData("Balance: \u2212 120.00 EUR", 120, false)]
    [InlineData("Balance: $120.00", 120, true)]
    [InlineData("Balance -$2000", -2000, true)]   // an amount that looks like a year
    [InlineData("Balance -$2000", 2000, false)]
    [InlineData("Balance -PLN 2000", 2000, false)]
    [InlineData("Balance -2000 PLN", 2000, false)]
    [InlineData("Balance -2000 GBP", 2000, false)]
    [InlineData("Balance -2000 GBP", -2000, true)]
    [InlineData("Balance -2000 €", 2000, false)]
    [InlineData("Balance -2000 złotych", 2000, false)]
    [InlineData("Strategy -2030", 2030, true)]
    public void Fact_needs_the_sign_of_the_quote_also_next_to_a_currency(string row, int value, bool confirmed) =>
        Assert.Equal(confirmed ? CrossCheckStatus.Pass : CrossCheckStatus.Fail, Fact(row, value).Status);

    private static CrossCheckReport Fact(string row, decimal value) =>
        GroundedFactVerifier.Verify(new("firma", "korekta", 1, row, new("brutto", value)), "firma", "korekta", [new(1, row)], (_, _) => true);

    // ---- Quotation mark scanner ----

    /// <summary>How many quotes the verifier sees and which ones: a neighboring mark must not shift or merge the pairs.</summary>
    [Theory]
    [InlineData("**»pierwszy cytat umowy«** oraz **»drugi cytat umowy«**", "pierwszy cytat umowy", "drugi cytat umowy")]
    [InlineData("„Zgodnie z umową \"...w terminie 14 dni\" należy zapłacić”", "Zgodnie z umową \"...w terminie 14 dni\" należy zapłacić")]
    [InlineData("„Tekst umowy z *\"wewnętrznym\"* cytatem”", "Tekst umowy z *\"wewnętrznym\"* cytatem")]
    [InlineData("““podwójny cytat umowy””", "“podwójny cytat umowy”")]
    [InlineData("„niedomknięty zapis\n\n„poprawny cytat umowy”\n\nEkran 15\" w cenie", "poprawny cytat umowy")]
    [InlineData("\"Wersja «alfa umowy.\" oraz \"Prawidłowy cytat umowy.\"", "Wersja «alfa umowy.", "Prawidłowy cytat umowy.")]
    [InlineData("zwykły tekst“ oraz „Prawidłowy cytat umowy”", "Prawidłowy cytat umowy")]
    [InlineData("**„**Kara umowna stron**“** i „druga kara umowna”", "**Kara umowna stron**", "druga kara umowna")]
    public void Scanner_does_not_lose_or_merge_quotes(string answer, params string[] expected) =>
        Assert.Equal(expected, AnswerVerifier.Verify(answer, ["Inny tekst źródła."]).Claims.Where(c => c.Kind == ClaimKind.Quote).Select(c => c.Text));

    [Theory]
    [InlineData("pkt (2): kwota 2 000 zł", -2000, false)]
    [InlineData("poz. (1) wartość 1 000 zł", -1000, false)]
    [InlineData("korekta (1 000 zł)", -1000, true)]
    [InlineData("Razem (tys. zł): -1 230", -1230000, true)]
    [InlineData("Wynik ( 1 200 tys. zł )", -1200000, true)]
    [InlineData("Net result ($1,200.00)", -1200, true)]
    [InlineData("Tolerancja ±15 mm", -15, false)]
    [InlineData("Balance: -$120.00", -120, true)]
    [InlineData("Balance: $-120.00", -120, true)]
    [InlineData("Balance: -PLN 120.00", -120, true)]
    [InlineData("Balance: PLN-120.00", -120, true)]
    [InlineData("Balance \u2212 120.00 PLN", -120, true)]
    [InlineData("Balance: $120.00", -120, false)]
    [InlineData("Price $100-$120", -120, false)]
    [InlineData("Price 100 PLN-120 PLN", -120, false)]
    [InlineData("Price 100 \u2212 120 PLN", -120, false)]
    [InlineData("Balance - $120.00", -120, false)]   // a dash between a word and an amount
    public void Minus_sign_must_stand_at_this_amount(string quote, int value, bool negative) =>
        Assert.Equal(negative, AnswerVerifier.StatesNegative(quote, value));

    // ---- Minus sign added by the model ----

    private static Claim Number(string answer, string source) =>
        Assert.Single(AnswerVerifier.Verify(answer, [source]).Claims, c => c.Kind == ClaimKind.Number);

    [Theory]
    [InlineData("-1 200 zł", "1 200 zł", "-1 200")]
    [InlineData("Saldo wynosi -1 200 zł.", "Saldo wynosi 1 200 zł.", "-1 200")]
    [InlineData("Saldo wynosi \u22121\u00A0200 zł.", "Saldo wynosi 1200 zł.", "\u22121\u00A0200")]
    [InlineData("Saldo wynosi –1 200 zł.", "Saldo wynosi 1 200 zł.", "–1 200")]
    [InlineData("Wynik (-1,2 mln zł) za rok.", "Wynik 1 234 567 zł za rok.", "-1,2 mln")]   // also after rounding
    [InlineData("Saldo:\n-1 200 zł", "Saldo: 1 200 zł", "-1 200")]
    [InlineData("| Saldo | **-1 200** |", "| Saldo | 1 200 |", "-1 200")]
    [InlineData("Marża to -12%.", "Marża to 12%.", "-12%")]
    [InlineData("W 2025 wyniósł -1 200 zł.", "W 2025 wyniósł 1 200 zł.", "-1 200")]
    [InlineData("Saldo wynosi -1 200 zł.", "Zakres 800-1 200 zł.", "-1 200")]
    [InlineData("Wynik za rok 2025\n-1 200 zł", "Wynik za rok 2025: 1 200 zł", "-1 200")]   // a number from the previous line does not start a range
    [InlineData("Przychody: 5 000 zł\n-1 200 zł to saldo.", "Przychody: 5 000 zł. Saldo: 1 200 zł.", "-1 200")]
    [InlineData("Saldo:\n-1 200 zł\n\n---\nUwagi: brak.", "Saldo: 1 200 zł. Uwagi: brak.", "-1 200")]   // a horizontal rule is not a list item
    [InlineData("Salda:\n\u22121 200 zł\n\u2212300 zł", "Salda: 1 200 zł; -300 zł.", "\u22121 200")]   // U+2212 does not mark list items
    [InlineData("| Saldo | -2000 |", "| Saldo | 2000 |", "-2000")]   // an amount that looks like a year
    [InlineData("| Saldo | -1 200 | -300 |", "| Saldo | 1 200 | -300 |", "-1 200")]   // neighboring cells are not a list
    [InlineData("Do zapłaty: -1 200 zł.", "Do zapłaty: 1 200 zł.", "-1 200")]
    [InlineData("Pozycja (1 000 zł) -300 zł.", "Pozycja 1 000 zł, 300 zł.", "-300")]
    [InlineData("Balance: -$125.00.", "Balance: $125.00", "-$125.00")]
    [InlineData("Balance $-125.00.", "Balance $125.00", "-125.00")]
    [InlineData("Balance -PLN 125.00.", "Balance PLN 125.00", "-PLN 125.00")]
    [InlineData("Balance PLN -125.00.", "Balance PLN 125.00", "-125.00")]
    [InlineData("Balance PLN -2000.", "Balance PLN 2000", "-2000")]
    [InlineData("Balance -PLN 2000.", "Balance PLN 2000", "-PLN 2000")]
    [InlineData("Balance -$2000.", "Balance $2000", "-$2000")]
    [InlineData("Balance \u2212 125.00 PLN.", "Balance 125.00 PLN", "\u2212 125.00")]
    [InlineData("Balance -2000 GBP.", "Balance 2000 GBP", "-2000")]
    [InlineData("| Balance | \u2212 125 |", "| Balance | 125 |", "\u2212 125")]
    public void Minus_sign_added_to_a_number_from_the_source_is_not_supported(string answer, string source, string text)
    {
        var claim = Assert.Single(AnswerVerifier.Verify(answer, [source]).Unsupported);

        Assert.Equal(text, claim.Text);   // the warning shows the sign, because the number alone is in the source
        Assert.Equal(answer.IndexOf(text, StringComparison.Ordinal), claim.Start);
        Assert.Equal(GroundedTextStatus.UngroundedClaims, AnswerVerifier.VerifyGroundedText(answer, [source]).Status);
    }

    [Theory]
    [InlineData("Cena 100-200 zł.", "Cena od 100 do 200 zł.")]
    [InlineData("Cena 100 -200 zł.", "Cena od 100 do 200 zł.")]
    [InlineData("Cena 100 zł –200 zł.", "Cena od 100 do 200 zł.")]
    [InlineData("Termin 1-30.11.2026, lata 2025 -2026.", "Termin od 1.11.2026 do 30.11.2026, lata 2025 i 2026.")]
    [InlineData("Termin 2026-11-24.", "Termin 24 listopada 2026 r.")]
    [InlineData("Faktura FV-12 i KL-506.", "Faktura FV-12 i KL-506.")]
    [InlineData("Faktura FV -12.", "Faktura FV-12.")]
    [InlineData("- 1 200 zł za montaż\n- 300 zł za dojazd", "Montaż 1 200 zł, dojazd 300 zł.")]
    [InlineData("Koszty:\n-1 200 zł za montaż\n-300 zł za dojazd", "Montaż 1 200 zł, dojazd 300 zł.")]   // list items without a space
    [InlineData("Koszty:\n–1 200 zł za montaż\n\n–300 zł za dojazd", "Montaż 1 200 zł, dojazd 300 zł.")]
    [InlineData("Montaż – 1 200 zł – płatny z góry.", "Montaż 1 200 zł.")]
    [InlineData("Montaż –1 200 zł– płatny z góry.", "Montaż 1 200 zł.")]
    [InlineData("Montaż —1 200 zł.", "Montaż 1 200 zł.")]
    [InlineData("Tolerancja +/-100 mm.", "Tolerancja ±100 mm.")]
    [InlineData("Montaż (1 200 zł).", "Montaż 1 200 zł.")]   // a bracket in an answer is usually a parenthetical
    [InlineData("Moc 100 kW –200 kW.", "Moc od 100 do 200 kW.")]
    [InlineData("Gwarancja 12 miesięcy –24 miesiące.", "Gwarancja od 12 do 24 miesięcy.")]
    [InlineData("Cena 100 zł netto –200 zł netto.", "Cena od 100 do 200 zł netto.")]
    [InlineData("Stawka 100 zł/m² –200 zł/m².", "Stawka od 100 do 200 zł/m².")]
    [InlineData("Lata 2025 r. –2026 r.", "Lata 2025 i 2026.")]
    [InlineData("Zakres:\n-1 200 zł za montaż\n  płatne z góry\n-300 zł za dojazd", "Montaż 1 200 zł, dojazd 300 zł.")]
    [InlineData("> -1 200 zł za montaż\n> -300 zł za dojazd", "Montaż 1 200 zł, dojazd 300 zł.")]
    [InlineData("| Zakres | -1 200 zł montaż<br>-300 zł dojazd |", "Montaż 1 200 zł, dojazd 300 zł.")]
    [InlineData("-1 200 zł za montaż<br />-300 zł za dojazd", "Montaż 1 200 zł, dojazd 300 zł.")]
    [InlineData("Price $100-$200, €100 -€200 or 100 PLN-200 PLN.", "Price from 100 to 200.")]
    [InlineData("Price 100 \u2212 200 PLN.", "Price from 100 to 200 PLN.")]
    [InlineData("Montaż - $1,200.00, płatny z góry.", "Montaż $1,200.00.")]
    [InlineData("Montaż - 1 200,00 zł.", "Montaż 1 200,00 zł.")]
    [InlineData("Montaż \u2212 1 200 zł \u2212 płatny z góry.", "Montaż 1 200 zł.")]
    [InlineData("Termin \u2212 14 dni, etap \u2212 2030.", "Termin 14 dni, etap 2030.")]   // not an amount of money
    [InlineData("\u2212 1 200 zł za montaż\n\u2212 300 zł za dojazd", "Montaż 1 200 zł, dojazd 300 zł.")]
    [InlineData("Exchange rate EUR-PLN 4,25, contract USD-2026.", "Exchange rate 4,25, contract 2026.")]
    [InlineData("Cena w PLN – 1 200,00, płatna z góry.", "Cena 1 200,00 PLN.")]
    [InlineData("Price US$100-US$200 or 100 US$-200 US$.", "Price from 100 to 200.")]
    [InlineData("Total 100.00 \u2212 20.00 = 80.00.", "Values 100.00, 20.00 and 80.00.")]
    [InlineData("- $1,200 for installation\n- $300 for travel", "Installation $1,200, travel $300.")]
    [InlineData("Costs:\n-$1,200 for installation\n-$300 for travel", "Installation $1,200, travel $300.")]
    [InlineData("Saldo (100,00 + 20,00 zł) \u2212 50,00 zł.", "Saldo 100,00 oraz 20,00 i 50,00 zł.")]
    public void Dash_that_is_not_a_minus_sign_gives_no_warning(string answer, string source) =>
        Assert.True(AnswerVerifier.Verify(answer, [source]).AllSupported);

    [Theory]
    [InlineData("Wynik -1 200 zł.", "Wynik -1 200 zł.")]
    [InlineData("Wynik -1 200 zł.", "Wynik \u22121\u00A0200 zł.")]
    [InlineData("Wynik -1 200 zł.", "| Wynik | - 1 200 |")]
    [InlineData("Wynik -1 200 zł.", "Wynik (1 200 zł)")]
    [InlineData("Wynik -1 200 zł.", "Wynik 1 200,00-")]
    [InlineData("Wynik -1,200 USD.", "Result: -$1,200.00")]
    [InlineData("Result -$1,200.", "Result: \u2212 1,200.00 USD")]
    [InlineData("Result $-1,200.", "Result: -US$1,200.00")]
    [InlineData("Result PLN -1,200.", "Result: -1,200.00 PLN")]
    [InlineData("Wynik -1 200 zł.", "Strata netto: 1 200 zł")]
    [InlineData("Wynik -1 200 zł.", "Saldo ujemne w kwocie 1 200 zł")]
    [InlineData("Zmiana -12%.", "Przychody niższe o 12%.")]
    [InlineData("Zmiana -12%.", "Przychody 12% poniżej planu.")]
    [InlineData("Temperatura -20 °C.", "Temperatura minus 20 stopni.")]
    [InlineData("Wynik -1,2 mln zł.", "Wynik w tys. zł: -1 200")]
    [InlineData("Wynik -1 200 zł.", "Limit 1 200 zł. Wynik: -1 200 zł.")]   // one of the occurrences has a minus sign
    [InlineData("Strata 1 200 zł.", "Wynik -1 200 zł.")]   // the opposite direction: the sign expressed by a word
    [InlineData("Strata 1 200 zł.", "Wynik\n(1 200,00)")]
    [InlineData("Wynik netto: -1 200 tys. zł.", "Wynik netto: (1 200 tys. zł)")]
    [InlineData("Net income: -1 200 USD.", "Net income ($1,200.00)")]
    [InlineData("Net result: -1,200 USD.", "Net result: ($1,200)")]
    [InlineData("Wynik netto -1 200 zł.", "Wynik netto ( 1 200 )")]
    [InlineData("Od -15%.", "Tolerancja ±15%.")]
    [InlineData("Od -15 mm.", "Wymiar 100±15 mm.")]
    [InlineData("Koszty -1 200 zł.", "Przychody: 5 000 zł. Koszty: 1 200 zł. Wynik: 3 800 zł.")]
    [InlineData("Koszty -1 200 zł.", "{\"koszty\":1200}")]
    [InlineData("| Przelew wychodzący | -1 200,00 zł |", "Przelew wychodzący 1 200,00 PLN")]
    [InlineData("Karta: -120,50 zł.", "Płatność kartą 120,50 PLN")]
    [InlineData("Zmiana -12%.", "Revenue fell by 12%")]
    [InlineData("Zmiana -12%.", "Revenue is down 12%")]
    [InlineData("Zmiana -12%.", "Costs were reduced by 12%")]
    [InlineData("Zmiana -15%.", "Oferta tańsza, taniej o 15%.")]
    [InlineData("Wynik -1 200 zł.", "Utrata wartości 1 200 zł")]
    public void Minus_sign_with_a_basis_in_the_source_gives_no_warning(string answer, string source) =>
        Assert.True(Number(answer, source).Supported);

    // ---- Minus sign lost by the model ----

    [Theory]
    [InlineData("Razem brutto: -120,00 zł")]
    [InlineData("Razem brutto -120,00 zł")]
    [InlineData("Razem brutto \u2212120,00 zł")]
    [InlineData("Razem brutto: –120,00 zł")]
    [InlineData("Razem brutto 120,00- zł")]
    [InlineData("Razem brutto 120,00-")]
    [InlineData("Razem brutto (120,00) zł")]
    [InlineData("Razem brutto (120,00)")]
    [InlineData("Razem brutto: (120,00 zł)")]
    [InlineData("| Razem brutto | (120,00) |")]
    [InlineData("| Razem brutto | **-120,00** |")]
    [InlineData("Total: -$120.00")]
    [InlineData("Total $-120.00")]
    [InlineData("Total $ -120.00")]
    [InlineData("Total: $ - 120.00")]
    [InlineData("Total -$ 120.00")]
    [InlineData("Total -US$120.00")]
    [InlineData("Total: PLN -120.00")]
    [InlineData("Total: PLN-120.00")]
    [InlineData("Total: -PLN 120.00")]
    [InlineData("Total: PLN \u2013120.00")]
    [InlineData("Total \u2212 120.00 PLN")]
    [InlineData("\u2212 120.00 PLN")]
    [InlineData("Total (PLN) \u2212 120.00")]
    [InlineData("| Total | \u2212 120.00 |")]
    [InlineData("Usługa 1 szt. -97,56 23% -22,44 -120,00")]   // columns of a row, not ranges
    [InlineData("Razem 97,56- 22,44- 120,00-")]
    [InlineData("Razem  (97,56) (22,44) (120,00)")]
    [InlineData("Razem\n-97,56\n-22,44\n-120,00")]   // cells of a table read from a PDF, one in each line
    [InlineData("Przed korektą 1 000,00 po korekcie 880,00 różnica -120,00")]
    [InlineData("{\"brutto\":-120.00}")]
    public void Amount_that_the_source_gives_only_as_negative_needs_its_minus_sign(string source)
    {
        string InSourceCurrency(string answer) => source.Contains('$') ? answer.Replace("zł", "USD", StringComparison.Ordinal) : answer;
        var lost = Assert.Single(AnswerVerifier.Verify(InSourceCurrency("Faktura korekta opiewa na 120,00 zł brutto."), [source]).Unsupported);
        Assert.Equal("120,00", lost.Text);
        foreach (var answer in new[]
        {
            "Faktura korekta opiewa na -120,00 zł brutto.", "Kwota brutto: \u2212120 zł.", "Kwota brutto to 120,00- zł.", "| Brutto | (120,00) |",
            "Do zwrotu jest 120 zł.", "Należność zmniejszono o 120,00 zł.", "Potrącenia:\n- 120,00 zł z faktury", "| Rabat |\n|---|\n| 120,00 |",
        })
        {
            Assert.True(AnswerVerifier.Verify(InSourceCurrency(answer), [source]).AllSupported, answer);
        }

        // The same rule for an extracted value.
        var pages = new SourcePage[] { new(1, source) };
        var check = Assert.Single(AnswerVerifier.VerifyEvidence(source, [new("brutto", 120m)], pages, 1).Values);
        Assert.Equal((EvidenceLocation.Missing, true), (check.Location, check.OnlyNegative));
        Assert.Contains("only with a minus sign", Assert.Single(ExtractionChecks.Evidence("korekta", source, [new("brutto", 120m)], pages, 1)).Message, StringComparison.Ordinal);
        Assert.Equal(EvidenceLocation.InQuote, Locate(source, -120m));
        Assert.True(Assert.Single(AnswerVerifier.VerifyEvidence(source, [new("totalDiscount", 120m)], pages, 1).Values).Location == EvidenceLocation.InQuote);

        // A positive occurrence elsewhere in the source is enough.
        Assert.True(AnswerVerifier.Verify("Faktura opiewa na 120,00 zł.", [source + "\n\nPierwotnie: 120,00 zł"]).AllSupported);
    }

    /// <summary>A hyphen after the name of a result is the sign also without two decimal places.</summary>
    [Theory]
    [InlineData("Saldo -500 zł")]
    [InlineData("Razem -500 zł")]
    [InlineData("**Saldo** -500 zł")]
    [InlineData("Balance -500 PLN")]
    [InlineData("| Montaż | -500 zł |")]
    [InlineData("Montaż: -500 zł")]
    [InlineData("Saldo końcowe -500 zł")]
    [InlineData("Wynik finansowy netto -500 zł")]
    [InlineData("Zysk -500 zł")]
    [InlineData("Montaż\t-500 zł")]   // a column of a table read from a document
    [InlineData("Montaż  -500 zł")]
    public void Whole_amount_after_a_result_label_needs_its_minus_sign(string source) =>
        Assert.StartsWith("500", Assert.Single(AnswerVerifier.Verify("Kwota to 500 zł.", [source]).Unsupported).Text, StringComparison.Ordinal);

    /// <summary>The new words do not change the meaning of similar ones.</summary>
    [Theory]
    [InlineData("Wina klienta: 500 zł.")]
    [InlineData("Winnica za 500 zł.")]
    [InlineData("The owner has 500 PLN.")]
    [InlineData("Wynik netto przekroczył 500 zł.")]
    [InlineData("Klient winien otrzymać 500 zł.")]
    [InlineData("Klient winien niezwłocznie otrzymać 500 zł.")]
    [InlineData("Limit został przekroczony. O zmianie decyduje kwota 500 zł.")]
    [InlineData("Po przekroczeniu progu 500 zł stawka rośnie.")]
    [InlineData("Zalegalizowanie licznika to 500 zł.")]
    public void Similar_word_does_not_replace_the_minus_sign(string answer) =>
        Assert.NotEmpty(AnswerVerifier.Verify(answer, ["Saldo: -500 zł"]).Unsupported);

    /// <summary>The same words in the source do not make its positive amount negative.</summary>
    [Theory]
    [InlineData("Wykonawca winien wnieść wadium 5 000 zł.")]
    [InlineData("Wykonawca był winien wnieść wadium 5 000 zł.")]
    [InlineData("Wykonawca winien w terminie 14 dni wnieść wadium 5 000 zł.")]
    [InlineData("Wykonawca winien, zgodnie z umową, wnieść wadium 5 000 zł.")]
    [InlineData("Kwota nie może przekroczyć 5 000 zł.")]
    public void Added_minus_sign_is_reported(string source) =>
        Assert.NotEmpty(AnswerVerifier.Verify("Kwota to -5 000 zł.", [source]).Unsupported);

    [Theory]
    [InlineData("- 120,00 zł brutto")]
    [InlineData("- €120,00 brutto")]
    [InlineData("- EUR 120,00 brutto")]
    [InlineData("Kwoty:\n-120,00 zł brutto\n-97,56 zł netto")]   // list dashes, not minus signs
    [InlineData("Koszty dostawy są bez zmian. Kwota brutto to 120,00 zł.")]   // the word belongs to another sentence
    public void List_dash_or_a_word_from_another_sentence_does_not_replace_the_minus_sign(string answer) =>
        Assert.Contains(AnswerVerifier.Verify(answer, ["Netto -97,56 zł, brutto -120,00 zł"]).Unsupported, c => c.Text.StartsWith("120,00", StringComparison.Ordinal));

    [Theory]
    [InlineData("Cena to 200 zł.", "Cena 100-200 zł")]
    [InlineData("Cena to 200 zł.", "Cena 100 -200 zł")]
    [InlineData("Cena to 200,00 zł.", "Cena 100,00 -200,00 zł")]
    [InlineData("Cena to 100 zł.", "Cena 100- 200 zł")]
    [InlineData("Faktura nr 120.", "Faktura FV-120")]
    [InlineData("Montaż 1 200 zł, dojazd 300 zł.", "Zakres:\n-1 200 zł za montaż\n-300 zł za dojazd")]
    [InlineData("Montaż 1 200 zł.", "Montaż –1 200 zł, płatne z góry")]
    [InlineData("Montaż 1 200 zł.", "Montaż 1 200- płatne z góry")]
    [InlineData("Montaż 1 200 zł, dojazd 300 zł, termin 14 dni.", "Montaż -1 200 zł, płatne z góry\nDojazd -300 zł\nTermin -14 dni")]   // a hyphen typed for a dash
    [InlineData("Montaż $1,200.", "Installation -$1,200, paid in advance")]
    [InlineData("Spółka straciła w zeszłym roku 1 230 000 zł.", "Wynik netto: -1 230 000 zł")]   // the sign is in a word
    [InlineData("Ze stanu ubyło 25 szt.", "Zmiana stanu: -25 szt.")]
    [InlineData("Brakuje 25 szt.", "Zmiana stanu: -25 szt.")]
    [InlineData("Klient jest winien 500 zł.", "Saldo: -500 zł")]
    [InlineData("Klient jest nam winien **500 zł**.", "Saldo: -500 zł")]
    [InlineData("Klient winien jest 500 zł.", "Saldo: -500 zł")]
    [InlineData("Jan winien firmie 500 zł.", "Saldo: -500 zł")]
    [InlineData("Kwota, którą klient jest nam winien, to 500 zł.", "Saldo: -500 zł")]
    [InlineData("Klient jest winien spółce należność 500 zł.", "Saldo: -500 zł")]
    [InlineData("Klient jest winien pozostałą część 500 zł.", "Saldo: -500 zł")]
    [InlineData("Klient jest winien dziewięć tysięcy, czyli 9 000 zł.", "Saldo: -9 000 zł")]
    [InlineData("Klient zalega z kwotą 500 zł.", "Saldo: -500 zł")]
    [InlineData("Przekroczenie budżetu wyniosło 500 zł.", "Budżet: -500 zł")]
    [InlineData("Przekroczenie budżetu: 500 zł.", "Budżet: -500 zł")]
    [InlineData("Przekroczono limit 10 000 zł o 500 zł.", "Limit 10 000 zł, zostało -500 zł")]
    [InlineData("Przekroczono limit 10 tys. zł o 500 zł.", "Limit 10 tys. zł, zostało -500 zł")]
    [InlineData("Przekroczono budżet na 2026 r. o 500 zł.", "Budżet na 2026 r.: -500 zł")]
    [InlineData("Budżet przekroczono o 1 200 zł.", "Budżet: -1 200 zł")]
    [InlineData("The company lost $1,200.", "Result: -$1,200")]
    [InlineData("The client owes $500.", "Balance: -$500")]
    [InlineData("Kara 120 zł.", "Kara umowna (120,00 zł) za dzień")]
    [InlineData("Kara 120 zł.", "Kara umowna (120,00) za dzień")]
    [InlineData("Kara 120 zł.", "Za każdy dzień należy się kara umowna (120,00 zł)")]
    [InlineData("Umowa na 120 zł.", "Umowa na sto dwadzieścia złotych (120,00)")]
    [InlineData("Termin to 14 dni.", "Termin: czternaście (14) dni")]
    [InlineData("Brutto 123 zł.", "Netto 100,00 (123,00) zł")]
    [InlineData("Odchyłka 15 mm.", "Tolerancja ±15 mm")]
    [InlineData("Odchyłka 15 mm.", "Tolerancja +/-15 mm")]
    [InlineData("Strategia 2030.", "Strategia -2030")]
    [InlineData("Price $200.", "Price $100-$200")]
    [InlineData("Price $200.00.", "Price $100.00 -$200.00")]
    [InlineData("Price 200.00 PLN.", "Price 100.00 PLN-200.00 PLN")]
    [InlineData("Price 100.00 PLN.", "Price 200.00 PLN-100.00 PLN")]
    [InlineData("Rabat 20,00 zł.", "100,00 \u2212 20,00 = 80,00 zł")]
    [InlineData("Installation $120.00.", "Installation - $120.00, paid in advance")]
    [InlineData("Montaż 120,00 zł.", "\u2212 120,00 zł za montaż")]   // a dash of a list
    [InlineData("Termin 14 dni.", "Termin \u2212 14 dni")]
    [InlineData("Tel. 22 123 45 67.", "Tel. 22 123-45-67, 22 123 45 67")]
    [InlineData("Zapłacono kartą 120,50 zł.", "2026-11-04 | sklep | -120,50")]
    [InlineData("W sklepie wydano 120,50 zł.", "2026-11-04 | sklep | -120,50")]
    public void Dash_or_bracket_that_is_not_a_minus_sign_in_the_source_gives_no_warning(string answer, string source) =>
        Assert.True(AnswerVerifier.Verify(answer, [source]).AllSupported);

    /// <summary>A column header („Wydatek”) works in the whole table, not only in the rows close to it.</summary>
    [Theory]
    [InlineData("Wydatek (zł)", true)]
    [InlineData("Saldo (zł)", false)]
    public void Table_header_gives_a_basis_for_the_minus_sign_in_a_distant_row(string header, bool supported)
    {
        var source = $"| Pozycja | {header} |\n|---|---|\n" + string.Concat(Enumerable.Range(1201, 40).Select(i => $"| Pozycja zestawienia {i - 1200} | {i} |\n"));

        Assert.Equal(supported, Number("Kwota -1 212 zł.", source).Supported);
        Assert.False(Number("Kwota -1 500 zł.", source + "\nInna pozycja, już poza tabelą i daleko od jej ostatniego wiersza: " + new string('.', 200) + " 1 500 zł.").Supported);
    }

    // ---- Quote in a Markdown blockquote ----

    [Theory]
    [InlineData("> „Wykonawca zapłaci karę\n> umowną za każdy dzień zwłoki”")]
    [InlineData("> \"Wykonawca zapłaci karę\r\n> umowną za każdy dzień\r\n> zwłoki\"")]
    [InlineData(">> „Wykonawca zapłaci karę\n>> umowną za każdy\n> > dzień zwłoki”")]
    [InlineData("> „Wykonawca zapłaci karę\n>\n> umowną za każdy dzień zwłoki”")]
    [InlineData("> \"Wykonawca zapłaci karę\n>\n> umowną za każdy dzień zwłoki\"")]
    [InlineData("> „Wykonawca zapłaci karę\numowną za każdy dzień zwłoki”")]   // a further line without a marker belongs to the blockquote
    [InlineData("> „Wykonawca zapłaci karę umow-\n> ną za każdy dzień zwłoki”")]
    [InlineData("> **„Wykonawca zapłaci karę\n> umowną […]\n> dzień zwłoki”**")]
    [InlineData("Umowa stanowi: „\n> Wykonawca zapłaci karę\n> umowną za każdy dzień zwłoki”")]
    [InlineData("- > „Wykonawca zapłaci karę\n  > umowną za każdy dzień zwłoki”")]   // a blockquote in a list item
    [InlineData("1. > „Wykonawca zapłaci karę\n   > umowną za każdy dzień zwłoki”")]
    [InlineData("> - > „Wykonawca zapłaci karę\n>   > umowną za każdy dzień zwłoki”")]
    [InlineData("> „Wykonawca zapłaci karę\n> [strona 14]\n> umowną za każdy dzień zwłoki”")]
    [InlineData("> „Wykonawca zapłaci karę\n> str. 14\n> umowną za każdy dzień zwłoki”")]
    public void Quote_in_a_markdown_blockquote_is_one_quote(string answer)
    {
        var check = AnswerVerifier.Verify(answer, [$"§ 5. {Penalty}."]);

        Assert.True(Assert.Single(check.Claims).Supported);
        Assert.False(Quote(answer, "Strony nie przewidują kar umownych.").Supported);
        Assert.False(Quote(answer, $"§ 5. {Penalty.Replace("umowną", "pieniężną", StringComparison.Ordinal)}.").Supported);
    }

    [Theory]
    [InlineData("Zapis: „osoba w wieku\n> 18 lat jest uprawniona”", "Osoba w wieku 18 lat jest uprawniona.", false)]   // outside a blockquote „>” is content
    [InlineData("Zapis: „osoba w wieku\n> 18 lat jest uprawniona”", "Osoba w wieku > 18 lat jest uprawniona.", true)]
    [InlineData("> „osoba w wieku\n> > 18 lat jest uprawniona”", "Osoba w wieku 18 lat jest uprawniona.", false)]
    [InlineData("> „osoba w wieku\n> > 18 lat jest uprawniona”", "Osoba w wieku > 18 lat jest uprawniona.", true)]
    [InlineData("> „osoba w wieku > 18 lat\n> jest uprawniona”", "Osoba w wieku 18 lat jest uprawniona.", false)]
    [InlineData("> „pierwszy wiersz listu\n> drugi wiersz listu”", "> pierwszy wiersz listu\n> drugi wiersz listu", true)]   // the source is a blockquote too
    public void Greater_than_sign_in_the_content_of_a_quote_stays(string answer, string source, bool supported) =>
        Assert.Equal(supported, Quote(answer, source).Supported);

    /// <summary>A footnote mark from a PDF („umowną1)”) does not continue the word; the label „a1)” and the name in brackets „VAT7)” do.</summary>
    [Theory]
    [InlineData("Umowa mówi: „Wykonawca zapłaci Zamawiającemu karę umowną”.",
        "Wykonawca zapłaci Zamawiającemu karę umowną1) w wysokości 5% wynagrodzenia.", true)]
    [InlineData("Zapis: „zgodnie z § 5 ust. 2 lit. a”.",
        "Kara należy się zgodnie z § 5 ust. 2 lit. a1) umowy.", false)]
    [InlineData("Zapis: „podatnik składa co miesiąc deklarację VAT”.",
        "Zasada ogólna (podatnik składa co miesiąc deklarację VAT7) obowiązuje.", false)]
    public void Quote_that_ends_before_a_footnote_mark(string answer, string source, bool supported) =>
        Assert.Equal(supported, Quote(answer, source).Supported);
}

/// <summary>Speed of the quotation mark scanner. The time grows linearly with the length of the text.</summary>
[Collection(nameof(TimingSensitiveCollection))]
public sealed class QuoteScannerTimingTests
{
    /// <summary>A few seconds at most on an idle computer; the limit leaves room for a busy one.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>A megabyte of unclosed quotation marks (the answer of a looping model) does not block the thread.</summary>
    [Theory]
    [InlineData("„a ", "")]
    [InlineData("«a ", "\"abc\" ")]
    [InlineData("„a\n\n", "15\" ")]
    public void Scanner_is_fast_with_unclosed_quotation_marks(string open, string rest)
    {
        var answer = string.Concat(Enumerable.Repeat(open, 60_000)) + string.Concat(Enumerable.Repeat(rest, 60_000)) + new string('x', 500_000) + "\n„x”";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AnswerVerifier.Verify(answer, ["Inny tekst źródła."]);
        Assert.True(watch.Elapsed < Limit, $"It took {watch.Elapsed.TotalSeconds:0.0} s.");
    }

    /// <summary>One line with thousands of numbers with a minus sign: the start of the line must not be searched for again at each of them.</summary>
    [Fact]
    public void Minus_signs_in_one_long_line_are_checked_quickly()
    {
        var answer = string.Concat(Enumerable.Repeat("-50" + new string(' ', 400), 20_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AnswerVerifier.Verify(answer, ["Inny tekst źródła."]);
        Assert.True(watch.Elapsed < Limit, $"It took {watch.Elapsed.TotalSeconds:0.0} s.");
    }

    /// <summary>Hostile text: blockquotes with thousands of markers and numbers with an added minus sign.</summary>
    [Theory]
    [InlineData("", "> „abc\n> def”\n", 40_000, 1)]
    [InlineData("> „abc ", "> „abc\n> def”\n", 40_000, 1)]
    [InlineData("> „abc ", ">>>>>>>>>>>>>>>>\n", 60_000, 1)]
    [InlineData("", "-1 200 zł\n", 5_000, 5_000)]
    [InlineData("", "saldo -1 200 zł ", 5_000, 5_000)]
    [InlineData("", "-50 zł<br>| <br ", 20_000, 1)]
    [InlineData("Suma 42.\n", " ", 200_000, 1)]   // not a line of citations only
    [InlineData("Suma 42.\n- ", " ", 200_000, 1)]
    [InlineData("Suma 42.\n", "[2] ", 40_000, 1)]
    [InlineData("", "saldo $ \u2212 1 200 zł ", 5_000, 5_000)]
    [InlineData("", "saldo 1 200 EUR ", 5_000, 5_000)]
    public void Blockquote_and_minus_signs_are_checked_quickly(string open, string repeated, int count, int rows)
    {
        var answer = open + string.Concat(Enumerable.Repeat(repeated, count)) + "”";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AnswerVerifier.Verify(answer, ["Inny tekst źródła. " + string.Concat(Enumerable.Repeat("saldo 1 200 zł; ", rows))]);
        Assert.True(watch.Elapsed < Limit, $"It took {watch.Elapsed.TotalSeconds:0.0} s.");
    }
}

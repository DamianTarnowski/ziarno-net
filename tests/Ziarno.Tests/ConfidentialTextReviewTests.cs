using Ziarno.Tools;

namespace Ziarno.Tests;

public sealed class ConfidentialTextReviewTests
{
    private static readonly Dictionary<string, string> Names = new()
    {
        ["company-name"] = "Hurtownia Testowa sp. z o.o.",
        ["service-name"] = "Drukarnia Orzeł",
    };
    private static readonly Dictionary<string, string> TaxIds = new() { ["company-tax"] = "1234563218" };
    private static readonly Dictionary<string, decimal> Amounts = new()
    {
        ["estimate"] = 1_234_567.89m,
        ["advisory"] = 95_000m,
        ["discount"] = -2_350m,
    };

    public static IEnumerable<object[]> ProtectedDrafts()
    {
        yield return ["Podmiot w protokole", "Hurtownia Testowa", "name", "company-name"];
        yield return ["Pismo do oferenta", "Hurtowni Testowej", "name", "company-name"];
        yield return ["Dane do umowy", "Hurtownię Testową", "name", "company-name"];
        yield return ["Przypomnienie o złożeniu wniosku", "Hurtownią Testową", "name", "company-name"];
        yield return ["Nota przewodnia", "HURTOWNI TESTOWEJ", "name", "company-name"];
        yield return ["Przygotowany szkic", "Hurtownie Testowe", "name", "company-name"];
        yield return ["Pytanie komisji", "Hurtowniom Testowym", "name", "company-name"];
        yield return ["Pismo w sprawie terminu", "Hurtowni testowej", "name", "company-name"];
        yield return ["Protokół uzupełniający", "Drukarnia Orzeł", "name", "service-name"];
        yield return ["Tekst dla operatora", "Drukarni Orzel", "name", "service-name"];
        yield return ["Dane dostawcy", "Drukarni Orła", "name", "service-name"];
        yield return ["Stenogram komisji", "Drukarnią Orłem", "name", "service-name"];
        yield return ["Informacja zwrotna", "DRUKARNIA ORZEL", "name", "service-name"];

        yield return ["Oznaczenie księgowe", "1234563218", "nip", "company-tax"];
        yield return ["Oznaczenie po polsku", "123-456-32-18", "nip", "company-tax"];
        yield return ["Inny podział identyfikatora", "123-45-63-218", "nip", "company-tax"];
        yield return ["Rejestr zgłoszeń", "123 456 32 18", "nip", "company-tax"];
        yield return ["Nota strefy", "PL1234563218", "nip", "company-tax"];
        yield return ["Dane VAT", "PL 1234563218", "nip", "company-tax"];
        yield return ["Dane do pisma zakupowego", "pl 123-456-32-18", "nip", "company-tax"];
        yield return ["Szablon z forum", "123.456.32.18", "nip", "company-tax"];
        yield return ["Tekst z arkusza", "123\u00a0456\u00a032\u00a018", "nip", "company-tax"];
        yield return ["Pismo z wąskimi spacjami", "123\u202f456\u202f32\u202f18", "nip", "company-tax"];
        yield return ["Identyfikator po przecinku w zdaniu", "PL-123-456-32-18", "nip", "company-tax"];

        yield return ["Uzasadnienie limitu", "1 234 567,89", "amount", "estimate"];
        yield return ["Projekt z systemu", "1234567.89", "amount", "estimate"];
        yield return ["Rachunek prowadzącego", "1.234.567,89", "amount", "estimate"];
        yield return ["Oferta anglojęzyczna", "1,234,567.89", "amount", "estimate"];
        yield return ["Wyciąg do weryfikacji", "1234567,89", "amount", "estimate"];
        yield return ["Karta z podsumowaniem", "1\u00a0234\u00a0567,89", "amount", "estimate"];
        yield return ["Kopia tabeli", "1\u202f234\u202f567,89", "amount", "estimate"];
        yield return ["Protokół zaokrąglony", "1,23 mln", "amount", "estimate"];
        yield return ["Arkusz z kropką", "1.23 mln", "amount", "estimate"];
        yield return ["Uwaga o wielkości kwoty", "1,2346 mln", "amount", "estimate"];
        yield return ["Wyciąg w tysiącach", "1 235 tys.", "amount", "estimate"];
        yield return ["Dopisek potoczny", "1235 tyś.", "amount", "estimate"];
        yield return ["Drobniejszy limit", "95 tys.", "amount", "advisory"];
        yield return ["Dodatkowa pozycja", "95 000", "amount", "advisory"];
        yield return ["Drobna pozycja bez spacji", "95000", "amount", "advisory"];
        yield return ["Drugi język dokumentu", "95,000.00", "amount", "advisory"];
        yield return ["Zestawienie korekt", "-2 350", "amount", "discount"];
        yield return ["Ujemny zapis typograficzny", "−2350", "amount", "discount"];
        yield return ["Korekta w tysiącach", "-2,35 tys.", "amount", "discount"];
        yield return ["Korekta z podaną dokładnością", "-2350,00", "amount", "discount"];
        yield return ["Dokument z półpauzami", "123—456–32‑18", "nip", "company-tax"];
        yield return ["Przeniesiony numer", "123-456-\n32-18", "nip", "company-tax"];
        yield return ["Zapis odstępowy numeru", "123 - 456 - 32 - 18", "nip", "company-tax"];
        yield return ["Zawinięta nazwa", "Hurtowni\r\nTestowej", "name", "company-name"];
        yield return ["Pełna forma jednostki", "1,235 miliona", "amount", "estimate"];
        yield return ["Lokalny zapis tysięcy", "1.235 tys.", "amount", "estimate"];
        yield return ["Ujemny zapis ze spacją", "- 2 350", "amount", "discount"];
    }

    [Theory]
    [MemberData(nameof(ProtectedDrafts))]
    public void Draft_review_finds_a_confidential_value_at_the_right_position(string label, string value, string kind, string rule)
    {
        var prefix = "⚙ " + label + ". Szczegół: «";
        var text = prefix + value + "» powinien zostać rozpatrzony.";
        var result = ConfidentialTextReview.Check(text, Names, TaxIds, Amounts);
        var found = Assert.Single(result.Findings);
        Assert.Equal((rule, kind, prefix.Length, value.Length), (found.RuleId, found.Kind, found.Start, found.Length));
        Assert.Equal(value, text.Substring(found.Start, found.Length));
        Assert.Equal(64, result.Version.Length);
    }

    [Theory]
    [InlineData("Hurtownia Hurtowa jest w rejestrze.")]
    [InlineData("Drukarnia. Widziano Orła na plakacie.")]
    [InlineData("Drukarnia Orzełek złożyła uwagę.")]
    [InlineData("Identyfikator 11234563218 ma jedenaście cyfr.")]
    [InlineData("Numer 9473816202 pochodzi z innej kartoteki.")]
    [InlineData("Obciążenie 1,24 mln zostało zgłoszone.")]
    [InlineData("Obciążenie 1 234 567,88 zostało zgłoszone.")]
    [InlineData("Zmierzony odsetek to 95000%.")]
    [InlineData("Cena 2350 jest dodatnia.")]
    [InlineData("Wynik 95000A to opis pozycji magazynu.")]
    [InlineData("Zaliczka: 0 mln zł.")]
    [InlineData("W wykazie są dwie firmy: Hurtownia, Testowa.")]
    [InlineData("Hurtownia | 120 000 zł | Testowa.")]
    public void Clean_draft_passes(string text) =>
        Assert.Empty(ConfidentialTextReview.Check(text, Names, TaxIds, Amounts).Findings);

    [Theory]
    [InlineData("2026 ")]
    [InlineData("07.12.2026 ")]
    [InlineData("Pozycja 12 ")]
    public void Number_next_to_other_digits_keeps_its_position(string prefix)
    {
        const string nip = "123-456-32-18";
        var match = Assert.Single(ConfidentialTextReview.Check(prefix + nip + ".", Names, TaxIds, Amounts).Findings);
        Assert.Equal(("company-tax", prefix.Length, nip.Length), (match.RuleId, match.Start, match.Length));
    }

    [Theory]
    [InlineData("Wynik od 900 000 -1 234 567,89 PLN.")]
    [InlineData("Zapis walutowy PLN-1 234 567,89.")]
    public void Hyphen_after_a_number_or_currency_code_is_not_read_as_a_minus(string text)
    {
        const string amount = "1 234 567,89";
        var match = Assert.Single(ConfidentialTextReview.Check(text, Names, TaxIds, Amounts).Findings);
        Assert.Equal(("estimate", text.IndexOf(amount, StringComparison.Ordinal), amount.Length),
            (match.RuleId, match.Start, match.Length));
    }

    [Fact]
    public void Amount_rounded_to_whole_zlotys()
    {
        var match = Assert.Single(ConfidentialTextReview.Check("Oszacowano 1 234 568 PLN.", Names, TaxIds, Amounts).Findings);
        Assert.Equal("estimate", match.RuleId);
    }

    [Theory]
    [InlineData(125_000L, "Cena – ", "125 000", " zł.")]
    [InlineData(125_000L, "Oferta - ", "125 000", " zł.")]
    [InlineData(125_000L, "Załączniki:\n- ", "125 000", " zł.")]
    [InlineData(125_000L, "Zakres 100 000 – ", "125 000", " zł.")]
    [InlineData(125_000L, "Zakres 100 tys. – ", "125 tys.", " zł.")]
    [InlineData(125_000L, "(netto) - ", "125 000", " zł.")]
    [InlineData(42_000L, "W ofercie ", "42 tysiące", " zł.")]
    [InlineData(2_000_000L, "Limit ", "2 miliony", " zł.")]
    [InlineData(3_000_000_000L, "Wartość ", "3 miliardy", " zł.")]
    [InlineData(125_000L, "Stawka ", "125 tysie\u0328cy", " zł.")]
    [InlineData(1_250_000L, "Wartość ", "1,25 miliono\u0301w", " zł.")]
    [InlineData(125_000L, "Stawka ", "125 tys\u0301.", " zł.")]
    [InlineData(125_000L, "Cena ", "125000", "CHF.")]
    [InlineData(125_000L, "Cena ", "125000", "gbp.")]
    [InlineData(125_000L, "Cena ", "125000", "CZK.")]
    [InlineData(125_000L, "Cena ", "125000", "złotych.")]
    [InlineData(125_000L, "Cena '", "125 000", "'.")]
    [InlineData(500L, "100€-", "500", "€")]
    [InlineData(500L, "100 € -", "500", " €")]
    [InlineData(500L, "100$-", "500", "$")]
    [InlineData(500_000L, "100 tys.-", "500 tys.", "")]
    [InlineData(500_000L, "100 tys. -", "500 tys.", "")]
    [InlineData(500L, "Kwota: ", "500", "\n% podatku: 23")]
    [InlineData(500L, "Kwota: ", "500", "\r\n\r\n% podatku: 23")]
    [InlineData(500L, "Zestawienie PLN", "500", ".")]
    [InlineData(500L, "Zestawienie zł", "500", ".")]
    [InlineData(2_000_000L, "Zapis ", "2mln", "PLN")]
    [InlineData(2_000_000L, "Zapis ", "2 mln", "zł")]
    [InlineData(2_000_000L, "Uzgodniono z ", "2 milionami", " EUR")]
    [InlineData(50_000L, "Mowa o ", "50 tysiącach", " zł")]
    public void Amount_after_a_dash_with_a_full_multiplier_or_before_a_currency(long value, string prefix, string amount, string suffix)
    {
        var result = ConfidentialTextReview.Check(prefix + amount + suffix, new Dictionary<string, string>(),
            new Dictionary<string, string>(), new Dictionary<string, decimal> { ["price"] = value });
        var match = Assert.Single(result.Findings);
        Assert.Equal(("price", "amount", prefix.Length, amount.Length), (match.RuleId, match.Kind, match.Start, match.Length));
    }

    [Fact]
    public void Mathematical_sign_means_minus_and_an_ambiguous_dash_keeps_both_polarities()
    {
        const string negative = "− 125 000";
        const string ambiguous = "- 125 000";
        const string text = "Korekta: " + negative + " zł. Wykaz:\n" + ambiguous + " zł.";
        var result = ConfidentialTextReview.Check(text, new Dictionary<string, string>(), new Dictionary<string, string>(),
            new Dictionary<string, decimal> { ["positive"] = 125_000, ["negative"] = -125_000 });
        Assert.Collection(result.Findings,
            item => Assert.Equal(("negative", text.IndexOf(negative, StringComparison.Ordinal), negative.Length),
                (item.RuleId, item.Start, item.Length)),
            item => Assert.Equal(("negative", text.IndexOf(ambiguous, StringComparison.Ordinal), ambiguous.Length),
                (item.RuleId, item.Start, item.Length)),
            item => Assert.Equal(("positive", text.IndexOf(ambiguous, StringComparison.Ordinal) + 2, "125 000".Length),
                (item.RuleId, item.Start, item.Length)));
    }

    [Theory]
    [InlineData("-$500")]
    [InlineData("-€500")]
    [InlineData("-PLN 500")]
    [InlineData("‑500")]
    [InlineData("‒500")]
    public void Recognizes_a_negative_amount_with_a_typographic_sign_or_a_currency(string occurrence)
    {
        const string prefix = "Saldo: ";
        var result = ConfidentialTextReview.Check(prefix + occurrence + ".", new Dictionary<string, string>(),
            new Dictionary<string, string>(), new Dictionary<string, decimal> { ["debit"] = -500m });
        var item = Assert.Single(result.Findings);
        Assert.Equal(("debit", prefix.Length, occurrence.Length), (item.RuleId, item.Start, item.Length));
    }

    [Theory]
    [InlineData("€", "-500")]
    [InlineData("$", "-500")]
    [InlineData("£ ", "-500")]
    [InlineData("EUR ", "−500")]
    public void Minus_after_a_currency_is_part_of_a_negative_amount(string currency, string occurrence)
    {
        const string prefix = "Saldo: ";
        var result = ConfidentialTextReview.Check(prefix + currency + occurrence, new Dictionary<string, string>(),
            new Dictionary<string, string>(), new Dictionary<string, decimal> { ["debit"] = -500.20m, ["positive"] = 500m });
        var item = Assert.Single(result.Findings);
        Assert.Equal(("debit", prefix.Length + currency.Length, occurrence.Length), (item.RuleId, item.Start, item.Length));
    }

    [Fact]
    public void Hyphen_without_a_space_after_a_currency_code_matches_both_polarities()
    {
        const string text = "Saldo PLN-500.";
        var result = ConfidentialTextReview.Check(text, new Dictionary<string, string>(),
            new Dictionary<string, string>(), new Dictionary<string, decimal> { ["debit"] = -500m, ["positive"] = 500m });
        Assert.Collection(result.Findings,
            item => Assert.Equal(("debit", 9, 4), (item.RuleId, item.Start, item.Length)),
            item => Assert.Equal(("positive", 10, 3), (item.RuleId, item.Start, item.Length)));
    }

    [Theory]
    [InlineData("100 EUR 50 sztuk")]
    [InlineData("100,50€ 50")]
    [InlineData("100 tys. PLN 50")]
    public void Currency_after_the_first_number_does_not_round_the_next_one(string text)
    {
        var result = ConfidentialTextReview.Check(text, new Dictionary<string, string>(),
            new Dictionary<string, string>(), new Dictionary<string, decimal> { ["price"] = 50.20m });
        Assert.Empty(result.Findings);
    }

    [Theory]
    [InlineData("EUR ")]
    [InlineData("€")]
    public void Currency_before_an_amount_allows_a_rounded_comparison(string currency)
    {
        var result = ConfidentialTextReview.Check(currency + "500", new Dictionary<string, string>(),
            new Dictionary<string, string>(), new Dictionary<string, decimal> { ["price"] = 500.20m });
        var item = Assert.Single(result.Findings);
        Assert.Equal(("price", currency.Length, 3), (item.RuleId, item.Start, item.Length));
    }

    [Theory]
    [InlineData("Oprocentowanie 500 %.")]
    [InlineData("Oprocentowanie 500 tys. %.")]
    [InlineData("kodć500")]
    [InlineData("kodc\u0301500")]
    [InlineData("kodc\u0301950")]
    public void Percentage_and_a_number_attached_to_a_word_are_not_amounts(string text)
    {
        var result = ConfidentialTextReview.Check(text, new Dictionary<string, string>(),
            new Dictionary<string, string>(), new Dictionary<string, decimal> { ["price"] = 500m, ["total"] = 500_000m, ["other"] = 950m });
        Assert.Empty(result.Findings);
    }

    [Theory]
    [InlineData("Kowalski, Nowak i Wspólnicy", "KOWALSKI, NOWAK I WSPÓLNICY")]
    [InlineData("Alfa (Polska)", "Alfa (Polska)")]
    [InlineData("Alfa / Beta", "Alfa / Beta")]
    [InlineData("Polbud.com", "Polbud.com")]
    [InlineData("Hurtownia sp. z o.o. Testowa", "Hurtowni sp. z o.o. Testowej")]
    [InlineData("BOX Partner", "BOX Partnera")]
    [InlineData("AX Logistyka", "AX Logistyki")]
    [InlineData("SP", "SP")]
    [InlineData("JAN KOWALSKI", "Janem Kowalskim")]
    [InlineData("Kowalski, Nowak", "Kowalskiego,\u00a0  Nowaka")]
    [InlineData("B2X", "b2x")]
    [InlineData("Kowalska-Nowak", "Kowalskiej-\r\nNowak")]
    [InlineData("Alfa-Beta", "Alfa-\nBeta")]
    public void Name_with_punctuation_and_an_abbreviation_have_a_range(string name, string occurrence)
    {
        const string prefix = "Organizacja: ";
        var result = ConfidentialTextReview.Check(prefix + occurrence + ".", new Dictionary<string, string> { ["company"] = name },
            new Dictionary<string, string>(), new Dictionary<string, decimal>());
        var item = Assert.Single(result.Findings);
        Assert.Equal(("company", "name", prefix.Length, occurrence.Length), (item.RuleId, item.Kind, item.Start, item.Length));
    }

    [Theory]
    [InlineData("Alfa Beta", "Alfa sp. z o.o. Beta złożyła ofertę.")]
    [InlineData("Alfa Beta", "Alfa s.a. Beta złożyła ofertę.")]
    [InlineData("Alfa Beta", "Alfa . Beta złożyła ofertę.")]
    [InlineData("Alfa Beta", "Alfa\r\n\r\nBeta złożyła ofertę.")]
    [InlineData("Alfa Beta", "Alfa\tBeta")]
    [InlineData("BOX Partner", "Boks Partner jest w rejestrze.")]
    [InlineData("AXA", "Aksa złożyła ofertę.")]
    [InlineData("SP", "SPX złożył ofertę.")]
    [InlineData("Alfa.pl", "To była Alfa. PL nie podpisało umowy.")]
    [InlineData("Alfa.pl", "To była Alfa.\nPL nie podpisało umowy.")]
    [InlineData("Tax", "Taksa za czynność.")]
    [InlineData("Axa", "Aksa złożyła ofertę.")]
    [InlineData("Taksa", "TAX to skrót.")]
    [InlineData("B2X", "B2KS złożył ofertę.")]
    [InlineData("X5", "KS5 jest innym oznaczeniem.")]
    [InlineData("Kowalska-Nowak", "Kowalska\n- Nowak jest osobną pozycją.")]
    public void Sentence_boundary_and_an_abbreviation_separate_different_names(string name, string text)
    {
        var result = ConfidentialTextReview.Check(text, new Dictionary<string, string> { ["company"] = name },
            new Dictionary<string, string>(), new Dictionary<string, decimal>());
        Assert.Empty(result.Findings);
    }

    [Theory]
    [InlineData("biuro@example.pl\n")]
    [InlineData("www.example.pl - ")]
    [InlineData("Kraj: PL\r\n")]
    [InlineData("Kod: PL. ")]
    [InlineData("NIP.PL")]
    [InlineData("nr.PL")]
    [InlineData("https://example.pl/pl ")]
    [InlineData("język: pl - ")]
    [InlineData("Language: PL ")]
    [InlineData("Je\u0328zyk: PL ")]
    [InlineData("Język:\tPL ")]
    public void Domains_and_labels_are_not_part_of_the_nip_range(string prefix)
    {
        const string nip = "123-456-32-18";
        var entry = Assert.Single(ConfidentialTextReview.Check(prefix + nip + ".", Names, TaxIds, Amounts).Findings);
        Assert.Equal(("company-tax", "nip", prefix.Length, nip.Length), (entry.RuleId, entry.Kind, entry.Start, entry.Length));
    }

    [Theory]
    [InlineData("kodc\u03011234563218")]
    [InlineData("1234563218\u0301")]
    public void Combining_marks_are_part_of_the_word_being_split(string text) =>
        Assert.Empty(ConfidentialTextReview.Check(text, Names, TaxIds, Amounts).Findings);

    [Fact]
    public void Overlapping_names_keep_different_positions_without_duplicates()
    {
        var result = ConfidentialTextReview.Check("Miu Miu Miu", new Dictionary<string, string> { ["company"] = "Miu Miu" },
            new Dictionary<string, string>(), new Dictionary<string, decimal>());
        Assert.Equal([(0, 7), (4, 7)], result.Findings.Select(item => (item.Start, item.Length)));
    }

    [Fact]
    public void Version_binds_the_exact_draft_and_the_current_rules()
    {
        const string text = "Pismo zawiera kwotę 1,23 mln.";
        var baseline = ConfidentialTextReview.Check(text, Names, TaxIds, Amounts);
        var changed = ConfidentialTextReview.Check(text + " ", Names, TaxIds, Amounts);
        var changedRule = ConfidentialTextReview.Check(text, Names, TaxIds, new Dictionary<string, decimal>(Amounts)
        {
            ["estimate"] = 1_234_555m,
        });
        var reordered = ConfidentialTextReview.Check(text, Names.Reverse().ToDictionary(), TaxIds, Amounts.Reverse().ToDictionary());
        Assert.NotEqual(baseline.Version, changed.Version);
        Assert.NotEqual(baseline.Version, changedRule.Version);
        Assert.Equal(baseline.Findings, changed.Findings);
        Assert.Equal(baseline.Version, reordered.Version);
        var whitespaceEquivalent = new Dictionary<string, decimal>(Amounts) { ["advisory"] = 95_000.00m };
        Assert.Equal(baseline.Version, ConfidentialTextReview.Check(text, Names, TaxIds, whitespaceEquivalent).Version);
        Assert.Throws<System.Text.EncoderFallbackException>(() =>
            ConfidentialTextReview.Check(text, new Dictionary<string, string> { ["wadliwy\ud800"] = "Próba" }, TaxIds, Amounts));
    }
}

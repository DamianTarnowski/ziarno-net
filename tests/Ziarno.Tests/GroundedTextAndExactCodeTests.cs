using System.Diagnostics;
using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>
/// Strict verification of the grounding of proposals and reports (<see cref="AnswerVerifier.VerifyGroundedText"/>) and strict
/// matching of evidence marks and reference codes (<see cref="AnswerVerifier.FindExactCodeMatches(string, string, ExactCodeMatchOptions?)"/>).
/// </summary>
public sealed class GroundedTextAndExactCodeTests
{
    [Fact]
    public void VerifyGroundedText_fails_closed_for_empty_and_invisible_sources_brackets_Unicode_small_numbers_and_quotes()
    {
        // Fail-closed: missing sources, whitespace, BOM, ZWSP, BiDi, or unpaired surrogates never return Grounded.
        Assert.Equal(GroundedTextStatus.NoSources, AnswerVerifier.VerifyGroundedText("Poprawiono opis stanowiska.", []).Status);
        Assert.Equal(GroundedTextStatus.NoSources, AnswerVerifier.VerifyGroundedText("Poprawiono opis stanowiska.", ["   ", "\t\n"]).Status);
        Assert.Equal(GroundedTextStatus.NoSources, AnswerVerifier.VerifyGroundedText("Poprawiono opis stanowiska.", ["\uFEFF", "\u200B", "\u00AD", "\uD800", null!]).Status);

        // Fail-closed: empty or invisible text under verification.
        var emptyText = AnswerVerifier.VerifyGroundedText("   ", ["Zespół sprzedaży w Warszawie."]);
        Assert.False(emptyText.IsGrounded);
        Assert.Equal(GroundedTextStatus.EmptyText, emptyText.Status);
        Assert.Equal(1, emptyText.SourceCount);
        Assert.Equal(GroundedTextStatus.EmptyText, AnswerVerifier.VerifyGroundedText(null, ["Zespół."]).Status);
        Assert.Equal(GroundedTextStatus.EmptyText, AnswerVerifier.VerifyGroundedText("\u200B\uFEFF", ["Zespół."]).Status);

        // Numbers in [n] brackets are not masked with the default RespectCitations = false (closes the bypass [45]%, [3] years, [12.5] million).
        var bracketBypass = AnswerVerifier.VerifyGroundedText(
            "Wzrost o [45]% w [3] lata, zysk [12,5] mln.",
            ["Pracowałem w dziale logistyki."]);
        Assert.False(bracketBypass.IsGrounded);
        Assert.Equal(GroundedTextStatus.UngroundedClaims, bracketBypass.Status);
        Assert.Equal(3, bracketBypass.UnsupportedClaims.Count);

        // Unicode digits outside the BMP (mathematical bold 𝟒𝟓 U+1D7D2/U+1D7D3), full-width digits, and hidden characters in numbers do not bypass the check.
        var astralBypass = AnswerVerifier.VerifyGroundedText(
            "Wzrost sprzedaży o \U0001D7D2\U0001D7D3% oraz 4\u200B5 projektów i ７．５ mln.",
            ["Pracowałem w dziale sprzedaży (4 osoby, 5 zadań)."]);
        Assert.False(astralBypass.IsGrounded);
        Assert.Equal(GroundedTextStatus.UngroundedClaims, astralBypass.Status);
        Assert.Contains(astralBypass.UnsupportedClaims, c => c.Text == "45%");
        Assert.Contains(astralBypass.UnsupportedClaims, c => c.Text == "45");
        Assert.Contains(astralBypass.UnsupportedClaims, c => c.Text == "7.5 mln");
        // Start indexes are mapped back to UTF-16 positions in the original text.
        var astralClaim = astralBypass.UnsupportedClaims.Single(c => c.Text == "45%");
        Assert.Equal('\uD835', "Wzrost sprzedaży o \U0001D7D2\U0001D7D3% oraz 4\u200B5 projektów i ７．５ mln."[astralClaim.Start]);

        // Small numbers 0–10, dates, times, rounding, and inflected quotes.
        var sources = new[]
        {
            "Prowadziłem wdrożenia ERP dla klientów z branży logistycznej od 15.03.2022 o 09:00. Skróciłem czas raportowania o 25%.",
        };

        var inventedSmallInt = AnswerVerifier.VerifyGroundedText(
            "Prowadziłem 3 wdrożenia ERP i skróciłem czas raportowania o 25%.",
            sources);
        Assert.Equal(GroundedTextStatus.UngroundedClaims, inventedSmallInt.Status);
        Assert.Single(inventedSmallInt.UnsupportedClaims);
        Assert.Equal("3", inventedSmallInt.UnsupportedClaims[0].Text);

        var badDateAndTime = AnswerVerifier.VerifyGroundedText(
            "Start projektu 16.03.2022 o godzinie 14:30.",
            sources);
        Assert.Equal(GroundedTextStatus.UngroundedClaims, badDateAndTime.Status);
        Assert.Equal(2, badDateAndTime.UnsupportedClaims.Count);

        var roundedRejected = AnswerVerifier.VerifyGroundedText("Skróciłem czas raportowania o ok. 30%.", sources);
        Assert.Equal(GroundedTextStatus.UngroundedClaims, roundedRejected.Status);

        var roundedAllowed = AnswerVerifier.VerifyGroundedText(
            "Skróciłem czas raportowania o ok. 30%.",
            sources,
            new GroundedTextOptions { AllowRounding = true });
        Assert.True(roundedAllowed.IsGrounded);
        Assert.Contains(roundedAllowed.Claims, c => c.Kind == ClaimKind.Number && c.Supported && c.Approximate);

        var inflectedRejected = AnswerVerifier.VerifyGroundedText(
            "Użytkownik wspomniał o „wdrożeniu ERP” oraz oszczędności 25%.",
            sources);
        Assert.Equal(GroundedTextStatus.UngroundedClaims, inflectedRejected.Status);
        Assert.Contains(inflectedRejected.UnsupportedClaims, c => c.Kind == ClaimKind.Quote);

        // Opt-in IgnoreSmallIntegers + AllowInflectedQuotes: the inflected form „wdrożeniu ERP” gives Approximate = true.
        var inflectedAllowed = AnswerVerifier.VerifyGroundedText(
            "Prowadziłem 3 „wdrożeniu ERP” oraz 25%.",
            sources,
            new GroundedTextOptions { IgnoreSmallIntegers = true, AllowInflectedQuotes = true });
        Assert.True(inflectedAllowed.IsGrounded);
        Assert.Contains(inflectedAllowed.Claims, c => c.Kind == ClaimKind.Quote && c.Supported && c.Approximate);

        // Verbatim quote + date + percentage -> Grounded.
        var literalGrounded = AnswerVerifier.VerifyGroundedText(
            "Użytkownik wspomniał o „wdrożenia ERP dla klientów” od 15.03.2022 i oszczędności 25%.",
            sources);
        Assert.True(literalGrounded.IsGrounded);
        Assert.Equal(3, literalGrounded.Claims.Count);
        Assert.Empty(literalGrounded.UnsupportedClaims);
        Assert.Contains("grounded", literalGrounded.Describe(), StringComparison.OrdinalIgnoreCase);

        // RespectCitations + RequireValidCitedSource.
        var badCitation = AnswerVerifier.VerifyGroundedText(
            "Oszczędność wyniosła 25% [9].",
            sources,
            new GroundedTextOptions { RespectCitations = true, RequireValidCitedSource = true });
        Assert.Equal(GroundedTextStatus.UngroundedClaims, badCitation.Status);
    }

    [Fact]
    public void VerifyGroundedText_checks_RequiredExcerpt_value_equality_options_and_descriptions()
    {
        var cvText = "Doświadczenie:\nSpecjalista ds. obsługi klienta — prowadzenie szkoleń wstępnych.\nUmiejętności: Excel, SQL.";
        var profileText = "W profilu użytkownik podał 4 lata pracy w logistyce i wynik 98% terminowości.";

        var editOpts = new GroundedTextOptions
        {
            RequiredExcerpt = "prowadzenie szkoleń wstępnych",
            RequiredExcerptTarget = cvText,
            RequireUniqueExcerpt = true,
        };

        var validEdit1 = AnswerVerifier.VerifyGroundedText(
            "Specjalista ds. obsługi klienta (4 lata w logistyce, 98% terminowości) — prowadzenie szkoleń wstępnych.",
            [cvText, profileText],
            editOpts);
        var validEdit2 = AnswerVerifier.VerifyGroundedText(
            "Specjalista ds. obsługi klienta (4 lata w logistyce, 98% terminowości) — prowadzenie szkoleń wstępnych.",
            [cvText, profileText],
            editOpts);

        Assert.True(validEdit1.IsGrounded);
        Assert.True(validEdit1.RequiredExcerptLocation!.Found);
        Assert.True(validEdit1.RequiredExcerptLocation.IsUnique);
        Assert.Null(validEdit1.RequiredExcerptSourceIndex);
        Assert.Empty(validEdit1.RequiredExcerptMatchingSources);
        // Value equality and GetHashCode on GroundedTextCheck, QuoteLocation, and QuoteMatch.
        Assert.Equal(validEdit1, validEdit2);
        Assert.Equal(validEdit1.GetHashCode(), validEdit2.GetHashCode());

        // Missing excerpt + invented number: Describe() covers both problems.
        var missingBefore = AnswerVerifier.VerifyGroundedText(
            "Dodano zmyślony wynik 42% poprawy.",
            [cvText, profileText],
            new GroundedTextOptions
            {
                RequiredExcerpt = "4 lata pracy w logistyce",
                RequiredExcerptTarget = cvText,
            });
        Assert.Equal(GroundedTextStatus.MissingRequiredExcerpt, missingBefore.Status);
        Assert.Single(missingBefore.UnsupportedClaims);
        Assert.Contains("42%", missingBefore.Describe(), StringComparison.Ordinal);

        // Ambiguous excerpt with RequireUniqueExcerpt = true -> AmbiguousRequiredExcerpt.
        var dupTarget = "Punkt A: szkolenie zespołu.\nPunkt B: szkolenie zespołu.";
        var ambiguous = AnswerVerifier.VerifyGroundedText(
            "Uporządkowano szkolenie zespołu.",
            [dupTarget],
            new GroundedTextOptions
            {
                RequiredExcerpt = "szkolenie zespołu",
                RequiredExcerptTarget = dupTarget,
                RequireUniqueExcerpt = true,
            });
        Assert.Equal(GroundedTextStatus.AmbiguousRequiredExcerpt, ambiguous.Status);
        Assert.Equal(2, ambiguous.RequiredExcerptLocation!.MatchCount);
        Assert.Contains("ambiguous", ambiguous.Describe(), StringComparison.OrdinalIgnoreCase);

        // A quote is not stitched together across two separate user messages.
        var turns = new[]
        {
            "Pierwsza wypowiedź dotyczyła planowania dostaw w magazynie.",
            "Druga wypowiedź dotyczyła negocjacji stawek z przewoźnikiem.",
        };
        var stitched = AnswerVerifier.VerifyGroundedText(
            "Warto rozwinąć temat planowania dostaw.",
            turns,
            new GroundedTextOptions { RequiredExcerpt = "planowania dostaw […] negocjacji stawek" });
        Assert.Equal(GroundedTextStatus.MissingRequiredExcerpt, stitched.Status);

        // Excerpt in the second message: points to index 1; in two sources with RequireUniqueExcerpt -> AmbiguousRequiredExcerpt.
        var foundSecond = AnswerVerifier.VerifyGroundedText(
            "Warto rozwinąć opis negocjacji stawek.",
            turns,
            new GroundedTextOptions { RequiredExcerpt = "negocjacji stawek z przewoźnikiem", RequireUniqueExcerpt = true });
        Assert.True(foundSecond.IsGrounded);
        Assert.Equal(1, foundSecond.RequiredExcerptSourceIndex);
        Assert.Equal([1], foundSecond.RequiredExcerptMatchingSources);

        var ambiguousAcross = AnswerVerifier.VerifyGroundedText(
            "Wspomniano o planowaniu dostaw.",
            ["Zajmowałem się planowaniem dostaw.", "Ponownie planowaniem dostaw w 2025."],
            new GroundedTextOptions { RequiredExcerpt = "planowaniem dostaw", RequireUniqueExcerpt = true });
        Assert.Equal(GroundedTextStatus.AmbiguousRequiredExcerpt, ambiguousAcross.Status);
        Assert.Equal([0, 1], ambiguousAcross.RequiredExcerptMatchingSources);

        // RequiredExcerpt-only mode (CheckNumbers = false, CheckQuotes = false) and quotes-only mode (CheckNumbers = false).
        var excerptOnly = AnswerVerifier.VerifyGroundedText(
            "Propozycja z liczbą 999.",
            turns,
            new GroundedTextOptions { CheckNumbers = false, CheckQuotes = false, RequiredExcerpt = "planowania dostaw w magazynie" });
        Assert.True(excerptOnly.IsGrounded);
        Assert.Empty(excerptOnly.Claims);

        var quotesOnly = AnswerVerifier.VerifyGroundedText(
            "Cytat „planowania dostaw” i liczba 999.",
            turns,
            new GroundedTextOptions { CheckNumbers = false, CheckQuotes = true });
        Assert.True(quotesOnly.IsGrounded);
        Assert.Single(quotesOnly.Claims);

        // Fail-closed validation of all options.
        Assert.Throws<ArgumentNullException>(() => AnswerVerifier.VerifyGroundedText("x", null!));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { CheckNumbers = false, CheckQuotes = false }));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { RequireValidCitedSource = true }));
        Assert.Throws<ArgumentOutOfRangeException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { MaxQuoteSpan = 0 }));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { RequiredExcerpt = "\u200B" }));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { RequiredExcerptTarget = "x" }));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { RequireUniqueExcerpt = true }));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { ExcerptLocateOptions = new QuoteLocateOptions() }));
        Assert.Throws<ArgumentOutOfRangeException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { RequiredExcerpt = "abc", ExcerptLocateOptions = new QuoteLocateOptions { MinQuoteLetters = 0 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { RequiredExcerpt = "abc", ExcerptLocateOptions = new QuoteLocateOptions { MaxMatches = 0 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => AnswerVerifier.VerifyGroundedText("x", ["x"], new GroundedTextOptions { RequiredExcerpt = "abc", ExcerptLocateOptions = new QuoteLocateOptions { MaxQuoteSpan = 0 } }));
    }

    [Fact]
    public void FindExactCodeMatches_enforces_strict_Unicode_NFD_emoji_and_dash_boundaries_and_performance()
    {
        // Exhibit mark pattern: exact KL-506 with punctuation and a VS16 emoji matches;
        // longer codes, slashes (including U+2044), SHY, NFD diacritics before a period or colon, Roman Nl numerals, and ./ :: chains do not.
        var text = "\uFEFFKL-506: koperta główna. Zobacz (KL-506), „KL-506.”, KL-506..., KL-506—zabezpieczono oraz ⚠️KL-506.\n"
            + "Odrzucane: KL-5067, KL-506A, XKL-506, KL-506/2, 2/KL-506, KL-506\u20442, KL-506\uFF0D2, "
            + "KL-506-2, A-KL-506, KL-506-KL-506, KL-506–2, KL-506_2, KL-506.2, 2.KL-506, KL-506:2, A:KL-506, "
            + "KL-506./2, KL-506.-2, KL-506::2, A::KL-506, a\u0328.KL-506, e\u0301:KL-506, KL-506.\u03012, "
            + "KL-506\u00AD\n7, KL-506Ⅱ, kl-506, Kl-506, KL-506\u200B7, A\u200BKL-506, KL-506\u0301, KL-506\U0001D7D5, KL–506.";

        var result = AnswerVerifier.FindExactCodeMatches("  KL-506  ", text);
        Assert.Equal("KL-506", result.Code);
        Assert.True(result.Found);
        Assert.False(result.MatchesTruncated);
        Assert.Equal(6, result.MatchCount);
        foreach (var m in result.Matches)
        {
            Assert.Equal("KL-506", m.MatchedText);
            Assert.Equal("KL-506", text.Substring((int)m.Start, m.Length));
            Assert.Null(m.Page);
            Assert.Null(m.PageStart);
        }

        // NormalizeDashes = true: accepts the en dash KL–506 (and the reverse: a query with an en dash matches a plain hyphen), still with strict boundaries.
        var dashNorm = AnswerVerifier.FindExactCodeMatches("KL-506", text, new ExactCodeMatchOptions { NormalizeDashes = true });
        Assert.Equal(7, dashNorm.MatchCount);
        Assert.Equal("KL–506", dashNorm.Matches[^1].MatchedText);
        Assert.Equal(7, AnswerVerifier.FindExactCodeMatches("KL–506", text, new ExactCodeMatchOptions { NormalizeDashes = true }).MatchCount);

        // IgnoreCase + NormalizeDashes with Polish characters.
        var plText = "Karta łódź–1 oraz ŁÓDŹ-1 i odrzucone łódź-12.";
        var plMatches = AnswerVerifier.FindExactCodeMatches("ŁÓDŹ-1", plText, new ExactCodeMatchOptions { IgnoreCase = true, NormalizeDashes = true });
        Assert.Equal(2, plMatches.MatchCount);

        // Codes with unusual hyphens and symbols: consecutive hyphens, a leading or trailing hyphen, hyphens only, case numbers, and .NET / C#.
        Assert.Equal(1, AnswerVerifier.FindExactCodeMatches("KL--506", "X KL–-506 Y", new ExactCodeMatchOptions { NormalizeDashes = true }).MatchCount);
        Assert.Equal(1, AnswerVerifier.FindExactCodeMatches("-506", "X –506 Y", new ExactCodeMatchOptions { NormalizeDashes = true }).MatchCount);
        Assert.Equal(1, AnswerVerifier.FindExactCodeMatches("---", "X ––– Y ---- Z", new ExactCodeMatchOptions { NormalizeDashes = true }).MatchCount);
        Assert.Equal(1, AnswerVerifier.FindExactCodeMatches("III KK 6/14", "Powołano III KK 6/14 wobec III KK 6/140 i III KK 6/14/2.").MatchCount);
        Assert.Equal(1, AnswerVerifier.FindExactCodeMatches("FV/2026/17", "Faktura FV/2026/17 i korekta FV/2026/17/2.").MatchCount);
        Assert.Equal(1, AnswerVerifier.FindExactCodeMatches(".NET", "Platforma .NET oraz ASP.NET.").MatchCount);
        Assert.Equal(1, AnswerVerifier.FindExactCodeMatches("C#", "Język C# oraz C#2.").MatchCount);
        Assert.Equal(2, AnswerVerifier.FindExactCodeMatches("KL-506", "(KL-506),(KL-506)").MatchCount);

        // Linear O(N) performance on repetitive input and a code with hyphens.
        var bigDashes = string.Concat(Enumerable.Repeat(new string('-', 127) + " ", 2_000));
        var bigRepeat = string.Concat(Enumerable.Repeat("A-", 100_000));
        var sw = Stopwatch.StartNew();
        Assert.False(AnswerVerifier.FindExactCodeMatches(new string('-', 128), bigDashes, new ExactCodeMatchOptions { NormalizeDashes = true }).Found);
        Assert.False(AnswerVerifier.FindExactCodeMatches(string.Concat(Enumerable.Repeat("A-", 60)) + "B", bigRepeat, new ExactCodeMatchOptions { NormalizeDashes = true }).Found);
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"The search took too long: {sw.Elapsed}.");

        // Fail-closed validation.
        Assert.Throws<ArgumentNullException>(() => AnswerVerifier.FindExactCodeMatches("KL-506", (string)null!));
        Assert.Throws<ArgumentNullException>(() => AnswerVerifier.FindExactCodeMatches(null!, text));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.FindExactCodeMatches("   ", text));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.FindExactCodeMatches("KL\n506", text));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.FindExactCodeMatches("KL\u2028506", text));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.FindExactCodeMatches("KL\u202E506", text));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.FindExactCodeMatches("KL\uD800506", text));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.FindExactCodeMatches("\u0301KL", text));
        Assert.Throws<ArgumentException>(() => AnswerVerifier.FindExactCodeMatches(new string('A', 129), text));
        Assert.Throws<ArgumentOutOfRangeException>(() => AnswerVerifier.FindExactCodeMatches("KL-506", text, new ExactCodeMatchOptions { MaxMatches = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => AnswerVerifier.FindExactCodeMatches("KL-506", text, new ExactCodeMatchOptions { MaxMatches = 100_001 }));
    }

    [Fact]
    public void FindExactCodeMatches_on_pages_maps_PageStart_and_VerifySpan_without_stitching_and_with_equality()
    {
        // Empty page list, and no match across a page boundary (KL- on page 1, 506 on page 2).
        Assert.False(AnswerVerifier.FindExactCodeMatches("PL-604", Array.Empty<SourcePage>()).Found);
        var crossPage = new List<SourcePage>
        {
            new(1, "Końcówka strony PL-"),
            new(2, "604 na początku kolejnej."),
            null!,
        };
        Assert.False(AnswerVerifier.FindExactCodeMatches("PL-604", crossPage).Found);

        var pages = new List<SourcePage>
        {
            new(1, "Spis zawartości tomu: PL-604 na taśmie koperty."),
            new(2, "Karta bez oznaczenia — tylko fałszywe PL-604/2 oraz PL-6049."),
            new(5, "Zapis magazynowy: przyjęto [PL-604] oraz duplikat (PL-604)."),
            new(9, "Końcowy wykaz: PL-604."),
        };

        var all1 = AnswerVerifier.FindExactCodeMatches("PL-604", pages);
        var all2 = AnswerVerifier.FindExactCodeMatches("PL-604", pages);
        Assert.Equal(all1, all2);
        Assert.Equal(all1.GetHashCode(), all2.GetHashCode());
        Assert.Equal(4, all1.MatchCount);
        Assert.False(all1.MatchesTruncated);
        Assert.Equal([1, 5, 9], all1.MatchedPages);

        // Every match from a page has an exact PageStart that AnswerVerifier.VerifySpan + ComputePageHash can verify.
        foreach (var match in all1.Matches)
        {
            var page = pages.Single(p => p.Number == match.Page);
            var hash = AnswerVerifier.ComputePageHash(page.Text);
            var verified = AnswerVerifier.VerifySpan(pages, match.Page!.Value, match.PageStart!.Value, match.Length, expectedText: "PL-604", expectedPageHash: hash);
            Assert.True(verified.IsVerified);
            Assert.Equal("PL-604", verified.ActualText);
        }

        // Exactly MaxMatches = 4 does NOT set MatchesTruncated; MaxMatches = 3 sets MatchesTruncated = true.
        var exactCap = AnswerVerifier.FindExactCodeMatches("PL-604", pages, new ExactCodeMatchOptions { MaxMatches = 4 });
        Assert.Equal(4, exactCap.MatchCount);
        Assert.False(exactCap.MatchesTruncated);

        var capped = AnswerVerifier.FindExactCodeMatches("PL-604", pages, new ExactCodeMatchOptions { MaxMatches = 3 });
        Assert.Equal(3, capped.MatchCount);
        Assert.True(capped.MatchesTruncated);
        Assert.False(capped.IsUnique);
        Assert.Equal([1, 5], capped.MatchedPages);
    }
}

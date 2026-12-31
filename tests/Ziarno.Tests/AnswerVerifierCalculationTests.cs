using System.Diagnostics;
using Ziarno.Verification;

namespace Ziarno.Tests;

/// <summary>Calculations made by the model: an unsupported number that follows from numbers of the source.</summary>
public class AnswerVerifierCalculationTests
{
    private const string Payslip = "Płaca zasadnicza 9 400,00\nPremia 1 250,00\nSkładki społeczne -1 460,12\nZaliczka na podatek -687,00\nSkładka zdrowotna -827,09\nZajęcie komornicze -850,00\nKorekta -115,40";

    [Theory]
    [InlineData("Razem 10 650,00 zł: 9 400,00 zł płacy i 1 250,00 zł premii.", Payslip, "10 650,00", "9 400,00 + 1 250,00")]
    [InlineData("Płaca 9 400 zł i premia 1 250 zł, razem 10 650 zł.", Payslip, "10 650", "9 400 + 1 250")]
    [InlineData("Potrącono 3 939,61 zł:\n- składki 1 460,12 zł\n- podatek 687,00 zł\n- zdrowotna 827,09 zł\n- komornik 850,00 zł\n- korekta 115,40 zł", Payslip,
        "3 939,61", "1 460,12 + 687,00 + 827,09 + 850,00 + 115,40")]
    [InlineData("Płaca jest wyższa od premii o 8 150,00 zł (9 400,00 zł i 1 250,00 zł).", Payslip, "8 150,00", "9 400,00 − 1 250,00")]
    [InlineData("Poziom spadł z 312 cm do 288 cm, czyli o 24 cm.", "28.12: 312 cm\n30.12: 288 cm", "24", "312 − 288")]
    [InlineData("Plan to 60 000 zł, wydano 68 520 zł, czyli 114,2% planu.", "Rezerwa: plan 60 000 zł, wydano 68 520 zł", "114,2%", "68 520 / 60 000")]
    [InlineData("Przychody spadły o ok. 3,6%.", "| Pozycja | 2025 | 2024 |\n|---|---|---|\n| Przychody | 1 842 300,50 | 1 910 780,00 |", "3,6%", "(1 910 780,00 − 1 842 300,50) / 1 910 780,00")]
    [InlineData("Koszty wzrosły o 57 040,65 zł.", "| Pozycja | 2025 | 2024 |\n|---|---|---|\n| Koszty | 1 926 620,65 | 1 869 580,00 |", "57 040,65", "1 926 620,65 − 1 869 580,00")]
    [InlineData("Północ +6,1%, wschód −11,8%, różnica to 17,9 pkt proc.", "Północ 6,1%, wschód -11,8%", "17,9", "6,1% + 11,8%")]
    [InlineData("Napłynęło 952 tys. zł: 342 tys. zł i 610 tys. zł.", "Przepływy (tys. zł): operacyjne 342, finansowe 610", "952 tys.", "342 tys. + 610 tys.")]
    [InlineData("The total is $10,650: $9,400 of salary and $1,250 of bonus.", "Salary: $9,400\nBonus: $1,250", "10,650", "9,400 + 1,250")]
    [InlineData("EUR 10,650 in total: EUR 9,400 of salary and a EUR 1,250 bonus.", "Salary: EUR 9,400\nBonus: EUR 1,250", "10,650", "9,400 + 1,250")]
    [InlineData("Netto 1 200,00 zł i VAT 276,00 zł, brutto 1 476,00 zł.", "{\"netto\":1200.00,\"vat\":276.00}", "1 476,00", "1 200,00 + 276,00")]
    [InlineData("Wynik to -45 210,50 zł.", "Przychody 152 300,00; koszty 197 510,50", "-45 210,50", "152 300,00 − 197 510,50")]
    [InlineData("Strata wyniosła 45 210,50 zł.", "Przychody 152 300,00; koszty -197 510,50", "45 210,50", "197 510,50 − 152 300,00")]
    [InlineData("Razem potrącono 2 147,12 zł.", "Składki -1 460,12; podatek -687,00", "2 147,12", "1 460,12 + 687,00")]
    [InlineData("Zmiana wynosi -3,6%.", "| Pozycja | 2024 | 2025 |\n|---|---|---|\n| Przychody | 1 910 780,00 | 1 842 300,50 |", "-3,6%", "(1 842 300,50 − 1 910 780,00) / 1 910 780,00")]
    [InlineData("Razem 2 500,00 zł (styczeń 1 250,00 zł, luty 1 250,00 zł).", "Styczeń 1 250,00\nLuty 1 250,00", "2 500,00", "1 250,00 + 1 250,00")]
    [InlineData("Napłynęło 952 tys. zł.", "Przepływy (tys. zł): operacyjne 342, finansowe 610", "952 tys.", "342 + 610")]
    [InlineData("The total is about $45,000 ($24,610 salary and $20,420 bonus).", "Salary: $24,610\nBonus: $20,420", "45,000", "24,610 + 20,420")]
    [InlineData("The total is $45,000.", "Salary: $24,610, bonus: $20,390", "45,000", "24,610 + 20,390")]
    [InlineData("Napłynęło 952 000 zł.", "Przepływy (tys. zł): operacyjne 342, finansowe 610", "952 000", "(342 + 610) × 1000")]
    [InlineData("Łącznie 62,5%: A 25,1%, B 20,2%, C 17,2%.", "A 25,1%\nB 20,2%\nC 17,2%", "62,5%", "25,1% + 20,2% + 17,2%")]
    [InlineData("Wydano 100% planu (plan 60 000 zł, wydano 60 000 zł).", "Plan 60 000 zł, wydano 60 000 zł", "100%", "60 000 / 60 000")]
    [InlineData("Strata to 20,4% przychodów.", "Przychody 1 000,00 zł, wynik -204,00 zł", "20,4%", "204,00 / 1 000,00")]
    public void Number_calculated_from_the_source_has_its_calculation_but_no_support(string answer, string source, string claim, string calculation)
    {
        var check = AnswerVerifier.Verify(answer, [source]);

        var unsupported = Assert.Single(check.Unsupported);
        Assert.Equal((claim, calculation), (unsupported.Text, unsupported.Calculation));
        Assert.False(check.AllSupported);
        Assert.Contains($"{claim} (= {calculation})", check.Describe(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Razem 10 560,00 zł: 9 400,00 zł płacy i 1 250,00 zł premii.", Payslip, "10 560,00")]                       // an error in the addition
    [InlineData("Poziom spadł z 312 cm do 288 cm, czyli o 34 cm.", "28.12: 312 cm\n30.12: 288 cm", "34")]
    [InlineData("Zysk wyniósł 45 210,50 zł.\nWpłynęło 152 300,00 zł, wydano 197 510,50 zł.",
        "{\"przychody\":152300.0,\"koszty\":197510.5,\"wynik\":-45210.5}", "45 210,50")]                                     // a lost minus sign
    [InlineData("Do zapłaty 1 476,00 EUR: 1 200,00 zł netto i 276,00 zł VAT.", "Netto 1 200,00 zł, VAT 276,00 zł, brutto 1 476,00 zł", "1 476,00 EUR")]
    [InlineData("Kara to 750 zł.", "Opłata 500 zł za przyłącze.\nZa każdą sztukę ponad limit 250 zł.", "750")]               // operands from different rows of the source
    [InlineData("Dostarczono 24 sztuki.\nPoziom spadł z 312 cm do 288 cm.", "28.12: 312 cm\n30.12: 288 cm", "24")]           // a short number with operands in another line
    [InlineData("Termin to 21 dni.", "Termin 14 dni, przedłużenie 7 dni", "21 dni")]
    [InlineData("Odczyty z 28.12 i 29.12, a razem 57.24 cm.", "28.12: 312 cm\n29.12: 297 cm", "57.24")]                    // dates are not operands
    [InlineData("Wynik to -10 650,00 zł: 9 400,00 zł i 1 250,00 zł.", Payslip, "-10 650,00")]                                    // an added minus sign
    [InlineData("Razem 144,90 zł.", "Korekta A -50,90; korekta B 94,00", "144,90")]                                           // a sum that ignores the minus sign of an operand
    [InlineData("Saldo to 45 210,50 zł.", "Wpłaty 152 300,00; wypłaty -197 510,50", "45 210,50")]                                // the result lost its minus sign
    [InlineData("Zysk wyniósł 2 000,00 zł: przychód 1 200,00 zł, koszty -2 500,00 zł, korekta -700,00 zł.", "Przychód 1 200,00\nKoszty -2 500,00\nKorekta -700,00", "2 000,00")]
    [InlineData("Profit was 45,210 (revenue 152,300, other 197,510).", "{\"revenue\":152300,\"other\":197510,\"profit\":-45210}", "45,210")]
    [InlineData("Brutto 147 tys. EUR (netto 120 tys. zł, VAT 27 tys. zł).", "Kwoty (tys. zł): netto 120, VAT 27, brutto 147", "147 tys. EUR")]
    [InlineData("Do zapłaty 1 476,00 EUR: 1 200,00 zł netto i 276,00 zł VAT.", "Netto 1 200,00 zł, VAT 276,00 zł", "1 476,00")]   // operands in another currency
    [InlineData("Razem 1 476,00 zł (opłata 1 200,00 zł i prowizja 276,00 EUR).", "Opłata 1 200,00 zł, prowizja 276,00 EUR", "1 476,00")]
    [InlineData("Razem 1 700,00 zł: wpływ 1 000,00 zł, zwrot -1 000,00 zł, premia 500,00 zł, opłata 200,00 zł.",
        "Wpływ 1 000,00\nZwrot -1 000,00\nPremia 500,00\nOpłata 200,00", "1 700,00")]
    [InlineData("Razem 3 750 kg (waga A: 1,250 kg, waga B: 2,500 kg).", "Waga A: 1,250 kg, waga B: 2,500 kg", "3 750")]          // that is 3.75 kg
    [InlineData("Wzrost o 19,9 pkt proc. przy opłatach 12,00 zł i 7,90 zł.", "Opłaty: 12,00 zł i 7,90 zł", "19,9")]
    [InlineData("Marża to 20,4% przy przychodach 1 000,00 zł.", "Przychody 1 000,00 zł, wynik -204,00 zł", "20,4%")]          // the margin is negative
    [InlineData("Razem 1252,50 zł (A: 1,250 zł, B: 2,50 zł).", "A: 1,250 zł, B: 2,50 zł", "1252,50")]                          // the comma cannot separate decimals and thousands at once
    [InlineData("Do zapłaty 1 476,00 zł (1 200,00 i 276,00).", "Opłata 1 200,00 EUR, prowizja 276,00 EUR", "1 476,00")]        // only the source gives the currency of the operands
    public void Wrong_number_gets_no_calculation(string answer, string source, string claim)
    {
        var unsupported = Assert.Single(AnswerVerifier.Verify(answer, [source]).Unsupported);

        Assert.Equal(claim, unsupported.Text);
        Assert.Null(unsupported.Calculation);
    }

    [Fact]
    public void Supported_number_has_no_calculation()
    {
        var check = AnswerVerifier.Verify("9 400,00 zł i 1 250,00 zł to razem 10 650,00 zł.", [Payslip + "\nRazem 10 650,00"]);

        Assert.True(check.AllSupported);
        Assert.All(check.Claims, c => Assert.Null(c.Calculation));
    }

    /// <summary>In a large table some pair of numbers gives almost any percentage, so such a calculation explains nothing.</summary>
    [Fact]
    public void Percentage_from_a_large_table_gets_no_accidental_calculation()
    {
        var random = new Random(7);
        var source = string.Join('\n', Enumerable.Range(0, 20).Select(i => $"| Pozycja {(char)('A' + i)} | " + string.Join(" | ", Enumerable.Range(0, 6).Select(_ => random.Next(100_000, 999_999))) + " |"));
        var answer = string.Join('\n', Enumerable.Range(11, 80).Where(p => p % 10 != 0).Select(p => $"Marża wyniosła {p}%."));

        Assert.All(AnswerVerifier.Verify(answer, [source]).Unsupported, c => Assert.Null(c.Calculation));
    }

    [Theory]
    [InlineData("A: 800000000000000000000000, B: 400000000000000000000000", "udział 50%.")]
    [InlineData("A: 50000000000000000000000000000, B: 40000000000000000000000000000", "razem 12345.")]
    public void Huge_numbers_do_not_break_the_check(string numbers, string claim) =>
        Assert.Null(Assert.Single(AnswerVerifier.Verify($"{numbers}, {claim}", [numbers]).Unsupported).Calculation);

    /// <summary>A long answer with only wrong numbers and a large source must not stall the check.</summary>
    [Fact]
    public void Many_wrong_numbers_do_not_slow_the_check_down()
    {
        var random = new Random(7);
        var source = string.Join('\n', Enumerable.Range(0, 2_000).Select(_ => "| " + string.Join(" | ", Enumerable.Range(0, 8).Select(_ => random.Next(100_000, 999_999) + ",00")) + " |"));
        var answer = string.Join('\n', Enumerable.Range(0, 3_000).Select(i => i % 2 == 0 ? $"Kwota {random.Next(100_000, 999_999)},37 zł" : $"Udział {random.Next(10, 99)},{random.Next(10, 99)}%"));
        var watch = Stopwatch.StartNew();

        var check = AnswerVerifier.Verify(answer, [source]);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
        Assert.Equal(3_000, check.Unsupported.Count());
        TestContext.Current.TestOutputHelper?.WriteLine($"took {watch.Elapsed}, with a calculation {check.Unsupported.Count(c => c.Calculation is not null)}");
    }
}

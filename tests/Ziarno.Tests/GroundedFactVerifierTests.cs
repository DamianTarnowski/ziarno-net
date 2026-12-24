using Ziarno.Extraction;
using Ziarno.Verification;

namespace Ziarno.Tests;

public sealed class GroundedFactVerifierTests
{
    private static readonly SourcePage[] Pages =
    [
        new(1, "Cena netto: 2000 PLN. Cena brutto: 2400 PLN. Cena porównawcza: 2400 EUR."),
        new(2, "Termin dostawy: 12 dni."),
    ];

    [Theory]
    [InlineData("podmiot", "plik", 1, "Cena brutto: 2400 PLN.", 2400, CrossCheckStatus.Pass)]
    [InlineData("podmiot", "plik", 1, "Cena netto: 2000 PLN.", 2000, CrossCheckStatus.Fail)]
    [InlineData("podmiot", "plik", 1, "Cena porównawcza: 2400 EUR.", 2400, CrossCheckStatus.Fail)]
    [InlineData("podmiot", "plik", 1, "Cena brutto: 2400 PLN.", 2000, CrossCheckStatus.Fail)]
    [InlineData("podmiot", "plik", 1, "Cena brutto: 9000 PLN.", 9000, CrossCheckStatus.Fail)]
    [InlineData("podmiot", "plik", 2, "Cena brutto: 2400 PLN.", 2400, CrossCheckStatus.Fail)]
    [InlineData("drugi", "plik", 1, "Cena brutto: 2400 PLN.", 2400, CrossCheckStatus.Fail)]
    [InlineData("podmiot", "drugi", 1, "Cena brutto: 2400 PLN.", 2400, CrossCheckStatus.Fail)]
    [InlineData("podmiot", "plik", 1, "", 2400, CrossCheckStatus.InsufficientData)]
    public void Gross_price_requires_a_verbatim_quote_on_the_reported_page_and_a_matching_meaning(string subject,
        string document, int page, string quote, int value, CrossCheckStatus expected)
    {
        var claim = new GroundedFactClaim(subject, document, page, quote, new("cena", value));
        var verified = GroundedFactVerifier.Verify(claim, "podmiot", "plik", Pages,
            (_, literal) => literal.StartsWith("Cena brutto:", StringComparison.Ordinal) && literal.EndsWith("PLN.", StringComparison.Ordinal));

        Assert.Equal(expected, verified.Status);
    }

    [Fact]
    public void Repeated_page_number_does_not_confirm_a_finding()
    {
        var claim = new GroundedFactClaim("podmiot", "plik", 1, "Cena brutto: 2400 PLN.", new("cena", 2400));
        SourcePage[] duplicated = [Pages[0], new(1, "Cena brutto: 2600 PLN.")];
        var result = GroundedFactVerifier.Verify(claim, "podmiot", "plik", duplicated, (_, _) => true);

        Assert.Equal(CrossCheckStatus.Fail, result.Status);
        Assert.Equal("ambiguous_page", Assert.Single(result.Issues).RuleName);
    }
}

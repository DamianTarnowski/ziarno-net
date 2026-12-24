using Ziarno.Extraction;
using Ziarno.Polish;

namespace Ziarno.Tests;

/// <summary>Polish identifiers with a checksum, and extraction checks (the test vectors were computed independently).</summary>
public sealed class ExtractionTests
{
    [Theory]
    [InlineData("1234563218", true)]
    [InlineData("123-456-32-18", true)]
    [InlineData("PL 123 456 32 18", true)]
    [InlineData("1234563217", false)]
    [InlineData("1234567890", false)] // remainder 10: such a NIP does not exist
    [InlineData("584273641", false)]
    [InlineData("58427364AB", false)]
    [InlineData("000-000-00-00", false)] // the checksum matches, but this is a placeholder
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Nip(string? nip, bool valid) => Assert.Equal(valid, PolishIds.IsValidNip(nip));

    [Theory]
    [InlineData("123456785", true)]
    [InlineData("123456786", false)]
    [InlineData("12345678512347", true)]
    [InlineData("12345678512348", false)]
    [InlineData("000000000", false)]
    [InlineData("12345678612342", false)] // the 14th digit matches, but the first 9 are an invalid REGON of the entity
    [InlineData("1234567", false)]
    public void Regon(string regon, bool valid) => Assert.Equal(valid, PolishIds.IsValidRegon(regon));

    [Fact]
    public void Pesel_checksum_and_birth_date()
    {
        Assert.Equal(new DateOnly(1944, 5, 14), PolishIds.PeselBirthDate("44051401359"));
        Assert.Equal(new DateOnly(2002, 7, 8), PolishIds.PeselBirthDate("02270803624"));
        Assert.False(PolishIds.IsValidPesel("44051401358"));
        Assert.False(PolishIds.IsValidPesel("44023012343")); // the checksum matches, but February 30 does not exist
        Assert.Null(PolishIds.PeselBirthDate("44023012343"));
    }

    [Theory]
    [InlineData("PL61109010140000071219812874", true)]
    [InlineData("PL61 1090 1014 0000 0712 1981 2874", true)]
    [InlineData("61109010140000071219812874", true)] // an NRB from an invoice, without "PL"
    [InlineData("PL61109010140000071219812875", false)]
    [InlineData("PL6110901014000007121981287", false)]
    [InlineData("DE89370400440532013000", true)]
    [InlineData("GB82WEST12345698765432", true)]
    [InlineData("PL611090101400000712198I2874", false)] // a letter in a Polish account number (OCR: 1 → I)
    [InlineData("GBA2WEST12345698765432", false)]
    public void Iban(string iban, bool valid) => Assert.Equal(valid, PolishIds.IsValidIban(iban));

    [Fact]
    public void Extraction_checks_and_scoring_of_attempts()
    {
        var today = new DateOnly(2026, 11, 4);
        ExtractionIssue[] issues =
        [
            .. ExtractionChecks.Required("numer", " ", "numer faktury"),
            .. ExtractionChecks.Nip("sprzedawca.nip", "584-273-64-18"),
            .. ExtractionChecks.Iban("rachunek", "PL61109010140000071219812874"),
            .. ExtractionChecks.NetVatGross("kwoty", 300m, 24m, 342m),
            .. ExtractionChecks.NetVatGross("kwoty-ok", 300m, 24m, 324.01m),
            .. ExtractionChecks.PlausibleDate("data", new DateOnly(2026, 12, 3), today),
            .. ExtractionChecks.PlausibleDate("data-ok", new DateOnly(2026, 11, 3), today),
            .. ExtractionChecks.PlausibleDate("data-niemozliwa", new DateOnly(311, 3, 11), today),
            .. ExtractionChecks.NetVatGross("kwoty-zmyslone", decimal.MaxValue, 1m, decimal.MaxValue),
        ];

        Assert.Equal(["numer", "sprzedawca.nip", "kwoty", "data", "data-niemozliwa", "kwoty-zmyslone"], issues.Select(i => i.Field));
        Assert.Equal("Net 300.00 + VAT 24.00 ≠ gross 342.00.", issues[2].Message);
        Assert.Equal(IssueLevel.Warning, issues[3].Level);
        Assert.Equal(IssueLevel.Error, issues[4].Level);
        Assert.Equal(53, StructuredExtraction.Penalty(issues));
    }
}
